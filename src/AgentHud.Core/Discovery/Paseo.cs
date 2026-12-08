using System.Text.Json;
using AgentHud.Models;

namespace AgentHud.Discovery;

// 세션 정보 출처. Auto: Paseo 데몬이 떠 있으면 Paseo, 아니면 로컬 세션 파일
public enum PaseoMode { Auto, Native, Paseo }

// Paseo 사용량 보고서의 한 창. Label은 UsageRow 상수("5h", "week", "month", 모델명)와 맞춘다
public sealed record PaseoLimit(AgentType Agent, string Label, string? Group, LimitWindow Window, TimeSpan? Length);

// ~/.paseo(또는 PASEO_HOME)의 데몬 주소와 서버 ID. 확인한 버전: Paseo 데스크톱 데몬 0.18.2
public sealed record PaseoHome(string Root, Uri Endpoint, string? ServerId)
{
    // paseoHome: PASEO_HOME 환경 변수 값(호출하는 쪽이 넘김). 없으면 ~/.paseo
    public static PaseoHome? Discover(string home, string? paseoHome = null)
    {
        var root = paseoHome is { Length: > 0 } env ? env : Path.Combine(home, ".paseo");
        if (!Directory.Exists(root)) return null;
        var listen = "127.0.0.1:6767";
        try
        {
            // paseo.pid: {"pid":..,"listen":"127.0.0.1:6767","serverId":"srv_..",..}
            var pidFile = Path.Combine(root, "paseo.pid");
            if (File.Exists(pidFile))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(pidFile));
                if (doc.RootElement.TryGetProperty("listen", out var l) && l.GetString() is { Length: > 0 } value) listen = value;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        // 소켓·파이프 경로(호스트:포트가 아닌 값)는 지원하지 않음
        if (!Uri.TryCreate($"ws://{listen}/ws", UriKind.Absolute, out var endpoint) || endpoint.Port <= 0) return null;
        string? serverId = null;
        try { var file = Path.Combine(root, "server-id"); if (File.Exists(file)) serverId = File.ReadAllText(file).Trim() is { Length: > 0 } s ? s : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return new(root, endpoint, serverId);
    }

    // Paseo.exe 인자로 넘기면 실행 중인 인스턴스가 second-instance에서 받아 해당 에이전트로 이동(@getpaseo/protocol agent-deep-link).
    // paseo: 프로토콜은 레지스트리에 등록되지 않으므로 셸 실행으로는 열리지 않는다
    public static string AgentDeepLink(string serverId, string agentId) => $"paseo://h/{Uri.EscapeDataString(serverId)}/agent/{Uri.EscapeDataString(agentId)}";
}

public static class PaseoMapper
{
    public static AgentType? AgentTypeOf(string? provider) => provider switch
    {
        "claude" => AgentType.ClaudeCode,
        "codex" => AgentType.Codex,
        "antigravity" => AgentType.Antigravity,
        "opencode" => AgentType.OpenCode,
        "cursor" => AgentType.Cursor,
        _ => null
    };

