using AgentHud.Discovery;
using AgentHud.Models;

namespace AgentHud.Usage;

public static class UsageLabels
{
    public const string FiveHour = "5h";
    public const string Week = "week";
    public const string Month = "month";
    public const string Auto = "auto";
    public const string Api = "api";
    public const string Plan = "plan";
    public const string Fable = "Fable";
    public const string Image = "image";
}

public sealed record UsageEntry(
    AgentType AgentType,
    string Label,
    double? UsedPercent,
    string Text,
    double? PacePercent = null,
    string? BarLabel = null,
    string? Prefix = null,
    string? GroupName = null,
    string? TextToolTip = null);

public sealed record ClaudeAccountRef(string OrgId, string Label);

public sealed record UsageInputs(
    IReadOnlyList<AgentSession> AllSessions,
    IReadOnlySet<AgentType> ShownAgents,
    bool IsPaseoActive,
    IReadOnlyList<PaseoLimit> PaseoLimits,
    Func<string?, ClaudeLimitSnapshot> ReadClaudeStatusLine,
    Func<string?, ClaudeLimitSnapshot> ReadClaudeApiSnapshot,
    IReadOnlyList<ClaudeAccountRef> ClaudeApiAccounts,
    double ClaudeBudget5h,
    double ClaudeBudgetWeek,
    OpenCodeGoUsage? OpenCodeGo,
    string OpenCodeWorkspaceId,
    string OpenCodeStatus,
    CursorUsage? Cursor,
    bool CursorHasCookies,
    string CursorStatus,
    AntigravityUsage? Antigravity,
    AntigravityImageQuota? AntigravityImage,
    bool ShowPaceMarker,
    DateTime NowUtc);

public sealed record UsageEvaluation(
    IReadOnlyList<UsageEntry> Entries,
    string ClaudeDetectedAccount,
    bool AntigravityFromPaseo);

