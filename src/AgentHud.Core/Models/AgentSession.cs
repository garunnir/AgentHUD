namespace AgentHud.Models;

public sealed record LimitWindow(double UsedPercent, DateTime ResetsAt)
{
    // 리셋 시각이 지났으면 새 창이 시작된 것이므로 0%
    public double PercentAt(DateTime nowUtc) => nowUtc >= ResetsAt ? 0 : UsedPercent;
}

public sealed record AgentSession
{
    public required string Id { get; init; }
    public required AgentType AgentType { get; init; }

    // Id의 "agent:" 뒤 대화 ID. 같은 대화를 여러 프로세스가 열면 Claude는 "@pid"를 붙여 Id를 구분하므로 그 부분은 뗀다
    public string? ConversationId
    {
        get
        {
            var separator = Id.IndexOf(':');
            if (separator < 0) return null;
            var value = Id[(separator + 1)..];
            var at = value.LastIndexOf('@');
            return at > 0 && at < value.Length - 1 && value[(at + 1)..].All(char.IsAsciiDigit) ? value[..at] : value;
        }
    }

    public AgentState State { get; init; }
    public bool HasUnreadCompletion { get; init; }
    public DateTimeOffset? CompletionDetectedAt { get; init; }
    public AgentState DisplayState => HasUnreadCompletion ? AgentState.Completed : State == AgentState.Completed ? AgentState.Idle : State;

    public int? ProcessId { get; init; }
    public string? ProjectPath { get; init; }
    public string? WorktreePath { get; init; }
    public string? TerminalTitle { get; init; }
    public string? SessionTitle { get; init; }
    public string? CurrentTask { get; init; }

    public DateTime StartedAt { get; init; }
    public DateTime LastActivityAt { get; init; }
    public bool IsActive { get; init; }
    public bool IsHeadless { get; init; }
    // Paseo 백그라운드 에이전트/워크스페이스 세션. 목록·알약에서 일반 세션 뒤에 표시한다
    public bool IsBackground { get; init; }
    // Antigravity: VS Code 확장(~/.gemini/antigravity) 세션만 대화 URI로 열 수 있음 (CLI 전용 ~/.gemini/antigravity-cli는 프로젝트 폴더만)
    public bool SupportsConversationUri { get; init; }
    // Paseo가 관리하는 세션이면 Paseo 에이전트 ID. 더블클릭은 VS Code 대신 Paseo 딥링크로 열고, 자동 재개·Remote Control 대상에서 뺀다
    public string? PaseoAgentId { get; init; }
    // Claude ScheduleWakeup으로 예약된 재개 시각(UTC). 이 시각 전의 idle은 완료가 아니라 예약 대기
    public DateTime? WakeupAt { get; init; }
    // 백그라운드 Bash/Agent가 아직 끝나지 않음. 끝나면 알림으로 에이전트가 재개되므로 idle은 완료가 아니다
    public bool HasBackgroundTasks { get; init; }
    public string? ParentSessionId { get; init; }
    // 사용량 한도로 끊긴 마지막 턴의 리셋 시각(UTC). 이후 새 턴이 시작되면 null
    public DateTime? RateLimitResetAt { get; init; }

    public ClaudeTelemetry? Claude { get; init; }
    public CodexTelemetry? Codex { get; init; }

    public string? ConversationUri => PaseoAgentId is not null || ConversationId is not { } conversation ? null : AgentType switch
    {
        AgentType.ClaudeCode => $"vscode://anthropic.claude-code/open?session={Uri.EscapeDataString(conversation)}",
        AgentType.Codex => $"vscode://openai.chatgpt/local/{Uri.EscapeDataString(conversation)}",
        AgentType.Antigravity when SupportsConversationUri => $"vscode://google.google-antigravity/open-conversation?cascadeId={Uri.EscapeDataString(conversation)}",
        _ => null
    };

    public OpenTarget? ResolveOpenTarget()
    {
        if (PaseoAgentId is { Length: > 0 } agentId) return new OpenTarget.PaseoAgent(agentId);
        var path = WorktreePath ?? ProjectPath;
        if (string.IsNullOrWhiteSpace(path)) return null;
        if (AgentType == AgentType.Cursor) return new OpenTarget.CursorProject(path);
        return ConversationUri is { } uri
            ? new OpenTarget.VsCodeConversation(path, uri)
            : new OpenTarget.VsCodeProject(path);
    }

    public string DisplayName => AgentType switch
    {
        AgentType.ClaudeCode => "Claude",
        AgentType.OpenCode => "OpenCode",
        AgentType.Cursor => "Cursor",
        AgentType.Antigravity => "Antigravity",
        _ => "Codex"
    };

    public string ProjectName => string.IsNullOrWhiteSpace(ProjectPath)
        ? Loc.T("Session.UnknownProject")
        : Path.GetFileName(ProjectPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
}
