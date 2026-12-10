using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using AgentHud.Models;

namespace AgentHud.Discovery;

// Paseo 데몬 WebSocket 연결 하나. 에이전트 목록 구독(fetch_agents_request + agent_update)과 사용량 보고서(usage.list_reports)를 받는다.
// 로컬 데몬은 인증이 필요 없다(authRequired:false). 비공식 프로토콜이라 형식은 데몬 0.18.2(@getpaseo/protocol)에서 확인한 것만 쓴다.
public sealed class PaseoClient
{
    private readonly Uri _endpoint;
    private readonly TimeSpan _usageInterval, _pingInterval, _deadAfter, _republishInterval;
    private readonly TimeProvider _time;
    // 에이전트 ID → (스냅샷, 프로젝트 배치). 프로젝트에 Paseo가 생성한 작업공간 제목이 있다
    private readonly Dictionary<string, (JsonElement Agent, JsonElement? Project)> _agents = [];
    private readonly Dictionary<string, IReadOnlyList<PaseoLimit>> _usage = [];
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private long _lastReceiveTicks;
    private volatile HashSet<string> _knownNativeKeys = new(StringComparer.OrdinalIgnoreCase);
    // 첫 에이전트 목록을 받은 뒤부터 true. 그 전에 끊기면 연결 실패로 본다
    public bool Ready { get; private set; }
    // 현재 구독 중인 모든 Paseo 에이전트(internal·background·archived·closed 포함)의 네이티브 세션 키 집합
    public IReadOnlySet<string> KnownNativeKeys => _knownNativeKeys;
    public event Action<IReadOnlyList<AgentSession>>? SessionsChanged;
    public Func<IReadOnlyList<AgentSession>, IReadOnlySet<string>, Task>? SessionsReceived { get; set; }
    public event Action<IReadOnlyList<PaseoLimit>>? UsageChanged;
    private readonly SemaphoreSlim _publishGate = new(1, 1);

    // republishInterval: 업데이트가 없어도 같은 목록을 다시 알리는 주기. 로컬 스캔의 3초 주기처럼 시간 기준 규칙
    // (목록의 30초 표시, 완료 체크 5분, 한도 리셋 알림)이 다시 계산되게 함
    public PaseoClient(Uri endpoint, TimeSpan? usageInterval = null, TimeSpan? pingInterval = null, TimeProvider? time = null, TimeSpan? republishInterval = null)
    {
        _endpoint = endpoint;
        _republishInterval = republishInterval ?? TimeSpan.FromSeconds(3);
        _usageInterval = usageInterval ?? TimeSpan.FromSeconds(90);
        _pingInterval = pingInterval ?? TimeSpan.FromSeconds(15);
        // 데몬은 ping을 한 번 받은 소켓을 45초 무응답이면 닫으므로 그보다 짧게 ping하고, 응답이 끊기면 죽은 연결로 본다
        _deadAfter = _pingInterval * 3;
        _time = time ?? TimeProvider.System;
    }

