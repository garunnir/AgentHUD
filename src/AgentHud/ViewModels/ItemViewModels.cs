using System.Windows;
using System.Windows.Media;
using AgentHud.Models;
using AgentHud.Sessions;
using AgentHud.Usage;

namespace AgentHud.ViewModels;

// HUD 세션 목록 한 행의 표시 모델 (도메인 AgentSession에서 UI 문구·힌트를 분리)
public sealed record SessionRowViewModel(AgentSession Session)
{
    public string Id => Session.Id;
    public AgentType AgentType => Session.AgentType;
    public AgentState DisplayState => Session.DisplayState;
    public string DisplayName => Session.DisplayName;
    public string ProjectName => Session.ProjectName;
    public string? ProjectPath => Session.ProjectPath;
    public bool IsActive => Session.IsActive;
    public bool IsHeadless => Session.IsHeadless;
    public string DisplayTitle => string.IsNullOrWhiteSpace(Session.SessionTitle) ? Loc.T("Session.Untitled") : Session.SessionTitle;

    public string? OpenHint => Session.ResolveOpenTarget() switch
    {
        OpenTarget.PaseoAgent => Loc.T("Session.OpenPaseo"),
        OpenTarget.CursorProject => Loc.T("Session.OpenCursorProject"),
        OpenTarget.VsCodeConversation => Loc.T("Session.OpenVsCodeConversation"),
        OpenTarget.VsCodeProject => Loc.T("Session.OpenVsCodeProject"),
        _ => null
    };

    public bool HasOpenHint => OpenHint is not null;

    public string StatusTip => Session.RateLimitResetAt is { } reset && Session.DisplayState == AgentState.RateLimited
        ? Loc.F("Session.RateLimitedReset", reset.ToLocalTime())
        : Session.DisplayState.ToString();
}

// 헤더·알약의 헤드리스 묶음 한 칸
public sealed record HeadlessGroupViewModel(AgentType AgentType, int Running, string Tip, bool HasProblem)
{
    public Brush CountBrush => HasProblem ? Brushes.IndianRed : Brushes.White;

    public static HeadlessGroupViewModel FromSummary(HeadlessGroupSummary g)
    {
        static string TitleOf(AgentSession s) => string.IsNullOrWhiteSpace(s.SessionTitle) ? Loc.T("Session.Untitled") : s.SessionTitle;
        var lines = g.Running.Select(x => $"▶ {TitleOf(x)} · {x.ProjectName} ({x.DisplayState})")
            .Concat(g.RecentCompleted.Select(x => $"✓ {TitleOf(x)} · {x.ProjectName}"));
        var tip = string.Join(Environment.NewLine, lines.Prepend(Loc.F("Headless.Tip", g.Running[0].DisplayName)));
        return new(g.AgentType, g.RunningCount, tip, g.HasProblem);
    }
}

// 하단 사용량 한 줄의 WPF 표시 모델
public sealed record UsageRowViewModel(
    AgentType AgentType,
    string Label,
    double? UsedPercent,
    string Text,
    double? PacePercent = null,
    string? BarLabel = null,
    string? Prefix = null,
    string? GroupName = null,
    string? TextToolTip = null)
{
    public static UsageRowViewModel FromEntry(UsageEntry e) =>
        new(e.AgentType, e.Label, e.UsedPercent, e.Text, e.PacePercent, e.BarLabel, e.Prefix, e.GroupName, e.TextToolTip);

    public GridLength PaceLeft => new(PacePercent ?? 0, GridUnitType.Star);
    public GridLength PaceRight => new(100 - (PacePercent ?? 0), GridUnitType.Star);
    public Visibility PaceVisibility => PacePercent is null ? Visibility.Collapsed : Visibility.Visible;

    public string DisplayLabel => Prefix + Label switch
    {
        UsageLabels.Week => Loc.T("Usage.Week"),
        UsageLabels.Month => Loc.T("Usage.Month"),
        UsageLabels.Auto => Loc.T("Usage.Auto"),
        UsageLabels.Api => Loc.T("Usage.Api"),
        UsageLabels.Plan => Loc.T("Usage.Plan"),
        UsageLabels.Image => Loc.T("Usage.Image"),
        _ => Label
    };

    public string? BarToolTip => PacePercent is { } p ? Loc.F("Usage.PaceTip", p) : null;

    public string AgentName => (AgentType switch
    {
        AgentType.ClaudeCode => "Claude",
        AgentType.OpenCode => "OpenCode",
        AgentType.Cursor => "Cursor",
        AgentType.Antigravity => "Antigravity",
        _ => "Codex"
    }) + (GroupName is { Length: > 0 } g ? " · " + g : "");

    public double Value => 100 - (UsedPercent ?? 0);
    public string BarText => BarLabel ?? $"{Value:0}%";
    public Visibility BarVisibility => UsedPercent is null ? Visibility.Collapsed : Visibility.Visible;

    public Brush Fill => UsedPercent switch
    {
        >= 90 => Brushes.IndianRed,
        >= 70 => Brushes.Goldenrod,
        _ => Brushes.SteelBlue
    };
}
