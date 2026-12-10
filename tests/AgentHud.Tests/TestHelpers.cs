using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using AgentHud.Discovery;
using AgentHud.Models;

namespace AgentHud.Tests;

internal static class TestAsync
{
    public static async Task<bool> Eventually(Func<bool> condition, int timeoutMs = 3000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (condition()) return true;
            await Task.Delay(20);
        }
        return condition();
    }
}

internal sealed class TempDir : IDisposable
{
    public string Path { get; }

    public TempDir(string prefix)
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"agenthud-{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path);
    }

    public static implicit operator string(TempDir dir) => dir.Path;

    public void Dispose()
    {
        try { if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true); }
        catch (IOException) { }
    }
}

internal sealed class TestTimeProvider : TimeProvider
{
    public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
    public override DateTimeOffset GetUtcNow() => Now;
}

internal sealed class CaptureHandler : HttpMessageHandler
{
    public List<string> Bodies { get; } = [];
    public HttpStatusCode Status { get; set; } = HttpStatusCode.NoContent;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
        return new HttpResponseMessage(Status);
    }
}

internal sealed class MutableProvider(string root, AgentType type) : IAgentProvider
{
    public volatile IReadOnlyList<AgentSession> Sessions = [];
    public AgentType AgentType => type;
    public IEnumerable<string> WatchRoots => [root];
    public Task<IReadOnlyList<AgentSession>> DiscoverAsync(CancellationToken cancellationToken) => Task.FromResult(Sessions);
}

internal sealed class FixedProvider(string root, AgentSession session) : IAgentProvider
{
    private int _calls;
    public int Calls => Volatile.Read(ref _calls);
    public AgentType AgentType => session.AgentType;
    public IEnumerable<string> WatchRoots => [root];

    public Task<IReadOnlyList<AgentSession>> DiscoverAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _calls);
        return Task.FromResult<IReadOnlyList<AgentSession>>([session]);
    }
}

internal sealed class CountingProvider(string root) : IAgentProvider
{
    private int _calls;
    public int Calls => Volatile.Read(ref _calls);
    public AgentType AgentType => AgentType.Codex;
    public IEnumerable<string> WatchRoots => [root];

    public Task<IReadOnlyList<AgentSession>> DiscoverAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _calls);
        return Task.FromResult<IReadOnlyList<AgentSession>>([]);
    }
}

// 로컬 Paseo 데몬 흉내: HttpListener WebSocket. hello/fetch_agents/usage/ping에 응답하고 받은 메시지 종류를 기록
internal sealed class FakePaseoDaemon : IAsyncDisposable
{
    private readonly int _port;
    private HttpListener? _listener;
    private WebSocket? _socket;
    private readonly SemaphoreSlim _send = new(1, 1);
    public List<object> Agents { get; } = [];
    // 실제 데몬처럼 all_providers·background_agents + includeBackground가 있어야 해당 에이전트를 보여 줌
    private bool _allProviders, _backgroundAgents;
    public ConcurrentQueue<string> Received { get; } = new();
    public Uri Endpoint => new($"ws://localhost:{_port}/ws");

