using System.Diagnostics;
using System.Text.Json;

namespace AgentHud;

// Antigravity CLI(agy) 사용량. `agy -p /usage --output-format json`은 모델을 호출하지 않고(토큰 0) 할당량만 돌려준다.
// agy는 실행할 때마다 로그·임시 파일을 남기므로 주기 호출 대신 시작 시 1회 + 대화 DB가 바뀌었을 때만 다시 묻는다.
public sealed class AntigravityUsageCli : IDisposable
{
    private static readonly TimeSpan MinInterval = TimeSpan.FromMinutes(2), RetryInterval = TimeSpan.FromMinutes(30);
    private readonly string _logPath;
    private readonly string _workDir;
    private readonly string[] _conversationsDirs;
    private readonly string[] _brainDirs;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private DateTime _lastFetch = DateTime.MinValue, _lastSeenWrite = DateTime.MinValue;
    public AntigravityUsage? Latest { get; private set; }
    // /usage에 없는 이미지 생성 한도(CLI·VS Code 확장 transcript에서 집계, AntigravityImageQuota 참고)
    public AntigravityImageQuota? ImageQuota { get; private set; }
    public event Action? Updated;

    public AntigravityUsageCli(string dataDirectory)
    {
        var gemini = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini");
        _conversationsDirs = [Path.Combine(gemini, "antigravity", "conversations"), Path.Combine(gemini, "antigravity-cli", "conversations")];
        _brainDirs = [Path.Combine(gemini, "antigravity", "brain"), Path.Combine(gemini, "antigravity-cli", "brain")];
        _workDir = Path.Combine(dataDirectory, "agy");
        _logPath = Path.Combine(_workDir, "agy-usage.log");
    }

    public static string? FindAgy()
    {
        foreach (var candidate in new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "agy", "bin", "agy.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini", "bin", "agy.exe")
        })
            if (File.Exists(candidate)) return candidate;
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try { var candidate = Path.Combine(dir.Trim('"'), "agy.exe"); if (File.Exists(candidate)) return candidate; }
            catch (ArgumentException) { }
        }
        return null;
    }

    public void Start() => _ = Task.Run(async () =>
    {
        if (FindAgy() is null) return;
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        try
        {
            do
            {
                ImageQuota = AntigravityImageQuota.Scan(_brainDirs, DateTime.UtcNow);
                var write = LatestConversationWrite();
                var since = DateTime.UtcNow - _lastFetch;
                // 대화가 바뀌었으면 2분 간격으로, 값이 없으면(로그아웃·실패) 30분 간격으로만 재시도
                if ((write > _lastSeenWrite && since >= MinInterval) || (Latest is null && since >= RetryInterval)) { _lastSeenWrite = write; await RefreshAsync(); }
                else if (Latest is not null || ImageQuota is not null) Updated?.Invoke(); // 리셋 시각 경과·이미지 로그 반영
            } while (await timer.WaitForNextTickAsync(_stop.Token));
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    });

    private DateTime LatestConversationWrite()
    {
        DateTime latest = default;
        foreach (var dir in _conversationsDirs)
        {
            try
            {
                if (!Directory.Exists(dir)) continue;
                var write = Directory.EnumerateFiles(dir).Select(File.GetLastWriteTimeUtc).DefaultIfEmpty().Max();
                if (write > latest) latest = write;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return latest;
    }

    public async Task RefreshAsync()
    {
        if (_stop.IsCancellationRequested || FindAgy() is not { } agy) return;
        await _gate.WaitAsync();
        try
        {
            _lastFetch = DateTime.UtcNow;
            Directory.CreateDirectory(_workDir);
            var info = new ProcessStartInfo(agy) { WorkingDirectory = _workDir, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var arg in new[] { "-p", "/usage", "--output-format", "json", "--print-timeout", "30s", "--log-file", _logPath }) info.ArgumentList.Add(arg);
            using var process = Process.Start(info);
            if (process is null) return;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(45));
            var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
            _ = process.StandardError.ReadToEndAsync(timeout.Token);
            try { await process.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException) { try { process.Kill(true); } catch (InvalidOperationException) { } throw; }
            // 로그아웃·오류면 기존 값을 유지(게이지가 깜빡이지 않게)
            if (process.ExitCode == 0) { Latest = AntigravityUsage.Parse(await stdout, DateTime.UtcNow); Updated?.Invoke(); }
        }
        catch (Exception e) when (e is JsonException or FormatException or IOException or InvalidOperationException or System.ComponentModel.Win32Exception or OperationCanceledException) { }
        finally { _gate.Release(); }
    }

    public void Dispose() => _stop.Cancel();
}