    // fetch_agents_response의 entries[].agent / agent_update의 payload.agent (AgentSnapshotPayload), project는 같은 항목의 ProjectPlacementPayload
    public static AgentSession? ToSession(JsonElement agent, DateTime nowUtc, JsonElement? project = null)
    {
        if (Bool(agent, "internal")) return null;
        if (agent.TryGetProperty("archivedAt", out var archived) && archived.ValueKind == JsonValueKind.String) return null;
        if (Str(agent, "id") is not { } id || AgentTypeOf(Str(agent, "provider")) is not { } type) return null;
        var status = Str(agent, "status");
        var updated = Time(agent, "updatedAt") ?? nowUtc;
        var created = Time(agent, "createdAt") ?? updated;
        // 승인·질문 대기는 디스크 JSON에 없고 실시간 스냅샷의 pendingPermissions에만 있다
        string? waiting = null;
        if (agent.TryGetProperty("pendingPermissions", out var pending) && pending.ValueKind == JsonValueKind.Array)
            foreach (var request in pending.EnumerateArray())
            {
                var kind = Str(request, "kind");
                if (kind == "question") { waiting = kind; break; }
                waiting ??= kind ?? "tool";
            }
        var backgroundRunning = agent.TryGetProperty("backgroundWork", out var bg) && bg.ValueKind == JsonValueKind.Object
            && (bg.TryGetProperty("runningCount", out var rc) ? rc.GetInt32() : bg.TryGetProperty("count", out var c) ? c.GetInt32() : 0) > 0;
        var lastError = Str(agent, "lastError");
        DateTime? resetAt = null;
        var attention = Bool(agent, "requiresAttention") ? Str(agent, "attentionReason") : null;
        var state = waiting switch
        {
            "question" => AgentState.WaitingForInput,
            not null => AgentState.WaitingForApproval,
            _ => status switch
            {
                "running" => AgentState.Working,
                "initializing" => AgentState.Starting,
                "error" => AgentState.Error,
                "closed" => AgentState.Stopped,
                _ when backgroundRunning => AgentState.Monitoring,
                // Paseo에서 아직 안 읽은 완료. 오래된 것까지 HUD 시작 때 체크로 띄우지 않도록 최근 5분만
                _ when attention == "finished" && Time(agent, "attentionTimestamp") is { } at && nowUtc - at < TimeSpan.FromMinutes(5) => AgentState.Completed,
                _ => AgentState.Idle
            }
        };
        if (state is AgentState.Idle or AgentState.Error && RateLimitParser.LooksLikeUsageLimit(lastError))
        {
            state = AgentState.RateLimited;
            resetAt = RateLimitParser.ParseReset(lastError, updated);
        }
        return new AgentSession
        {
            Id = "paseo:" + id,
            PaseoAgentId = id,
            AgentType = type,
            State = state,
            ProjectPath = Str(agent, "cwd"),
            // 에이전트 title은 첫 메시지 그대로라, Paseo가 생성한 작업공간 제목(영어)이 있으면 그것을 쓴다
            SessionTitle = WorkspaceTitle(project) ?? Str(agent, "title"),
            StartedAt = created,
            LastActivityAt = updated,
            IsActive = status is "running" or "initializing" || waiting is not null || backgroundRunning,
            IsBackground = Bool(agent, "background") || (project is { ValueKind: JsonValueKind.Object } proj && Bool(proj, "background")),
            HasBackgroundTasks = backgroundRunning,
            RateLimitResetAt = resetAt
        };
    }

    // project.workspaceName: Paseo가 제목을 생성했으면 그 제목, 아니면 브랜치·프로젝트 이름(main 등)이라 제목으로 쓰지 않음
    public static string? WorkspaceTitle(JsonElement? project)
    {
        if (project is not { ValueKind: JsonValueKind.Object } p || Str(p, "workspaceName") is not { Length: > 0 } name) return null;
        var branch = p.TryGetProperty("checkout", out var checkout) ? Str(checkout, "currentBranch") : null;
        return string.Equals(name, branch, StringComparison.Ordinal) || string.Equals(name, Str(p, "projectName"), StringComparison.Ordinal) ? null : name;
    }

    // 로컬 공급자 세션(Claude·Codex 등)과 중복 비교할 때 쓰는 정규 키
    public static string NativeKey(AgentType type, string conversationId) => $"{type}:{conversationId}";

