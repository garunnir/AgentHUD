using AgentHud.Discovery;
using AgentHud.Models;
using AgentHud.Usage;

namespace AgentHud.Tests;

public sealed class UsageAggregatorTests
{
    private static readonly DateTime Now = new(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);

    private static UsageInputs EmptyInputs(
        IReadOnlyList<AgentSession>? sessions = null,
        IReadOnlySet<AgentType>? shown = null)
    {
        var all = sessions ?? [];
        var shownSet = shown ?? all.Select(x => x.AgentType).ToHashSet();
        return new UsageInputs(
            AllSessions: all,
            ShownAgents: shownSet,
            IsPaseoActive: false,
            PaseoLimits: [],
            ReadClaudeStatusLine: _ => ClaudeLimitSnapshot.None,
            ReadClaudeApiSnapshot: _ => ClaudeLimitSnapshot.None,
            ClaudeApiAccounts: [],
            ClaudeBudget5h: 0,
            ClaudeBudgetWeek: 0,
            OpenCodeGo: null,
            OpenCodeWorkspaceId: "",
            OpenCodeStatus: "",
            Cursor: null,
            CursorHasCookies: false,
            CursorStatus: "",
            Antigravity: null,
            AntigravityImage: null,
            ShowPaceMarker: true,
            NowUtc: Now);
    }

    [Fact]
    public void HidesAgentsNotInShownSetAndRespectsPaceToggle()
    {
        var codex = new AgentSession
        {
            Id = "codex:1",
            AgentType = AgentType.Codex,
            LastActivityAt = Now,
            Codex = new CodexTelemetry(new LimitWindow(40, Now.AddHours(2)), new LimitWindow(15, Now.AddDays(3)))
        };

        var hidden = UsageAggregator.Evaluate(EmptyInputs([codex], shown: new HashSet<AgentType>()));
        Assert.Empty(hidden.Entries);

        var shownWithPace = UsageAggregator.Evaluate(EmptyInputs([codex]));
        Assert.Equal(2, shownWithPace.Entries.Count);
        Assert.NotNull(shownWithPace.Entries[0].PacePercent);
        Assert.Equal(40, shownWithPace.Entries[0].UsedPercent);

        var noPace = UsageAggregator.Evaluate(EmptyInputs([codex]) with { ShowPaceMarker = false });
        Assert.All(noPace.Entries, e => Assert.Null(e.PacePercent));
    }

    [Fact]
    public void PrefersPaseoLimitsAndSignalsAntigravityPause()
    {
        var claude = new AgentSession { Id = "paseo:c1", AgentType = AgentType.ClaudeCode, LastActivityAt = Now };
        var agy = new AgentSession { Id = "paseo:g1", AgentType = AgentType.Antigravity, LastActivityAt = Now };
        var paseoLimits = new PaseoLimit[]
        {
            new(AgentType.ClaudeCode, "5h", null, new LimitWindow(55, Now.AddHours(2)), TimeSpan.FromHours(5)),
            new(AgentType.Antigravity, "5h", "Gemini", new LimitWindow(20, Now.AddHours(3)), TimeSpan.FromHours(5)),
            new(AgentType.Antigravity, "5h", "Claude & GPT", new LimitWindow(0, DateTime.MaxValue), TimeSpan.FromHours(5))
        };

        var eval = UsageAggregator.Evaluate(EmptyInputs([claude, agy]) with
        {
            IsPaseoActive = true,
            PaseoLimits = paseoLimits
        });

        Assert.True(eval.AntigravityFromPaseo);
        Assert.Equal("", eval.ClaudeDetectedAccount);
        Assert.Equal(2, eval.Entries.Count);
        Assert.Contains(eval.Entries, e => e.AgentType == AgentType.ClaudeCode && e.UsedPercent == 55);
        // Unused second Antigravity group ("Claude & GPT") is suppressed when Gemini is in use
        Assert.Single(eval.Entries, e => e.AgentType == AgentType.Antigravity && e.GroupName == "Gemini");
    }

    [Fact]
    public void ClaudeMultiAccountBudgetAndStaleFallback()
    {
        var s1 = new AgentSession
        {
            Id = "claude:1",
            AgentType = AgentType.ClaudeCode,
            LastActivityAt = Now,
            Claude = new ClaudeTelemetry(Tokens5h: 500_000, TokensWeek: 2_000_000, AccountOrgId: "org-a", AccountEmail: "a@test.com", ConfigDir: @"C:\a")
        };
        var s2 = new AgentSession
        {
            Id = "claude:2",
            AgentType = AgentType.ClaudeCode,
            LastActivityAt = Now.AddMinutes(-10),
            Claude = new ClaudeTelemetry(Tokens5h: 999_000, TokensWeek: 999_000, AccountOrgId: "org-b", AccountEmail: "b@test.com", ConfigDir: @"C:\b")
        };

        // No limit snapshot -> token budget for same org only
        var budgetEval = UsageAggregator.Evaluate(EmptyInputs([s1, s2]) with { ClaudeBudget5h = 2.0, ClaudeBudgetWeek = 0 });
        Assert.Contains("a@test.com", budgetEval.ClaudeDetectedAccount);
        Assert.Equal(25, budgetEval.Entries[0].UsedPercent);
        Assert.Equal("500.0K/2M", budgetEval.Entries[0].Text);
        Assert.Null(budgetEval.Entries[1].UsedPercent);
        Assert.Contains("2.0M", budgetEval.Entries[1].Text);

        // Stale snapshot -> TextToolTip populated, no bar
        var staleSnap = new ClaudeLimitSnapshot(ClaudeLimitSource.StatusLine, new LimitWindow(30, Now.AddHours(1)), new LimitWindow(10, Now.AddDays(2)), Now.AddHours(-20));
        var staleEval = UsageAggregator.Evaluate(EmptyInputs([s1]) with { ReadClaudeStatusLine = _ => staleSnap });
        Assert.Null(staleEval.Entries[0].UsedPercent);
        Assert.NotNull(staleEval.Entries[0].TextToolTip);
    }

    [Fact]
    public void AntigravityImageQuotaFormatsWithAndWithoutCap()
    {
        var agy = new AgentSession { Id = "antigravity:1", AgentType = AgentType.Antigravity, LastActivityAt = Now };
        var withCap = UsageAggregator.Evaluate(EmptyInputs([agy]) with
        {
            AntigravityImage = new AntigravityImageQuota(Used: 2, Cap: 5, Exhausted: false, ResetsAt: Now.AddHours(2))
        });
        var imgRow = Assert.Single(withCap.Entries);
        Assert.Equal("3/5", imgRow.BarLabel);
        Assert.Equal(40, imgRow.UsedPercent);

        var withoutCap = UsageAggregator.Evaluate(EmptyInputs([agy]) with
        {
            AntigravityImage = new AntigravityImageQuota(Used: 2, Cap: null, Exhausted: false, ResetsAt: Now.AddHours(2))
        });
        var countRow = Assert.Single(withoutCap.Entries);
        Assert.Null(countRow.UsedPercent);
        Assert.Contains("2", countRow.Text);
    }
}