    public FakePaseoDaemon()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        _port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
    }

    private bool VisibleToClient(object agent, bool includeBackground)
    {
        var el = JsonSerializer.SerializeToElement(agent);
        if (!_allProviders && el.GetProperty("provider").GetString() is not ("claude" or "codex" or "opencode")) return false;
        if (el.TryGetProperty("background", out var bg) && bg.ValueKind == JsonValueKind.True && !(_backgroundAgents && includeBackground)) return false;
        return true;
    }

    public void Start()
    {
        _listener = new HttpListener();
        _listener.Prefixes.Add($"http://localhost:{_port}/");
        _listener.Start();
        _ = AcceptLoopAsync(_listener);
    }

    private async Task AcceptLoopAsync(HttpListener listener)
    {
        try
        {
            while (listener.IsListening)
            {
                var context = await listener.GetContextAsync();
                if (!context.Request.IsWebSocketRequest) { context.Response.StatusCode = 400; context.Response.Close(); continue; }
                var ws = (await context.AcceptWebSocketAsync(null)).WebSocket;
                _socket = ws;
                _ = ServeAsync(ws);
            }
        }
        catch (Exception e) when (e is HttpListenerException or ObjectDisposedException or InvalidOperationException) { }
    }

    private async Task ServeAsync(WebSocket ws)
    {
        var buffer = new byte[65536];
        try
        {
            while (ws.State == WebSocketState.Open)
            {
                var result = await ws.ReceiveAsync(buffer, CancellationToken.None);
                if (result.MessageType == WebSocketMessageType.Close) return;
                using var doc = JsonDocument.Parse(buffer.AsMemory(0, result.Count));
                var msg = doc.RootElement.TryGetProperty("message", out var inner) ? inner : doc.RootElement;
                var type = msg.GetProperty("type").GetString()!;
                Received.Enqueue(type);
                if (type == "hello")
                {
                    _allProviders = msg.TryGetProperty("capabilities", out var caps) && caps.TryGetProperty("all_providers", out var all) && all.ValueKind == JsonValueKind.True;
                    _backgroundAgents = msg.TryGetProperty("capabilities", out var caps2) && caps2.TryGetProperty("background_agents", out var bgCap) && bgCap.ValueKind == JsonValueKind.True;
                }
                switch (type)
                {
                    case "ping":
                        await SendAsync(new { type = "pong" });
                        break;
                    case "fetch_agents_request":
                        var includeBg = msg.TryGetProperty("includeBackground", out var inc) && inc.ValueKind == JsonValueKind.True;
                        await SendAsync(new
                        {
                            type = "session",
                            message = new
                            {
                                type = "fetch_agents_response",
                                payload = new
                                {
                                    requestId = "agents",
                                    subscriptionId = "s1",
                                    entries = Agents.Where(a => VisibleToClient(a, includeBg))
                                        .Select(a => new { agent = a, project = (object?)new { projectKey = "prj", projectName = "p", workspaceName = "Generated title", checkout = new { currentBranch = "main" } } })
                                        .ToArray(),
                                    pageInfo = new { hasMore = false }
                                }
                            }
                        });
                        break;
                    case "usage.list_reports.request":
                        var requestId = msg.GetProperty("requestId").GetString();
                        await SendAsync(new
                        {
                            type = "session",
                            message = new
                            {
                                type = "usage.list_reports.update",
                                payload = new
                                {
                                    requestId,
                                    report = new
                                    {
                                        id = "claude:x",
                                        sourceId = "claude",
                                        report = new
                                        {
                                            status = "available",
                                            windows = new[] { new { id = "five_hour", label = "Session", shortLabel = "5h", usedPct = 10.0, resetsAt = "2026-12-03T09:50:00.000Z", durationSeconds = 18000 } }
                                        }
                                    }
                                }
                            }
                        });
                        await SendAsync(new { type = "session", message = new { type = "usage.list_reports.response", payload = new { requestId, error = (string?)null } } });
                        break;
                }
            }
        }
        catch (Exception e) when (e is WebSocketException or ObjectDisposedException or OperationCanceledException) { }
    }

    public async Task SendAsync(object message)
    {
        var ws = _socket ?? throw new InvalidOperationException("no client");
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(message));
        await _send.WaitAsync();
        try { await ws.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None); }
        finally { _send.Release(); }
    }

    public async Task DropAsync()
    {
        if (_socket is { State: WebSocketState.Open } ws)
            try { using var timeout = new CancellationTokenSource(3000); await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", timeout.Token); }
            catch (Exception e) when (e is WebSocketException or OperationCanceledException) { }
    }

    public Task StopAsync()
    {
        _socket?.Abort();
        _listener?.Stop();
        _listener?.Close();
        _listener = null;
        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync() => await StopAsync();
}
