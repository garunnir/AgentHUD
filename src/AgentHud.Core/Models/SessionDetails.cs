namespace AgentHud.Models;

// 더블클릭 시 세션을 여는 대상(단일 진실 원천 — 힌트 표시와 실제 실행이 같은 분기를 공유)
public abstract record OpenTarget
{
    private OpenTarget() { }

    public sealed record PaseoAgent(string AgentId) : OpenTarget;
    public sealed record VsCodeConversation(string FolderPath, string ConversationUri) : OpenTarget;
    public sealed record VsCodeProject(string FolderPath) : OpenTarget;
    public sealed record CursorProject(string FolderPath) : OpenTarget;
}

public sealed record ClaudeTelemetry(
    long Tokens5h = 0,
    long TokensWeek = 0,
    string? AccountOrgId = null,
    string? AccountEmail = null,
    string? ConfigDir = null);

public sealed record CodexTelemetry(
    LimitWindow? PrimaryLimit = null,
    LimitWindow? SecondaryLimit = null);