// 모든 에이전트의 사용량 출처(Paseo / statusLine / 비공식 API / CLI / 이미지 쿼터)를
// 단일 순수 함수로 집계해 HUD 게이지 항목을 계산한다.
public static class UsageAggregator
{
    public static UsageEvaluation Evaluate(UsageInputs input)
    {
        var now = input.NowUtc;
        var rows = new List<UsageEntry>();
        var paseo = input.IsPaseoActive ? input.PaseoLimits : [];
        bool FromPaseo(AgentType type) => paseo.Any(x => x.Agent == type);

        var antigravityFromPaseo = FromPaseo(AgentType.Antigravity);
        var claudeDetectedAccount = "";

        // 1. Claude
        var claude = input.AllSessions.Where(x => x.AgentType == AgentType.ClaudeCode).ToArray();
        if (claude.Length > 0 && FromPaseo(AgentType.ClaudeCode))
        {
            rows.AddRange(PaseoEntries(paseo, AgentType.ClaudeCode, now));
        }
        else if (claude.Length > 0)
        {
            var focus = claude.OrderByDescending(x => x.LastActivityAt).First();
            var orgId = focus.Claude?.AccountOrgId;
            var accountLabel = focus.Claude?.AccountEmail
                ?? input.ClaudeApiAccounts.FirstOrDefault(x => string.Equals(x.OrgId, orgId, StringComparison.OrdinalIgnoreCase))?.Label
                ?? orgId;
            claudeDetectedAccount = string.IsNullOrWhiteSpace(accountLabel)
                ? Loc.T("Claude.DetectedUnknown")
                : Loc.F("Claude.Detected", accountLabel);

            var apiSnap = orgId is not null
                ? input.ReadClaudeApiSnapshot(orgId)
                : input.ClaudeApiAccounts.Count == 1
                    ? input.ReadClaudeApiSnapshot(input.ClaudeApiAccounts[0].OrgId)
                    : ClaudeLimitSnapshot.None;
            var statusSnap = input.ReadClaudeStatusLine(focus.Claude?.ConfigDir);
            var lastActivity = claude.Max(x => x.LastActivityAt).ToUniversalTime();
            var pick = ClaudeLimitPolicy.Pick(statusSnap, apiSnap, now, lastActivity);
            var sameOrgTokens = claude.Where(x => orgId is null || string.Equals(x.Claude?.AccountOrgId, orgId, StringComparison.OrdinalIgnoreCase)).ToArray();

            rows.Add(ClaudeLimitEntry(UsageLabels.FiveHour, pick.FiveHour, pick.FiveHourStale, pick.UpdatedAt, sameOrgTokens.Sum(x => x.Claude?.Tokens5h ?? 0), input.ClaudeBudget5h, now));
            rows.Add(ClaudeLimitEntry(UsageLabels.Week, pick.SevenDay, pick.SevenDayStale, pick.UpdatedAt, sameOrgTokens.Sum(x => x.Claude?.TokensWeek ?? 0), input.ClaudeBudgetWeek, now));
            if (pick.Fable is { } fable)
                rows.Add(ClaudeLimitEntry(UsageLabels.Fable, fable, pick.FableStale, pick.UpdatedAt, 0, 0, now));
        }

        // 2. Codex
        if (input.AllSessions.Any(x => x.AgentType == AgentType.Codex))
        {
            if (FromPaseo(AgentType.Codex))
            {
                rows.AddRange(PaseoEntries(paseo, AgentType.Codex, now));
            }
            else
            {
                var codex = input.AllSessions.Where(x => x.AgentType == AgentType.Codex && x.Codex?.PrimaryLimit is not null).MaxBy(x => x.LastActivityAt);
                if (codex is null)
                {
                    rows.Add(new(AgentType.Codex, "", null, Loc.T("Usage.NoLimitInfo")));
                }
                else
                {
                    rows.Add(WindowEntry(AgentType.Codex, UsageLabels.FiveHour, codex.Codex!.PrimaryLimit!, now));
                    if (codex.Codex.SecondaryLimit is { } week)
                        rows.Add(WindowEntry(AgentType.Codex, UsageLabels.Week, week, now));
                }
            }
        }

        // 3. OpenCode Go
        if (input.OpenCodeGo is { } go)
        {
            rows.Add(WindowEntry(AgentType.OpenCode, UsageLabels.FiveHour, go.FiveHour, now) with { PacePercent = null });
            rows.Add(WindowEntry(AgentType.OpenCode, UsageLabels.Week, go.Week, now) with { PacePercent = null });
            rows.Add(WindowEntry(AgentType.OpenCode, UsageLabels.Month, go.Month, now) with { PacePercent = null });
        }
        else if (!string.IsNullOrEmpty(input.OpenCodeWorkspaceId))
        {
            rows.Add(new(AgentType.OpenCode, "Go", null, input.OpenCodeStatus));
        }

        // 4. Cursor (활성 Cursor 세션이 있을 때만 게이지 표시)
        if (input.AllSessions.Any(x => x.AgentType == AgentType.Cursor))
        {
            if (input.Cursor is { } cursor)
            {
                if (cursor.Auto is { } auto) rows.Add(WindowEntry(AgentType.Cursor, UsageLabels.Auto, auto, now) with { PacePercent = null });
                if (cursor.Api is { } api) rows.Add(WindowEntry(AgentType.Cursor, UsageLabels.Api, api, now) with { PacePercent = null });
                if (cursor.Plan is { } plan) rows.Add(WindowEntry(AgentType.Cursor, UsageLabels.Plan, plan, now) with { PacePercent = null });
            }
            else if (input.CursorHasCookies)
            {
                rows.Add(new(AgentType.Cursor, "Cursor", null, input.CursorStatus));
            }
        }

        // 5. Antigravity
        if (antigravityFromPaseo)
        {
            rows.AddRange(PaseoEntries(paseo, AgentType.Antigravity, now));
        }
        else if (input.Antigravity is { Groups.Count: > 0 } agy)
        {
            var groups = agy.Groups.Where(g => g.InUse).DefaultIfEmpty(agy.Groups[0]).ToArray();
            foreach (var group in groups)
            {
                var prefix = group == agy.Groups[0] ? null : group.Name[..Math.Min(1, group.Name.Length)] + " ";
                if (group.FiveHour is { } five)
                    rows.Add(WindowEntry(AgentType.Antigravity, UsageLabels.FiveHour, five, now) with { Prefix = prefix, GroupName = group.Name });
                if (group.Week is { } week)
                    rows.Add(WindowEntry(AgentType.Antigravity, UsageLabels.Week, week, now) with { Prefix = prefix, GroupName = group.Name });
            }
        }

        if (input.AntigravityImage is { } img)
        {
            var pct = img.Exhausted ? 100 : img.Cap is { } c ? Math.Min(100, img.Used * 100.0 / c) : 0;
            var baseEntry = WindowEntry(AgentType.Antigravity, UsageLabels.Image, new(pct, img.ResetsAt), now) with
            {
                PacePercent = null,
                GroupName = Loc.T("Usage.ImageGroup"),
                TextToolTip = Loc.T("Usage.ImageTip")
            };
            rows.Add(img.Cap is { } cap
                ? baseEntry with { BarLabel = $"{Math.Max(0, cap - img.Used)}/{cap}" }
                : baseEntry with { UsedPercent = null, Text = Loc.F("Usage.ImageCount", img.Used) + (baseEntry.Text.Length > 0 ? " · " + baseEntry.Text : "") });
        }

        rows.RemoveAll(x => !input.ShownAgents.Contains(x.AgentType));
        if (!input.ShowPaceMarker)
        {
            for (var i = 0; i < rows.Count; i++)
                rows[i] = rows[i] with { PacePercent = null };
        }

        return new UsageEvaluation(rows, claudeDetectedAccount, antigravityFromPaseo);
    }

