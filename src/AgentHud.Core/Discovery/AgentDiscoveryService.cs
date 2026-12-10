using AgentHud.Models;
using AgentHud.Sessions;

namespace AgentHud.Discovery;

public sealed class AgentDiscoveryService : IAsyncDisposable
{
    private readonly IReadOnlyList<IAgentProvider> _providers;
    private readonly SessionStore _store;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    // 해제 뒤 늦게 도착한 감시 이벤트가 _stop.Token(ObjectDisposedException)에 닿지 않도록 미리 받아 둠
    private readonly CancellationToken _token;
    private readonly List<FileSystemWatcher> _watchers = [];
    private Task? _loop;

    public AgentDiscoveryService(IEnumerable<IAgentProvider> providers, SessionStore store)
    {
        _providers = providers.ToArray();
        _store = store;
        _token = _stop.Token;
    }

    public void Start()
    {
        foreach (var root in _providers.SelectMany(x => x.WatchRoots).Distinct(StringComparer.OrdinalIgnoreCase).Where(Directory.Exists))
        {
            var watcher = new FileSystemWatcher(root)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
                EnableRaisingEvents = true
            };
            watcher.Changed += OnChange;
            watcher.Created += OnChange;
            watcher.Deleted += OnChange;
            watcher.Renamed += OnChange;
            _watchers.Add(watcher);
        }
        _loop = Task.Run(() => RunAsync(_stop.Token));
    }

    // 변경 이벤트는 몰아서 한 번만 스캔(스트리밍 중 jsonl 쓰기마다 전체 스캔하지 않게)
    public static readonly TimeSpan ChangeDelay = TimeSpan.FromMilliseconds(500);
    private int _changeScheduled;

    private void OnChange(object sender, FileSystemEventArgs args)
    {
        if (IsIgnoredChange(args.FullPath) || Interlocked.Exchange(ref _changeScheduled, 1) == 1) return;
        var token = _token;
        _ = Task.Run(async () =>
        {
            try { await Task.Delay(ChangeDelay, token); }
            catch (OperationCanceledException) { return; }
            finally { Volatile.Write(ref _changeScheduled, 0); }
            try { await RefreshAsync(token); }
            catch (OperationCanceledException) { }
        });
    }

    // SQLite는 읽기만 해도 -shm을 갱신한다. 그 이벤트로 다시 스캔하면 우리 자신의 DB 읽기가 다음 스캔을 부르는 루프가 된다.
    public static bool IsIgnoredChange(string path) => path.EndsWith("-shm", StringComparison.OrdinalIgnoreCase);

    private async Task RunAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(3));
        try { do { await RefreshAsync(token); } while (await timer.WaitForNextTickAsync(token)); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    public async Task RefreshAsync(CancellationToken token)
    {
        if (!await _refreshGate.WaitAsync(0, token)) return;
        try
        {
            var all = new List<AgentSession>();
            foreach (var provider in _providers)
            {
                try { all.AddRange(await provider.DiscoverAsync(token)); }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    System.Diagnostics.Trace.TraceError($"{provider.AgentType} discovery failed: {exception}");
                    all.AddRange(_store.GetByAgentType(provider.AgentType));
                }
            }
            _store.Replace(all);
        }
        finally { _refreshGate.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        if (_loop is not null) await _loop;
        foreach (var watcher in _watchers) watcher.Dispose();
        _refreshGate.Dispose();
        _stop.Dispose();
    }
}