    // 연결이 끊길 때까지 실행. 끊기면(데몬 종료·오류) 정상 반환하고, token 취소면 OperationCanceledException
    public async Task RunAsync(CancellationToken token)
    {
        using var socket = new ClientWebSocket();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            using (var connect = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                connect.CancelAfter(TimeSpan.FromSeconds(5));
                try { await socket.ConnectAsync(_endpoint, connect.Token); }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { return; }
            }
            Touch();
            // all_providers가 없으면 플러그인 공급자(Antigravity 등)가, background_agents + includeBackground가 없으면 백그라운드 에이전트가 빠진다
            await SendAsync(socket, new { type = "hello", clientId = $"agenthud-{Environment.ProcessId}", clientType = "cli", protocolVersion = 1, capabilities = new Dictionary<string, bool> { ["all_providers"] = true, ["background_agents"] = true } }, token);
            await SendAsync(socket, new { type = "session", message = new { type = "fetch_agents_request", requestId = "agents", includeBackground = true, subscribe = new { } } }, token);
            var timers = TimersAsync(socket, linked.Token);
            try { await ReceiveLoopAsync(socket, token); }
            finally { await linked.CancelAsync(); try { await timers; } catch (OperationCanceledException) { } }
        }
        catch (Exception e) when (e is WebSocketException or IOException or JsonException && !token.IsCancellationRequested) { }
        finally
        {
            // 데몬이 먼저 닫았으면(CloseReceived) 닫기 응답을 보내 핸드셰이크를 끝냄
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                try { using var close = new CancellationTokenSource(TimeSpan.FromSeconds(2)); await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, close.Token); }
                catch (Exception e) when (e is WebSocketException or IOException or OperationCanceledException) { }
        }
        token.ThrowIfCancellationRequested();
    }

    private async Task TimersAsync(ClientWebSocket socket, CancellationToken token)
    {
        var nextUsage = _time.GetUtcNow();
        var nextPing = nextUsage;
        var tick = _republishInterval < _pingInterval ? _republishInterval : _pingInterval;
        while (!token.IsCancellationRequested)
        {
            var now = _time.GetUtcNow();
            if (now - new DateTimeOffset(Interlocked.Read(ref _lastReceiveTicks), TimeSpan.Zero) > _deadAfter) { socket.Abort(); return; }
            if (now >= nextPing) { await SendAsync(socket, new { type = "ping" }, token); nextPing = now + _pingInterval; }
            if (now >= nextUsage)
            {
                // 데몬이 캐시한 값을 돌려주므로(외부 API 재호출 없음) 자주 물어도 싸다
                await SendAsync(socket, new { type = "session", message = new { type = "usage.list_reports.request", requestId = $"usage-{now.ToUnixTimeSeconds()}" } }, token);
                nextUsage = now + _usageInterval;
            }
            if (Ready) await PublishSessionsAsync(token);
            await Task.Delay(tick, _time, token);
        }
    }

    private async Task ReceiveLoopAsync(ClientWebSocket socket, CancellationToken token)
    {
        var buffer = new byte[64 * 1024];
        using var message = new MemoryStream();
        while (socket.State == WebSocketState.Open)
        {
            message.SetLength(0);
            WebSocketReceiveResult result;
            do
            {
                result = await socket.ReceiveAsync(buffer, token);
                if (result.MessageType == WebSocketMessageType.Close) return;
                message.Write(buffer, 0, result.Count);
            } while (!result.EndOfMessage);
            Touch();
            if (result.MessageType != WebSocketMessageType.Text) continue; // 바이너리 프레임(터미널 스트림 등)은 쓰지 않음
            try { await HandleAsync(message.GetBuffer().AsSpan(0, (int)message.Length).ToArray(), token); }
            catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException or KeyNotFoundException) { }
        }
    }

    private async Task HandleAsync(byte[] json, CancellationToken token)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var msg = root.TryGetProperty("message", out var inner) && inner.ValueKind == JsonValueKind.Object ? inner : root;
        if (!msg.TryGetProperty("type", out var typeElement)) return;
        var payload = msg.TryGetProperty("payload", out var p) ? p : default;
        var publishSessions = false;
        IReadOnlyList<PaseoLimit>? updatedUsage = null;
        lock (_agents) switch (typeElement.GetString())
        {
            case "fetch_agents_response":
                // 구독 시작 시점의 전체 목록
                _agents.Clear();
                if (payload.TryGetProperty("entries", out var entries))
                    foreach (var entry in entries.EnumerateArray())
                        if (entry.TryGetProperty("agent", out var agent) && agent.TryGetProperty("id", out var id) && id.GetString() is { } agentId) _agents[agentId] = (agent.Clone(), Project(entry));
                Ready = true;
                RefreshKnownNativeKeys();
                publishSessions = true;
                break;
            case "agent_update" when Ready:
                if (payload.GetProperty("kind").GetString() == "upsert")
                {
                    var agent = payload.GetProperty("agent");
                    var agentId = agent.GetProperty("id").GetString()!;
                    // 업데이트에 project가 없으면 이전 배치를 유지
                    _agents[agentId] = (agent.Clone(), Project(payload) ?? (_agents.TryGetValue(agentId, out var known) ? known.Project : null));
                }
                else if (payload.TryGetProperty("agentId", out var removed) && removed.GetString() is { } removedId) _agents.Remove(removedId);
                RefreshKnownNativeKeys();
                publishSessions = true;
                break;
            case "usage.list_reports.update":
                if (payload.TryGetProperty("report", out var report) && report.TryGetProperty("id", out var reportId) && reportId.GetString() is { } key)
                {
                    if (PaseoMapper.ParseUsageReport(report) is { } limits) _usage[key] = limits;
                    else _usage.Remove(key);
                    updatedUsage = _usage.Values.SelectMany(x => x).ToArray();
                }
                break;
        }
        if (publishSessions) await PublishSessionsAsync(token);
        if (updatedUsage is not null) UsageChanged?.Invoke(updatedUsage);
    }

    private void RefreshKnownNativeKeys()
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (agent, _) in _agents.Values)
            if (agent.TryGetProperty("provider", out var p) && p.ValueKind == JsonValueKind.String
                && PaseoMapper.AgentTypeOf(p.GetString()) is { } type)
                foreach (var nativeId in PaseoMapper.NativeSessionIds(agent))
                    keys.Add(PaseoMapper.NativeKey(type, nativeId));
        _knownNativeKeys = keys;
    }

    private async Task PublishSessionsAsync(CancellationToken token)
    {
        await _publishGate.WaitAsync(token);
        try
        {
            var now = _time.GetUtcNow().UtcDateTime;
            AgentSession[] sessions;
            IReadOnlySet<string> nativeKeys;
            lock (_agents)
            {
                sessions = _agents.Values.Select(x => PaseoMapper.ToSession(x.Agent, now, x.Project)).OfType<AgentSession>().ToArray();
                nativeKeys = _knownNativeKeys;
            }
            SessionsChanged?.Invoke(sessions);
            if (SessionsReceived is { } receiver) await receiver(sessions, nativeKeys);
        }
        finally { _publishGate.Release(); }
    }

    private static JsonElement? Project(JsonElement holder) => holder.TryGetProperty("project", out var p) && p.ValueKind == JsonValueKind.Object ? p.Clone() : null;

    private void Touch() => Interlocked.Exchange(ref _lastReceiveTicks, _time.GetUtcNow().UtcTicks);

    private async Task SendAsync(ClientWebSocket socket, object message, CancellationToken token)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(message));
        await _sendGate.WaitAsync(token);
        try { await socket.SendAsync(bytes, WebSocketMessageType.Text, true, token); }
        finally { _sendGate.Release(); }
    }
}
