using System.Net.Sockets;
using AgentHud.Discovery;
using AgentHud.Models;

namespace AgentHud.Sessions;

public enum SessionSource { Native, Paseo, None }

// 세션 출처 전환(Native 로컬 파일 스캔 ↔ Paseo 데몬 WebSocket) 오케스트레이터.
// 동기 블로킹 없이 비동기로 출처를 전환하며, 병합 규칙은 SessionMerger에, 상태·알림 추적은 SessionStore에 위임한다.
public sealed class SessionSourceCoordinator : IAsyncDisposable
{
    public sealed record Options(
        TimeSpan ProbeInterval,
        TimeSpan ReconnectGrace,
        TimeSpan RetryDelay,
        TimeSpan? UsageInterval = null,
        TimeSpan? PingInterval = null,
        TimeSpan? SupplementalInterval = null)
    {
        public static Options Default { get; } = new(TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(3));
    }

    private readonly Func<AgentDiscoveryService> _nativeFactory;
    private readonly SessionStore _store;
    private readonly Func<Uri?> _endpoint;
    private readonly Options _options;
    private readonly IReadOnlyList<IAgentProvider> _supplementalProviders;
    private readonly SessionMerger _merger = new();

    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _wake = new(0);
    private readonly object _gate = new();

    private AgentDiscoveryService? _native;
    private CancellationTokenSource? _connection;
    private Task? _loop;
    private PaseoMode _mode;

    public SessionSourceCoordinator(
        Func<AgentDiscoveryService> nativeFactory,
        SessionStore store,
        Func<Uri?> endpoint,
        PaseoMode mode = PaseoMode.Auto,
        Options? options = null,
        IReadOnlyList<IAgentProvider>? supplementalProviders = null)
    {
        _nativeFactory = nativeFactory;
        _store = store;
        _endpoint = endpoint;
        _mode = mode;
        _options = options ?? Options.Default;
        _supplementalProviders = supplementalProviders ?? [];
    }

    public PaseoMode Mode
    {
        get { lock (_gate) return _mode; }
        set
        {
            lock (_gate)
            {
                if (_mode == value) return;
                _mode = value;
                _connection?.Cancel();
            }
            _wake.Release();
        }
    }

    public SessionSource Source { get; private set; } = SessionSource.None;
    public bool IsPaseoActive => Source == SessionSource.Paseo;
    public int PaseoAgentCount { get; private set; }
    public IReadOnlyList<PaseoLimit> PaseoUsage { get; private set; } = [];

    // 출처 전환 또는 Paseo 사용량 갱신 알림 (출처 전환 시 새 출처의 첫 Replace보다 먼저 호출됨)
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
                if (mode == PaseoMode.Native)
                {
                    UseNative();
                    await WaitAsync(Timeout.InfiniteTimeSpan, token);
                    continue;
                }
                if (mode == PaseoMode.Paseo && Source == SessionSource.Native)
                {
                    await StopNativeAsync();
                    SwitchTo(SessionSource.None);
                }
                if (_endpoint() is { } endpoint
                    && (mode == PaseoMode.Paseo || await ProbeAsync(endpoint, token))
                    && await RunPaseoSessionAsync(endpoint, mode, token))
                {
                    continue;
                }
                if (Mode == PaseoMode.Auto) UseNative();
                else if (Mode == PaseoMode.Paseo) SwitchTo(SessionSource.None);
                await WaitAsync(Mode == PaseoMode.Paseo ? _options.RetryDelay : _options.ProbeInterval, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        await StopNativeAsync();
    }

