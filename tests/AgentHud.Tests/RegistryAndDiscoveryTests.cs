using AgentHud.Discovery;
using AgentHud.Models;
using AgentHud.Sessions;

namespace AgentHud.Tests;

public sealed class RegistryAndDiscoveryTests
{
    private static AgentSession SampleSession() => new()
    {
        Id = "claude:a",
        AgentType = AgentType.ClaudeCode,
        State = AgentState.Working,
        ProcessId = 42,
        ProjectPath = @"C:\repo",
        StartedAt = DateTime.UtcNow,
        LastActivityAt = DateTime.UtcNow,
        IsActive = true
    };

    [Fact]
    public void RegistryCrudAndSorting()
    {
        var registry = new SessionStore();
        var a = SampleSession();
        registry.Register(a);
        Assert.Single(registry.GetActiveAgents());
        Assert.Equal(a.Id, registry.GetByProcessId(42)?.Id);

        registry.Update(a with { State = AgentState.Stopped, IsActive = false });
        Assert.Empty(registry.GetActiveAgents());
        Assert.True(registry.Remove(a.Id));

        registry.Replace([a with { LastActivityAt = a.LastActivityAt.AddMinutes(-1) }, a]);
        Assert.Single(registry.GetAllAgents());
        Assert.Equal(a, registry.FindSession(a.Id));

        var older = a with { Id = "codex:older", AgentType = AgentType.Codex, LastActivityAt = a.LastActivityAt.AddMinutes(-5) };
        var recentIdle = a with { Id = "claude:recent", IsActive = false, LastActivityAt = a.LastActivityAt.AddMinutes(1) };
        registry.Replace([older, a, recentIdle]);
        Assert.Equal(["claude:recent", a.Id, "codex:older"], registry.GetAllAgents().Select(x => x.Id));

        var monitoringNewer = a with { Id = "claude:mon", State = AgentState.Monitoring, HasBackgroundTasks = true, LastActivityAt = a.LastActivityAt.AddMinutes(5) };
        var backgroundNewer = a with { Id = "paseo:bg", State = AgentState.Working, IsBackground = true, LastActivityAt = a.LastActivityAt.AddMinutes(6) };
        registry.Replace([monitoringNewer, backgroundNewer, older, a, recentIdle]);
        Assert.Equal(["claude:recent", a.Id, "codex:older", "paseo:bg", "claude:mon"], registry.GetAllAgents().Select(x => x.Id));

        registry.Replace([monitoringNewer with { State = AgentState.Working, HasBackgroundTasks = false }, backgroundNewer, older, a, recentIdle]);
        Assert.Equal("claude:mon", registry.GetAllAgents()[0].Id);
        Assert.Equal("paseo:bg", registry.GetAllAgents()[^1].Id);
    }

    [Fact]
    public void CompletionTrackingAndAcknowledgement()
    {
        var a = SampleSession();
        var completionRegistry = new SessionStore();
        completionRegistry.Replace([a with { State = AgentState.Idle }]);
        Assert.False(completionRegistry.FindSession(a.Id)!.HasUnreadCompletion);

        completionRegistry.Replace([a]);
        completionRegistry.Replace([a with { State = AgentState.Idle }]);
        Assert.True(completionRegistry.FindSession(a.Id)!.HasUnreadCompletion);

        completionRegistry.Replace([a with { State = AgentState.Idle, IsActive = false }]);
        Assert.Equal(AgentState.Completed, completionRegistry.FindSession(a.Id)!.DisplayState);

        completionRegistry.Replace([]);
        Assert.True(completionRegistry.FindSession(a.Id)!.HasUnreadCompletion);

        completionRegistry.AcknowledgeCompletion(a.Id);
        completionRegistry.Replace([a with { State = AgentState.Idle }]);
        Assert.False(completionRegistry.FindSession(a.Id)!.HasUnreadCompletion);

        completionRegistry.Replace([a]);
        completionRegistry.Replace([a with { State = AgentState.Idle }]);
        Assert.True(completionRegistry.FindSession(a.Id)!.HasUnreadCompletion);

        foreach (var resumedState in new[] { AgentState.Starting, AgentState.Working, AgentState.Thinking, AgentState.WaitingForInput, AgentState.WaitingForApproval })
        {
            completionRegistry.Replace([a with { State = resumedState }]);
            var resumed = completionRegistry.FindSession(a.Id)!;
            Assert.False(resumed.HasUnreadCompletion);
            Assert.Equal(resumedState, resumed.DisplayState);

            completionRegistry.Update(a);
            completionRegistry.Update(a with { State = AgentState.Idle });
            Assert.True(completionRegistry.FindSession(a.Id)!.HasUnreadCompletion);
        }

        completionRegistry.Update(a);
        Assert.False(completionRegistry.FindSession(a.Id)!.HasUnreadCompletion);
        completionRegistry.Update(a with { State = AgentState.Idle });
        completionRegistry.AcknowledgeCompletion(a.Id);
        completionRegistry.Replace([a with { State = AgentState.Completed }]);
        completionRegistry.AcknowledgeCompletion(a.Id);
        completionRegistry.Replace([a with { State = AgentState.Completed }]);
        Assert.False(completionRegistry.FindSession(a.Id)!.HasUnreadCompletion);
    }