    // Paseo 에이전트 스냅샷이 가리키는 네이티브 대화 ID들(persistence/runtimeInfo). 비어 있으면 빈 열거
    public static IEnumerable<string> NativeSessionIds(JsonElement agent)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        static string? Unwrap(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            if (!raw.StartsWith("plugin:", StringComparison.Ordinal)) return raw;
            try
            {
                using var doc = JsonDocument.Parse(raw.AsMemory("plugin:".Length));
                if (doc.RootElement.TryGetProperty("data", out var data) && Str(data, "sessionId") is { Length: > 0 } inner) return inner;
            }
            catch (JsonException) { }
            return raw;
        }
        IEnumerable<string?> RawCandidates()
        {
            if (agent.TryGetProperty("persistence", out var p) && p.ValueKind == JsonValueKind.Object)
            {
                yield return Str(p, "sessionId");
                yield return Str(p, "nativeHandle");
                if (p.TryGetProperty("metadata", out var m) && m.ValueKind == JsonValueKind.Object)
                {
                    yield return Str(m, "threadId");
                    if (m.TryGetProperty("pluginProviderPersistence", out var pp) && pp.ValueKind == JsonValueKind.Object
                        && pp.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
                        yield return Str(data, "sessionId");
                }
            }
            if (agent.TryGetProperty("runtimeInfo", out var r) && r.ValueKind == JsonValueKind.Object)
                yield return Str(r, "sessionId");
        }
        foreach (var raw in RawCandidates())
            if (Unwrap(raw) is { Length: > 0 } id && seen.Add(id)) yield return id;
    }

    // usage.list_reports.update의 payload.report. 사용할 수 없는 보고서(로그아웃 등)나 모르는 출처면 null
    public static IReadOnlyList<PaseoLimit>? ParseUsageReport(JsonElement report)
    {
        if (AgentTypeOf(Str(report, "sourceId")) is not { } type) return null;
        if (!report.TryGetProperty("report", out var body) || Str(body, "status") != "available") return null;
        if (!body.TryGetProperty("windows", out var windows) || windows.ValueKind != JsonValueKind.Array) return null;
        var limits = new List<PaseoLimit>();
        foreach (var w in windows.EnumerateArray())
        {
            if (!w.TryGetProperty("usedPct", out var used) || used.ValueKind != JsonValueKind.Number) continue;
            var id = Str(w, "id") ?? "";
            var label = Str(w, "label") ?? "";
            TimeSpan? length = w.TryGetProperty("durationSeconds", out var d) && d.ValueKind == JsonValueKind.Number ? TimeSpan.FromSeconds(d.GetDouble()) : null;
            var name = NormalizeLabel(id, Str(w, "shortLabel") ?? label, ref length);
            // "Gemini · 5h", "Claude & GPT · Weekly"처럼 기간 앞에 붙은 이름은 한도 그룹("Weekly · Fable"은 모델별 창이라 그룹 아님)
            var parts = label.Split('·', 2, StringSplitOptions.TrimEntries);
            var group = parts.Length == 2 && parts[1].ToLowerInvariant() is "5h" or "weekly" or "week" or "daily" or "monthly" or "30-day" ? parts[0] : null;
            var resetsAt = Time(w, "resetsAt") ?? DateTime.MaxValue; // 리셋 시각이 없으면(미사용 창) 값을 그대로 유지
            limits.Add(new(type, name, group, new LimitWindow(Math.Clamp(used.GetDouble(), 0, 100), resetsAt), length));
        }
        return limits;
    }

    private static string NormalizeLabel(string id, string fallback, ref TimeSpan? length)
    {
        if (id.StartsWith("weekly_model_", StringComparison.Ordinal) && id.Length > "weekly_model_".Length)
            return char.ToUpperInvariant(id["weekly_model_".Length]) + id[("weekly_model_".Length + 1)..];
        var seconds = length?.TotalSeconds;
        if (seconds == 18000 || id is "five_hour" || id.EndsWith("-5h", StringComparison.Ordinal)) { length ??= TimeSpan.FromHours(5); return "5h"; }
        if (seconds == 604800 || id is "weekly" || id.EndsWith("-weekly", StringComparison.Ordinal)) { length ??= TimeSpan.FromDays(7); return "week"; }
        if (seconds is >= 2419200 and <= 2678400) return "month";
        return fallback;
    }

    private static string? Str(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    private static bool Bool(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
    private static DateTime? Time(JsonElement e, string name) => Str(e, name) is { } s && DateTimeOffset.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var t) ? t.UtcDateTime : null;
}