    private async Task<bool> RunPaseoSessionAsync(Uri endpoint, PaseoMode mode, CancellationToken token)
    {
        using var supplementalStop = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task? supplementalLoop = null;
        try
        {
            return await RunPaseoConnectionsAsync(endpoint, mode, token, () =>
                supplementalLoop ??= _supplementalProviders.Count == 0
                    ? null
                    : Task.Run(() => SupplementalLoopAsync(supplementalStop.Token)));
        }
        finally
        {
            // 로컬 스캔으로 돌아가기 전에 보완 폴링을 멈춤(같은 공급자 인스턴스를 동시에 쓰지 않게)
            await supplementalStop.CancelAsync();
            if (supplementalLoop is not null)
                try { await supplementalLoop; } catch (OperationCanceledException) { }
            _merger.Reset();
        }
    }

    private async Task<bool> RunPaseoConnectionsAsync(Uri endpoint, PaseoMode mode, CancellationToken token, Func<Task?> startSupplemental)
    {
        var everReady = false;
        DateTime? lostAt = null;
        while (!token.IsCancellationRequested && Mode == mode)
        {
            var client = new PaseoClient(endpoint, _options.UsageInterval, _options.PingInterval);
            client.SessionsReceived = async (sessions, nativeKeys) =>
            {
                PaseoAgentCount = sessions.Count;
                var merged = _merger.UpdatePaseo(sessions, nativeKeys);
                if (!IsPaseoActive)
                {
                    await StopNativeAsync();
                    SwitchTo(SessionSource.Paseo);
                    _store.Replace(merged, retainUnread: false);
                    _ = startSupplemental();
                }
                else
                {
                    _store.Replace(merged);
                }
            };
            client.UsageChanged += limits =>
            {
                PaseoUsage = limits;
                StateChanged?.Invoke();
            };

            using var connection = CancellationTokenSource.CreateLinkedTokenSource(token);
            lock (_gate) _connection = connection;
            try { await client.RunAsync(connection.Token); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { return everReady; }
            finally { lock (_gate) _connection = null; }

            if (client.Ready) { everReady = true; lostAt = null; }
            if (!everReady) return false;

            lostAt ??= DateTime.UtcNow;
            if (DateTime.UtcNow - lostAt > _options.ReconnectGrace) break;
            await WaitAsync(_options.RetryDelay, token);
        }
        PaseoUsage = [];
        return everReady;
    }

    private async Task SupplementalLoopAsync(CancellationToken token)
    {
        var interval = _options.SupplementalInterval ?? TimeSpan.FromSeconds(5);
        while (!token.IsCancellationRequested)
        {
            try
            {
                var found = new List<AgentSession>();
                foreach (var provider in _supplementalProviders)
                {
                    try { found.AddRange(await provider.DiscoverAsync(token)); }
                    catch (Exception e) when (e is not OperationCanceledException)
                    {
                        System.Diagnostics.Trace.TraceError($"{provider.AgentType} supplemental discovery failed: {e}");
                    }
                }
                var merged = _merger.UpdateLocal(found);
                if (IsPaseoActive) _store.Replace(merged);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                System.Diagnostics.Trace.TraceError($"supplemental discovery failed: {e}");
            }
            await Task.Delay(interval, token);
        }
    }

    private void UseNative()
    {
        if (Source == SessionSource.Native) return;
        SwitchTo(SessionSource.Native);
        _store.Replace([], retainUnread: false);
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
        _store.ResetNotificationPriming();
        if (source == SessionSource.None)
        {
            _store.Replace([], retainUnread: false);
            PaseoAgentCount = 0;
        }
        Source = source;
        StateChanged?.Invoke();
    }

    private static async Task<bool> ProbeAsync(Uri endpoint, CancellationToken token)
    {
        using var tcp = new TcpClient();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(1));
        try { await tcp.ConnectAsync(endpoint.Host, endpoint.Port, timeout.Token); return true; }
        catch (Exception e) when (e is SocketException or OperationCanceledException && !token.IsCancellationRequested) { return false; }
    }

    private Task WaitAsync(TimeSpan delay, CancellationToken token) => _wake.WaitAsync(delay, token);

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        if (_loop is not null) await _loop;
        await StopNativeAsync();
        _stop.Dispose();
    }
}
