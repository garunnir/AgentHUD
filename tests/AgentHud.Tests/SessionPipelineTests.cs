using AgentHud.Discovery;
using AgentHud.Models;
using AgentHud.Sessions;

namespace AgentHud.Tests;

public sealed class SessionPipelineTests
{
    private static AgentSession Make(string id, AgentType type = AgentType.ClaudeCode, AgentState state = AgentState.Working, bool active = true, bool headless = false, DateTime? at = null)
    {
        var now = at ?? new DateTime(2026, 12, 10, 10, 0, 0, DateTimeKind.Utc);
        return new AgentSession
        {
            Id = id,
            AgentType = type,
            State = state,
            IsActive = active,
            IsHeadless = headless,
            StartedAt = now.AddMinutes(-5),
            LastActivityAt = now
        };
    }

    [Fact]
    public void SessionMergerDeduplicatesPaseoStickyHeadlessAndRemovedGhosts()
    {
        var merger = new SessionMerger();
        var paseo = Make("paseo:a1", AgentType.Codex, AgentState.Working) with { PaseoAgentId = "a1" };
        merger.UpdatePaseo([paseo], new HashSet<string>(StringComparer.OrdinalIgnoreCase) { PaseoMapper.NativeKey(AgentType.Codex, "c-known") });

        var knownLocal = Make("codex:c-known", AgentType.Codex, AgentState.Working);
        var childLocal = Make("codex:c-child", AgentType.Codex, AgentState.Working) with { ParentSessionId = "codex:c-known" };
        var headless = Make("claude:h1", AgentType.ClaudeCode, AgentState.Working, headless: true);
        var fallback = Make("claude:ext1", AgentType.ClaudeCode, AgentState.Working);
        var inactive = Make("claude:old1", AgentType.ClaudeCode, AgentState.Idle, active: false);

        var merged = merger.UpdateLocal([knownLocal, childLocal, headless, fallback, inactive]);
        Assert.Equal(["paseo:a1", "claude:h1", "claude:ext1"], merged.Select(x => x.Id));
        Assert.True(merged.Single(x => x.Id == "claude:h1").IsHeadless);

        // Headless process ends (IsHeadless=false, IsActive=false) -> stays marked headless so completion can be seen
        var mergedAfterExit = merger.UpdateLocal([headless with { State = AgentState.Idle, IsActive = false, IsHeadless = false }]);
        Assert.Contains(mergedAfterExit, x => x.Id == "claude:h1" && x.IsHeadless);

        // Paseo removes a1 -> idle local rollout ghost is suppressed, but active work resurfaces
        merger.UpdatePaseo([], new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        Assert.DoesNotContain(merger.UpdateLocal([knownLocal with { State = AgentState.Idle }]), x => x.Id == "codex:c-known");
        Assert.Contains(merger.UpdateLocal([knownLocal with { State = AgentState.Working }]), x => x.Id == "codex:c-known");
    }

    [Fact]
    public void SessionStoreHandlesDismissHeadlessGroupsNotificationsAndSourceSwitch()
    {
        var clock = new TestTimeProvider { Now = new DateTimeOffset(2026, 12, 10, 10, 0, 0, TimeSpan.Zero) };
        var store = new SessionStore(clock);

        var work = Make("claude:w1", AgentType.ClaudeCode, AgentState.Working, at: clock.Now.UtcDateTime);
        var headless = Make("claude:h1", AgentType.ClaudeCode, AgentState.Working, headless: true, at: clock.Now.UtcDateTime);

        // First scan primes notifications without firing
        var snap1 = store.Replace([work, headless]);
        Assert.Empty(snap1.Transitions);
        Assert.Single(snap1.Visible);
        Assert.Single(snap1.HeadlessGroups);
        Assert.Equal(1, snap1.HeadlessGroups[0].RunningCount);
        Assert.Contains(AgentType.ClaudeCode, snap1.ShownAgents);
        Assert.True(snap1.ShouldInhibitSleep);

        // Transition to completion emits event with turn elapsed, headless does not emit interactive notification
        clock.Now += TimeSpan.FromMinutes(2);
        var snap2 = store.Replace([
            work with { State = AgentState.Idle, LastActivityAt = clock.Now.UtcDateTime },
            headless with { State = AgentState.Idle, IsActive = false, IsHeadless = false, LastActivityAt = clock.Now.UtcDateTime }
        ]);
        Assert.Single(snap2.Transitions);
        Assert.Equal(AgentState.Completed, snap2.Transitions[0].State);
        Assert.Equal("claude:w1", snap2.Transitions[0].Session.Id);
        Assert.Empty(snap2.HeadlessGroups); // no running headless left
        Assert.False(snap2.ShouldInhibitSleep);

        // Dismiss hides session and acknowledges completion; new attention state auto-unhides
        store.Dismiss("claude:w1");
        Assert.Empty(store.Current.Visible);
        Assert.Equal(1, store.Current.HiddenCount);

        clock.Now += TimeSpan.FromSeconds(10);
        var snap3 = store.Replace([work with { State = AgentState.WaitingForInput, LastActivityAt = clock.Now.UtcDateTime }]);
        Assert.Single(snap3.Visible);
        Assert.Equal(0, snap3.HiddenCount);
        Assert.Single(snap3.Transitions);
        Assert.Equal(AgentState.WaitingForInput, snap3.Transitions[0].State);

        // Source switch priming reset suppresses notifications on first batch from new source
        store.ResetNotificationPriming();
        var snap4 = store.Replace([work with { Id = "paseo:p1", State = AgentState.WaitingForApproval, LastActivityAt = clock.Now.UtcDateTime }], retainUnread: false);
        Assert.Empty(snap4.Transitions);
    }
}