    [Fact]
    public void CompletionExpirationWakeupAndMonitoring()
    {
        var a = SampleSession();
        var clock = new TestTimeProvider();
        var expiring = new SessionStore(clock);
        expiring.Replace([a]);
        expiring.Replace([a with { State = AgentState.Idle }]);

        clock.Now = clock.Now.AddMinutes(4).AddSeconds(59);
        expiring.Replace([a with { State = AgentState.Idle, LastActivityAt = a.LastActivityAt.AddMinutes(4) }]);
        Assert.True(expiring.FindSession(a.Id)!.HasUnreadCompletion);

        clock.Now = clock.Now.AddSeconds(1);
        expiring.Replace([a with { State = AgentState.Idle }]);
        Assert.False(expiring.FindSession(a.Id)!.HasUnreadCompletion);
        Assert.Equal(AgentState.Idle, expiring.FindSession(a.Id)!.DisplayState);

        expiring.Replace([a with { State = AgentState.Idle }]);
        Assert.False(expiring.FindSession(a.Id)!.HasUnreadCompletion);

        expiring.Update(a);
        expiring.Update(a with { State = AgentState.Completed });
        Assert.True(expiring.FindSession(a.Id)!.HasUnreadCompletion);

        clock.Now = clock.Now.AddMinutes(5);
        expiring.Update(a with { State = AgentState.Completed });
        Assert.Equal(AgentState.Idle, expiring.FindSession(a.Id)!.DisplayState);

        expiring.Update(a);
        expiring.Update(a with { State = AgentState.Idle });
        expiring.Replace([]);
        Assert.True(expiring.FindSession(a.Id)!.HasUnreadCompletion);

        clock.Now = clock.Now.AddMinutes(5);
        expiring.Replace([]);
        Assert.Null(expiring.FindSession(a.Id));

        var wakeClock = new TestTimeProvider();
        var wakeRegistry = new SessionStore(wakeClock);
        wakeRegistry.Replace([a]);
        wakeRegistry.Replace([a with { State = AgentState.Idle, WakeupAt = wakeClock.Now.UtcDateTime.AddMinutes(2) }]);
        Assert.False(wakeRegistry.FindSession(a.Id)!.HasUnreadCompletion);

        wakeRegistry.Replace([a]);
        wakeClock.Now = wakeClock.Now.AddMinutes(3);
        wakeRegistry.Replace([a with { State = AgentState.Idle, WakeupAt = wakeClock.Now.UtcDateTime.AddMinutes(-1) }]);
        Assert.True(wakeRegistry.FindSession(a.Id)!.HasUnreadCompletion);

        var bgRegistry = new SessionStore(new TestTimeProvider());
        bgRegistry.Replace([a]);
        bgRegistry.Replace([a with { State = AgentState.Monitoring, HasBackgroundTasks = true }]);
        Assert.False(bgRegistry.FindSession(a.Id)!.HasUnreadCompletion);
        bgRegistry.Replace([a with { State = AgentState.Idle }]);
        Assert.True(bgRegistry.FindSession(a.Id)!.HasUnreadCompletion);

        bgRegistry.Replace([a]);
        bgRegistry.Replace([a with { State = AgentState.Idle, HasBackgroundTasks = true }]);
        Assert.False(bgRegistry.FindSession(a.Id)!.HasUnreadCompletion);
        bgRegistry.Replace([a]);
        bgRegistry.Replace([a with { State = AgentState.Idle }]);
        Assert.True(bgRegistry.FindSession(a.Id)!.HasUnreadCompletion);
    }

    [Fact]
    public async Task DiscoveryServiceIgnoresShmAndCoalescesBurst()
    {
        Assert.True(AgentDiscoveryService.IsIgnoredChange(@"C:\x\conversation_summaries.db-shm"));
        Assert.True(AgentDiscoveryService.IsIgnoredChange(@"C:\x\state.vscdb-SHM"));
        Assert.False(AgentDiscoveryService.IsIgnoredChange(@"C:\x\conversations\a.db-wal"));
        Assert.False(AgentDiscoveryService.IsIgnoredChange(@"C:\x\opencode.db"));
        Assert.False(AgentDiscoveryService.IsIgnoredChange(@"C:\x\s.jsonl"));

        using var burstRoot = new TempDir("burst");
        var counter = new CountingProvider(burstRoot);
        await using var burst = new AgentDiscoveryService([counter], new SessionStore());
        burst.Start();
        await Task.Delay(300);
        var before = counter.Calls;
        for (var i = 0; i < 30; i++) await File.WriteAllTextAsync(Path.Combine(burstRoot, "x.db-shm"), i.ToString());
        await Task.Delay(AgentDiscoveryService.ChangeDelay + TimeSpan.FromMilliseconds(200));
        Assert.Equal(before, counter.Calls);

        for (var i = 0; i < 30; i++) await File.AppendAllTextAsync(Path.Combine(burstRoot, "s.jsonl"), "{}\n");
        await Task.Delay(AgentDiscoveryService.ChangeDelay * 2);
        var scans = counter.Calls - before;
        Assert.InRange(scans, 1, 2);
    }
}