    private static IEnumerable<UsageEntry> PaseoEntries(IReadOnlyList<PaseoLimit> all, AgentType type, DateTime now)
    {
        var groups = all.Where(x => x.Agent == type).GroupBy(x => x.Group ?? "").ToArray();
        if (groups.Length == 0) yield break;
        var first = groups[0].Key;
        var shown = groups.Where(g => g.Any(x => x.Window.UsedPercent > 0 || x.Window.ResetsAt != DateTime.MaxValue)).DefaultIfEmpty(groups[0]);
        foreach (var group in shown)
        {
            foreach (var limit in group)
            {
                var entry = WindowEntry(type, limit.Label, limit.Window, now);
                if (limit.Length != TimeSpan.FromHours(5) && limit.Length != TimeSpan.FromDays(7))
                    entry = entry with { PacePercent = null };
                yield return group.Key.Length == 0
                    ? entry
                    : entry with { Prefix = group.Key == first ? null : group.Key[..1] + " ", GroupName = group.Key };
            }
        }
    }

    private static UsageEntry ClaudeBudgetEntry(string label, long tokens, double budgetM) =>
        budgetM <= 0
            ? new(AgentType.ClaudeCode, label, null, Loc.F("Usage.Tokens", FormatTokens(tokens)))
            : new(AgentType.ClaudeCode, label, Math.Min(100, tokens / (budgetM * 1_000_000) * 100), $"{FormatTokens(tokens)}/{budgetM:0.#}M");

    private static UsageEntry ClaudeLimitEntry(string label, LimitWindow? window, bool stale, DateTime updatedAtUtc, long tokens, double budgetM, DateTime now) =>
        window is null
            ? ClaudeBudgetEntry(label, tokens, budgetM)
            : !stale
                ? WindowEntry(AgentType.ClaudeCode, label, window, now)
                : new(AgentType.ClaudeCode, label, null,
                    window.ResetsAt <= now ? Loc.T("Usage.Stale") : Loc.F("Usage.StaleValue", window.UsedPercent),
                    TextToolTip: Loc.F("Usage.StaleTip", updatedAtUtc.ToLocalTime()));

    private static UsageEntry WindowEntry(AgentType agent, string label, LimitWindow window, DateTime now)
    {
        var used = window.PercentAt(now);
        var left = window.ResetsAt - now;
        var maxResetDays = label is UsageLabels.Month or UsageLabels.Plan ? 32 : 8;
        var reset = left <= TimeSpan.Zero || left > TimeSpan.FromDays(maxResetDays)
            ? ""
            : left.TotalHours >= 24
                ? Loc.F("Usage.ResetDays", left.TotalDays)
                : Loc.F("Usage.ResetHoursMinutes", (int)left.TotalHours, left.Minutes);
        var length = label == UsageLabels.FiveHour ? TimeSpan.FromHours(5) : TimeSpan.FromDays(7);
        double? pace = left <= TimeSpan.Zero || left > length ? null : left / length * 100;
        return new(agent, label, used, reset, pace);
    }

    public static string FormatTokens(long n) =>
        n >= 1_000_000 ? $"{n / 1_000_000.0:0.0}M" : n >= 1_000 ? $"{n / 1_000.0:0.0}K" : n.ToString();
}
