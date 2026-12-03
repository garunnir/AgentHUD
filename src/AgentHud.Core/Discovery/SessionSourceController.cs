using System.Net.Sockets;
using AgentHud.Models;

namespace AgentHud.Discovery;

public enum SessionSource { Native, Paseo, None }

// 세션 정보 출처 전환. Paseo를 쓰는 동안에는 로컬 세션 파일 스캔(AgentDiscoveryService: 감시자 + 3초 폴링)을 아예 멈춘다.
// Auto: 데몬 포트가 열려 있으면 연결을 시도하고, 첫 목록을 받으면 Paseo로 전환. 끊기면 유예 시간 동안 재연결하다가 로컬로 복귀
public sealed class SessionSourceController : IAsyncDisposable
{
    public sealed record Options(TimeSpan ProbeInterval, TimeSpan ReconnectGrace, TimeSpan RetryDelay, TimeSpan? UsageInterval = null, TimeSpan? PingInterval = null)
    {
        public static Options Default { get; } = new(TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(3));
    }

    private readonly Func<AgentDiscoveryService> _nativeFactory;
    private readonly AgentSessionRegistry _registry;
    private readonly Func<Uri?> _endpoint;
    private readonly Options _options;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _wake = new(0);
    private readonly object _gate = new();
    private AgentDiscoveryService? _native;
    private CancellationTokenSource? _connection;
    private Task? _loop;
    private PaseoMode _mode;

    public SessionSourceController(Func<AgentDiscoveryService> nativeFactory, AgentSessionRegistry registry, Func<Uri?> endpoint, PaseoMode mode = PaseoMode.Auto, Options? options = null)
    {
        _nativeFactory = nativeFactory; _registry = registry; _endpoint = endpoint; _mode = mode; _options = options ?? Options.Default;
    }

    public PaseoMode Mode
    {
        get => _mode;
        set
        {
            lock (_gate) { if (_mode == value) return; _mode = value; _connection?.Cancel(); }
            _wake.Release();
        }
    }
    public SessionSource Source { get; private set; } = SessionSource.None;
    public bool IsPaseoActive => Source == SessionSource.Paseo;
    public int PaseoAgentCount { get; private set; }
    // Paseo 연결 중일 때만 값이 있음
    public IReadOnlyList<PaseoLimit> PaseoUsage { get; private set; } = [];
    // 출처·사용량이 바뀜(호출 스레드는 임의). 출처 전환은 새 출처의 첫 Replace보다 먼저 알린다
    public event Action? StateChanged;

    public void Start() => _loop ??= Task.Run(() => RunAsync(_stop.Token));
    public Task RefreshNativeAsync() => _native?.RefreshAsync(_stop.Token) ?? Task.CompletedTask;

    private async Task RunAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                var mode = Mode;
                if (mode == PaseoMode.Native) { UseNative(); await WaitAsync(Timeout.InfiniteTimeSpan, token); continue; }
                // Paseo 전용: 연결 전이라도 로컬 스캔은 바로 멈춤
                if (mode == PaseoMode.Paseo && Source == SessionSource.Native) { await StopNativeAsync(); SwitchTo(SessionSource.None); }
                if (_endpoint() is { } endpoint && (mode == PaseoMode.Paseo || await ProbeAsync(endpoint, token)) && await RunPaseoAsync(endpoint, mode, token)) continue;
                if (Mode == PaseoMode.Auto) UseNative();
                else if (Mode == PaseoMode.Paseo) SwitchTo(SessionSource.None);
                await WaitAsync(Mode == PaseoMode.Paseo ? _options.RetryDelay : _options.ProbeInterval, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        await StopNativeAsync();
    }

    // 연결해 Paseo로 전환했으면 true(끊긴 뒤 유예 시간 안에 재연결 못 함). 한 번도 목록을 못 받았으면 false
    private async Task<bool> RunPaseoAsync(Uri endpoint, PaseoMode mode, CancellationToken token)
    {
        var everReady = false;
        var lostAt = (DateTime?)null;
        while (!token.IsCancellationRequested && Mode == mode)
        {
            var client = new PaseoClient(endpoint, _options.UsageInterval, _options.PingInterval);
            client.SessionsChanged += sessions =>
            {
                PaseoAgentCount = sessions.Count;
                if (!IsPaseoActive) { StopNativeAsync().GetAwaiter().GetResult(); SwitchTo(SessionSource.Paseo); _registry.Replace(sessions, retainUnread: false); }
                else _registry.Replace(sessions);
            };
            client.UsageChanged += limits => { PaseoUsage = limits; StateChanged?.Invoke(); };
            using var connection = CancellationTokenSource.CreateLinkedTokenSource(token);
            lock (_gate) _connection = connection;
            try { await client.RunAsync(connection.Token); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { return everReady; } // 모드 변경
            finally { lock (_gate) _connection = null; }
            if (client.Ready) { everReady = true; lostAt = null; }
            if (!everReady) return false;
            // 데몬 재시작 등 잠깐 끊긴 경우: 목록은 그대로 두고 유예 시간 동안 재연결
            lostAt ??= DateTime.UtcNow;
            if (DateTime.UtcNow - lostAt > _options.ReconnectGrace) break;
            await WaitAsync(_options.RetryDelay, token);
        }
        PaseoUsage = [];
        return everReady;
    }

    private void UseNative()
    {
        if (Source == SessionSource.Native) return;
        // Paseo 목록을 지우고 로컬 스캔 시작(첫 스캔이 새 목록을 채움)
        SwitchTo(SessionSource.Native);
        _registry.Replace([], retainUnread: false);
        var native = _nativeFactory();
        _native = native;
        native.Start();
    }

    private async Task StopNativeAsync()
    {
        var native = Interlocked.Exchange(ref _native, null);
        if (native is not null) await native.DisposeAsync();
    }

    private void SwitchTo(SessionSource source)
    {
        if (Source == source) return;
        if (source == SessionSource.None) { _registry.Replace([], retainUnread: false); PaseoAgentCount = 0; }
        Source = source;
        StateChanged?.Invoke();
    }

    private static async Task<bool> ProbeAsync(Uri endpoint, CancellationToken token)
    {
        // 포트만 확인(데몬이 없으면 바로 거부됨). 열려 있을 때만 WebSocket 연결을 만든다
        using var tcp = new TcpClient();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(1));
        try { await tcp.ConnectAsync(endpoint.Host, endpoint.Port, timeout.Token); return true; }
        catch (Exception e) when (e is SocketException or OperationCanceledException && !token.IsCancellationRequested) { return false; }
    }

    private async Task WaitAsync(TimeSpan delay, CancellationToken token)
    {
        // 모드가 바뀌면 바로 깨어남
        await _wake.WaitAsync(delay, token);
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        if (_loop is not null) await _loop;
        await StopNativeAsync();
        _stop.Dispose();
    }
}
