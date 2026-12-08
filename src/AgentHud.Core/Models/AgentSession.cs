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
    public string DisplayTitle => string.IsNullOrWhiteSpace(SessionTitle) ? Loc.T("Session.Untitled") : SessionTitle;
    // Execution modes of the live processes sharing this conversation.
    public bool IsHeadless { get; init; }
    // Paseo 백그라운드 에이전트/워크스페이스 세션. 목록·알약에서 일반 세션 뒤에 표시한다
    public bool IsBackground { get; init; }
    // Antigravity: VS Code 확장(~/.gemini/antigravity) 세션만 대화 URI로 열 수 있음 (CLI 전용 ~/.gemini/antigravity-cli는 프로젝트 폴더만)
    public bool SupportsConversationUri { get; init; }
    // 더블클릭 시 VS Code에 전달할 대화 URI (확장 핸들러가 확인된 에이전트만)
    // Paseo가 관리하는 세션이면 Paseo 에이전트 ID. 더블클릭은 VS Code 대신 Paseo 딥링크로 열고, 자동 재개·Remote Control 대상에서 뺀다
    public string? PaseoAgentId { get; init; }
    public string? ConversationUri => PaseoAgentId is not null || ConversationId is not { } conversation ? null : AgentType switch
    {
        AgentType.ClaudeCode => $"vscode://anthropic.claude-code/open?session={Uri.EscapeDataString(conversation)}",
        AgentType.Codex => $"vscode://openai.chatgpt/local/{Uri.EscapeDataString(conversation)}",
        AgentType.Antigravity when SupportsConversationUri => $"vscode://google.google-antigravity/open-conversation?cascadeId={Uri.EscapeDataString(conversation)}",
        _ => null
    };
    // 행에 마우스를 올리면 제목 자리에 보이는 더블클릭 동작 (MainWindow.OpenInVsCode와 맞출 것)
    public string? OpenHint => PaseoAgentId is not null ? Loc.T("Session.OpenPaseo") : string.IsNullOrWhiteSpace(WorktreePath ?? ProjectPath) ? null : Loc.T(AgentType switch
    {
        AgentType.Cursor => "Session.OpenCursorProject",
        _ when ConversationUri is not null => "Session.OpenVsCodeConversation",
        _ => "Session.OpenVsCodeProject"
    });
    public bool HasOpenHint => OpenHint is not null;
    public string? CurrentTask { get; init; }
    public DateTime StartedAt { get; init; }
    public DateTime LastActivityAt { get; init; }
    public bool IsActive { get; init; }
    // Claude ScheduleWakeup으로 예약된 재개 시각(UTC). 이 시각 전의 idle은 완료가 아니라 예약 대기
    public DateTime? WakeupAt { get; init; }
    // 백그라운드 Bash/Agent가 아직 끝나지 않음. 끝나면 알림으로 에이전트가 재개되므로 idle은 완료가 아니다
    public bool HasBackgroundTasks { get; init; }
    public string? ParentSessionId { get; init; }
    // 사용량 한도로 끊긴 마지막 턴의 리셋 시각(UTC). 이후 새 턴이 시작되면 null
    public DateTime? RateLimitResetAt { get; init; }
    // Claude: 최근 5시간 토큰(입력+출력+캐시 생성). 캐시 읽기는 제외
    public long Tokens5h { get; init; }
    public long TokensWeek { get; init; }
    // Claude Code oauthAccount.organizationUuid — 복수 계정 사용량 매칭용(비밀 아님)
    public string? AccountOrgId { get; init; }
    public string? AccountEmail { get; init; }
    // Claude: 세션이 속한 설정 루트(~/.claude 또는 CLAUDE_CONFIG_DIR) - 루트별 statusLine 한도 매칭용
    public string? ClaudeConfigDir { get; init; }
    // Codex: token_count.rate_limits의 5시간(primary)·주간(secondary) 창
    public LimitWindow? PrimaryLimit { get; init; }
    public LimitWindow? SecondaryLimit { get; init; }
    public string StatusTip => RateLimitResetAt is { } reset && DisplayState == AgentState.RateLimited
        ? Loc.F("Session.RateLimitedReset", reset.ToLocalTime()) : DisplayState.ToString();
    public string DisplayName => AgentType switch { AgentType.ClaudeCode => "Claude", AgentType.OpenCode => "OpenCode", AgentType.Cursor => "Cursor", AgentType.Antigravity => "Antigravity", _ => "Codex" };
    public string ProjectName => string.IsNullOrWhiteSpace(ProjectPath) ? Loc.T("Session.UnknownProject") : Path.GetFileName(ProjectPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
}
