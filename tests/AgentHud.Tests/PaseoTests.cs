using System.Text.Json;
using AgentHud.Discovery;
using AgentHud.Models;
using AgentHud.Sessions;

namespace AgentHud.Tests;

public sealed class PaseoTests
{
    [Fact]
    public async Task MapperUsageReportAndHomeDiscovery()
    {
        var now = new DateTime(2026, 12, 3, 9, 0, 0, DateTimeKind.Utc);
        JsonElement Agent(object extra)
        {
            var baseFields = new Dictionary<string, object?>
            {
                ["id"] = "a1", ["provider"] = "claude", ["cwd"] = @"Z:\repo\proj", ["title"] = "Fix bug", ["status"] = "idle",
                ["createdAt"] = "2026-12-03T08:00:00.000Z", ["updatedAt"] = "2026-12-03T08:59:00.000Z",
                ["pendingPermissions"] = Array.Empty<object>(), ["requiresAttention"] = false
            };
            foreach (var prop in JsonSerializer.SerializeToElement(extra).EnumerateObject()) baseFields[prop.Name] = prop.Value;
            return JsonSerializer.SerializeToElement(baseFields);
        }

        var running = PaseoMapper.ToSession(Agent(new { status = "running" }), now)!;
        Assert.Equal("paseo:a1", running.Id);
        Assert.Equal("a1", running.PaseoAgentId);
        Assert.Equal(AgentType.ClaudeCode, running.AgentType);
        Assert.Equal(AgentState.Working, running.State);
        Assert.True(running.IsActive);
        Assert.Equal(@"Z:\repo\proj", running.ProjectPath);
        Assert.Equal("Fix bug", running.SessionTitle);
        Assert.Null(running.ConversationUri);
        Assert.Equal(new OpenTarget.PaseoAgent("a1"), running.ResolveOpenTarget());
        Assert.Equal(new DateTime(2026, 12, 3, 8, 59, 0, DateTimeKind.Utc), running.LastActivityAt);

        Assert.Equal(AgentState.WaitingForInput, PaseoMapper.ToSession(Agent(new { status = "running", pendingPermissions = new[] { new { id = "p", provider = "claude", name = "AskUserQuestion", kind = "question" } } }), now)!.State);
        Assert.Equal(AgentState.WaitingForApproval, PaseoMapper.ToSession(Agent(new { status = "running", pendingPermissions = new[] { new { id = "p", provider = "claude", name = "Bash", kind = "tool" } } }), now)!.State);
        Assert.Equal(AgentState.WaitingForInput, PaseoMapper.ToSession(Agent(new { status = "running", pendingPermissions = new[] { new { id = "p", provider = "claude", name = "Bash", kind = "tool" }, new { id = "q", provider = "claude", name = "Ask", kind = "question" } } }), now)!.State);
        Assert.Equal(AgentState.Completed, PaseoMapper.ToSession(Agent(new { requiresAttention = true, attentionReason = "finished", attentionTimestamp = "2026-12-03T08:58:00.000Z" }), now)!.State);
        Assert.Equal(AgentState.Idle, PaseoMapper.ToSession(Agent(new { requiresAttention = true, attentionReason = "finished", attentionTimestamp = "2026-12-03T07:00:00.000Z" }), now)!.State);

        var idle = PaseoMapper.ToSession(Agent(new { }), now)!;
        Assert.Equal(AgentState.Idle, idle.State);
        Assert.False(idle.IsActive);

        var mon = PaseoMapper.ToSession(Agent(new { backgroundWork = new { count = 1, runningCount = 1 } }), now)!;
        Assert.Equal(AgentState.Monitoring, mon.State);
        Assert.True(mon.IsActive);
        Assert.True(mon.HasBackgroundTasks);

        Assert.Equal(AgentState.Error, PaseoMapper.ToSession(Agent(new { status = "error" }), now)!.State);
        Assert.Equal(AgentState.Stopped, PaseoMapper.ToSession(Agent(new { status = "closed" }), now)!.State);
        Assert.Equal(AgentState.RateLimited, PaseoMapper.ToSession(Agent(new { status = "error", lastError = "Claude AI usage limit reached|1796295600" }), now)!.State);
        Assert.Equal(AgentType.Codex, PaseoMapper.ToSession(Agent(new { provider = "codex" }), now)!.AgentType);
        Assert.Equal(AgentType.Antigravity, PaseoMapper.ToSession(Agent(new { provider = "antigravity" }), now)!.AgentType);
        Assert.Null(PaseoMapper.ToSession(Agent(new { provider = "goose" }), now));

        JsonElement Project(string workspaceName) => JsonSerializer.SerializeToElement(new { projectKey = "prj", projectName = "proj", workspaceName, checkout = new { cwd = @"Z:\repo\proj", currentBranch = "main" } });
        Assert.Equal("Design Paseo integration mode", PaseoMapper.ToSession(Agent(new { title = "첫 메시지 그대로" }), now, Project("Design Paseo integration mode"))!.SessionTitle);
        Assert.Equal("첫 메시지 그대로", PaseoMapper.ToSession(Agent(new { title = "첫 메시지 그대로" }), now, Project("main"))!.SessionTitle);
        Assert.Equal("첫 메시지 그대로", PaseoMapper.ToSession(Agent(new { title = "첫 메시지 그대로" }), now, Project("proj"))!.SessionTitle);
        Assert.Null(PaseoMapper.ToSession(Agent(new { @internal = true }), now));
        Assert.Null(PaseoMapper.ToSession(Agent(new { archivedAt = "2026-12-03T08:00:00.000Z" }), now));

        var bg = PaseoMapper.ToSession(Agent(new { status = "running", background = true }), now)!;
        Assert.True(bg.IsBackground);
        Assert.Equal(AgentState.Working, bg.State);
        Assert.True(bg.IsActive);

        Assert.Equal(["s-claude"], PaseoMapper.NativeSessionIds(Agent(new { persistence = new { sessionId = "s-claude", nativeHandle = "s-claude" }, runtimeInfo = new { sessionId = (string?)null } })));
        Assert.Equal(["t-codex"], PaseoMapper.NativeSessionIds(Agent(new { provider = "codex", persistence = new { metadata = new { threadId = "t-codex" } } })));
        Assert.Equal(["ag-1"], PaseoMapper.NativeSessionIds(Agent(new { provider = "antigravity", runtimeInfo = new { sessionId = "plugin:{\"version\":1,\"data\":{\"sessionId\":\"ag-1\"}}" } })));

        JsonElement Report(string source, object windows) => JsonSerializer.SerializeToElement(new { id = source + ":x", sourceId = source, report = new { status = "available", windows } });
        var claudeLimits = PaseoMapper.ParseUsageReport(Report("claude", new object[]
        {
            new { id = "five_hour", label = "Session", shortLabel = "5h", usedPct = 68.0, resetsAt = "2026-12-03T09:50:00.000Z", durationSeconds = 18000 },
            new { id = "weekly", label = "Weekly", shortLabel = "wk", usedPct = 91.0, resetsAt = "2026-12-06T05:00:00.000Z", durationSeconds = 604800 },
            new { id = "weekly_model_fable", label = "Weekly · Fable", shortLabel = "wk Fable", usedPct = 2.0, resetsAt = "2026-12-06T05:00:00.121371+00:00", durationSeconds = 604800 }
        }))!;
        Assert.Equal(["5h", "week", "Fable"], claudeLimits.Select(x => x.Label));
        Assert.All(claudeLimits, x => { Assert.Equal(AgentType.ClaudeCode, x.Agent); Assert.Null(x.Group); });
        Assert.Equal(new LimitWindow(68, new DateTime(2026, 12, 3, 9, 50, 0, DateTimeKind.Utc)), claudeLimits[0].Window);
        Assert.Equal(TimeSpan.FromHours(5), claudeLimits[0].Length);

        var codexLimits = PaseoMapper.ParseUsageReport(Report("codex", new object[] { new { id = "2592000s", label = "30-day", shortLabel = "30d", usedPct = 0.0, resetsAt = "2027-01-02T08:30:19.000Z", durationSeconds = 2592000 } }))!;
        Assert.Single(codexLimits);
        Assert.Equal("month", codexLimits[0].Label);
        Assert.Equal(AgentType.Codex, codexLimits[0].Agent);

        var agyLimits = PaseoMapper.ParseUsageReport(Report("antigravity", new object[]
        {
            new { id = "gemini-5h", label = "Gemini · 5h", shortLabel = "Gemini 5h", usedPct = 27.5, resetsAt = "2026-12-03T08:34:36.000Z" },
            new { id = "gemini-weekly", label = "Gemini · Weekly", shortLabel = "Gemini wk", usedPct = 93.1, resetsAt = "2026-12-08T06:02:24.000Z" },
            new { id = "3p-5h", label = "Claude & GPT · 5h", shortLabel = "3P 5h", usedPct = 0.0, resetsAt = (string?)null }
        }))!;
        Assert.Equal([("5h", "Gemini"), ("week", "Gemini"), ("5h", "Claude & GPT")], agyLimits.Select(x => (x.Label, x.Group)));
        Assert.Equal(DateTime.MaxValue, agyLimits[2].Window.ResetsAt);
        Assert.Equal(0, agyLimits[2].Window.PercentAt(now));
        Assert.Null(PaseoMapper.ParseUsageReport(JsonSerializer.SerializeToElement(new { id = "claude:x", sourceId = "claude", report = new { status = "error" } })));
        Assert.Equal("paseo://h/srv_-GSzuBae3srq/agent/a1", PaseoHome.AgentDeepLink("srv_-GSzuBae3srq", "a1"));

        using var paseoHome = new TempDir("paseo-home");
        Assert.Null(PaseoHome.Discover(paseoHome));
        Directory.CreateDirectory(Path.Combine(paseoHome, ".paseo"));
        await File.WriteAllTextAsync(Path.Combine(paseoHome, ".paseo", "paseo.pid"), "{\"pid\":1,\"listen\":\"127.0.0.1:7777\",\"serverId\":\"srv_a\"}");
        await File.WriteAllTextAsync(Path.Combine(paseoHome, ".paseo", "server-id"), "srv_a\n");
        var discovered = PaseoHome.Discover(paseoHome);
        Assert.NotNull(discovered);
        Assert.Equal("ws://127.0.0.1:7777/ws", discovered.Endpoint.AbsoluteUri);
        Assert.Equal("srv_a", discovered.ServerId);
    }

    [Fact]
    public async Task ClientWebSocketSubscriptionAndLiveUpdates()
    {
        await using var daemon = new FakePaseoDaemon();
        daemon.Agents.Add(new { id = "a1", provider = "claude", cwd = @"Z:\p", title = "t", status = "running", createdAt = "2026-12-03T08:00:00Z", updatedAt = "2026-12-03T08:00:00Z", pendingPermissions = Array.Empty<object>() });
        daemon.Agents.Add(new { id = "g1", provider = "antigravity", cwd = @"Z:\p", title = "t", status = "running", createdAt = "2026-12-03T08:00:00Z", updatedAt = "2026-12-03T08:00:00Z", pendingPermissions = Array.Empty<object>() });
        daemon.Agents.Add(new { id = "bg1", provider = "claude", cwd = @"Z:\p", title = "bg", status = "running", background = true, createdAt = "2026-12-03T08:00:00Z", updatedAt = "2026-12-03T08:00:00Z", pendingPermissions = Array.Empty<object>() });
        daemon.Start();

        var client = new PaseoClient(daemon.Endpoint, usageInterval: TimeSpan.FromMinutes(5), pingInterval: TimeSpan.FromMilliseconds(200), republishInterval: TimeSpan.FromMilliseconds(100));
        var publishes = 0;
        IReadOnlyList<AgentSession> lastSessions = [];
        IReadOnlyList<PaseoLimit> lastLimits = [];
        client.SessionsChanged += s => { Interlocked.Increment(ref publishes); lastSessions = s; };
        client.UsageChanged += l => lastLimits = l;

        using var cts = new CancellationTokenSource();
        var run = client.RunAsync(cts.Token);

        Assert.True(await TestAsync.Eventually(() => lastSessions.Count == 3 && lastSessions.Any(x => x is { Id: "paseo:a1", State: AgentState.Working })));
        Assert.Contains(lastSessions, x => x is { Id: "paseo:g1", AgentType: AgentType.Antigravity });
        Assert.Contains(lastSessions, x => x is { Id: "paseo:bg1", IsBackground: true });
        Assert.Equal("hello", daemon.Received.FirstOrDefault());
        Assert.Contains("fetch_agents_request", daemon.Received);

        var before = Volatile.Read(ref publishes);
        await Task.Delay(600);
        Assert.True(Volatile.Read(ref publishes) - before >= 3);

        await daemon.SendAsync(new { type = "session", message = new { type = "agent_update", payload = new { kind = "upsert", agent = new { id = "a1", provider = "claude", cwd = @"Z:\p", title = "t", status = "running", createdAt = "2026-12-03T08:00:00Z", updatedAt = "2026-12-03T08:01:00Z", pendingPermissions = new[] { new { id = "p", provider = "claude", name = "Ask", kind = "question" } } } } } });
        Assert.True(await TestAsync.Eventually(() => lastSessions.Any(x => x is { Id: "paseo:a1", State: AgentState.WaitingForInput })));
        Assert.Equal("Generated title", lastSessions.First(x => x.Id == "paseo:a1").SessionTitle);
        Assert.True(await TestAsync.Eventually(() => lastLimits.Any(x => x.Agent == AgentType.ClaudeCode && x.Label == "5h")));
        Assert.True(await TestAsync.Eventually(() => daemon.Received.Contains("ping")));

        await daemon.SendAsync(new { type = "session", message = new { type = "agent_update", payload = new { kind = "remove", agentId = "a1" } } });
        Assert.True(await TestAsync.Eventually(() => lastSessions.Count == 2 && lastSessions.All(x => x.Id != "paseo:a1")));

        await daemon.DropAsync();
        Assert.True(await TestAsync.Eventually(() => run.IsCompleted));
        Assert.True(run.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task SourceSwitchingAndSupplementalFallbackDedup()
    {
        using var nativeRoot = new TempDir("native");
        var nativeProvider = new FixedProvider(nativeRoot, new AgentSession { Id = "codex:native", AgentType = AgentType.Codex, State = AgentState.Working, IsActive = true, StartedAt = DateTime.UtcNow, LastActivityAt = DateTime.UtcNow });
        var sourceRegistry = new SessionStore();
        await using var daemon = new FakePaseoDaemon();
        daemon.Agents.Add(new { id = "a1", provider = "codex", cwd = @"Z:\p", title = "t", status = "running", createdAt = "2026-12-03T08:00:00Z", updatedAt = "2026-12-03T08:00:00Z", pendingPermissions = Array.Empty<object>(), persistence = new { sessionId = "codex-paseo" } });
        daemon.Agents.Add(new { id = "c1", provider = "claude", cwd = @"Z:\p", title = "t", status = "running", createdAt = "2026-12-03T08:00:00Z", updatedAt = "2026-12-03T08:00:00Z", pendingPermissions = Array.Empty<object>(), persistence = new { sessionId = "paseo-run" } });
        daemon.Agents.Add(new { id = "g1", provider = "antigravity", cwd = @"Z:\p", title = "t", status = "running", createdAt = "2026-12-03T08:00:00Z", updatedAt = "2026-12-03T08:00:00Z", pendingPermissions = Array.Empty<object>(), runtimeInfo = new { sessionId = "plugin:{\"version\":1,\"data\":{\"sessionId\":\"ag-paseo\"}}" } });

        var options = new SessionSourceCoordinator.Options(TimeSpan.FromMilliseconds(150), TimeSpan.FromMilliseconds(400), TimeSpan.FromMilliseconds(100), PingInterval: TimeSpan.FromMilliseconds(200), SupplementalInterval: TimeSpan.FromMilliseconds(100));
        var claudeSide = new MutableProvider(nativeRoot, AgentType.ClaudeCode);
        var codexSide = new MutableProvider(nativeRoot, AgentType.Codex);
        var antigravitySide = new MutableProvider(nativeRoot, AgentType.Antigravity);
        claudeSide.Sessions =
        [
            new AgentSession { Id = "claude:h", AgentType = AgentType.ClaudeCode, State = AgentState.Working, IsActive = true, IsHeadless = true, StartedAt = DateTime.UtcNow, LastActivityAt = DateTime.UtcNow },
            new AgentSession { Id = "claude:paseo-run", AgentType = AgentType.ClaudeCode, State = AgentState.Working, IsActive = true, StartedAt = DateTime.UtcNow, LastActivityAt = DateTime.UtcNow },
            new AgentSession { Id = "claude:missing", AgentType = AgentType.ClaudeCode, State = AgentState.Working, IsActive = true, StartedAt = DateTime.UtcNow, LastActivityAt = DateTime.UtcNow },
            new AgentSession { Id = "claude:old", AgentType = AgentType.ClaudeCode, State = AgentState.Idle, IsActive = false, StartedAt = DateTime.UtcNow, LastActivityAt = DateTime.UtcNow }
        ];
        codexSide.Sessions =
        [
            new AgentSession { Id = "codex:codex-paseo", AgentType = AgentType.Codex, State = AgentState.Working, IsActive = true, StartedAt = DateTime.UtcNow, LastActivityAt = DateTime.UtcNow },
            new AgentSession { Id = "codex:codex-child", AgentType = AgentType.Codex, ParentSessionId = "codex:codex-paseo", State = AgentState.Working, IsActive = true, StartedAt = DateTime.UtcNow, LastActivityAt = DateTime.UtcNow }
        ];
        antigravitySide.Sessions =
        [
            new AgentSession { Id = "antigravity:ag-paseo", AgentType = AgentType.Antigravity, State = AgentState.Working, IsActive = true, StartedAt = DateTime.UtcNow, LastActivityAt = DateTime.UtcNow },
            new AgentSession { Id = "antigravity:ag-cli", AgentType = AgentType.Antigravity, State = AgentState.Working, IsActive = true, StartedAt = DateTime.UtcNow, LastActivityAt = DateTime.UtcNow }
        ];

        await using var sources = new SessionSourceCoordinator(() => new AgentDiscoveryService([nativeProvider], sourceRegistry), sourceRegistry, () => daemon.Endpoint, PaseoMode.Auto, options, supplementalProviders: [claudeSide, codexSide, antigravitySide]);
        var switches = new List<SessionSource>();
        sources.StateChanged += () => { lock (switches) if (switches.Count == 0 || switches[^1] != sources.Source) switches.Add(sources.Source); };
        sources.Start();

        Assert.True(await TestAsync.Eventually(() => sourceRegistry.FindSession("codex:native") is not null));
        Assert.Equal(SessionSource.Native, sources.Source);

        daemon.Start();
        Assert.True(await TestAsync.Eventually(() => sources.IsPaseoActive && sourceRegistry.FindSession("paseo:a1") is not null));

        var callsAtSwitch = nativeProvider.Calls;
        await Task.Delay(500);
        Assert.Equal(callsAtSwitch, nativeProvider.Calls);
        Assert.Null(sourceRegistry.FindSession("codex:native"));
        Assert.True(await TestAsync.Eventually(() => sourceRegistry.FindSession("claude:h") is { IsHeadless: true }));
        Assert.Null(sourceRegistry.FindSession("claude:paseo-run"));
        Assert.NotNull(sourceRegistry.FindSession("paseo:c1"));
        Assert.Null(sourceRegistry.FindSession("codex:codex-paseo"));
        Assert.Null(sourceRegistry.FindSession("codex:codex-child"));
        Assert.True(sourceRegistry.FindSession("claude:missing") is { IsHeadless: false, State: AgentState.Working });
        Assert.Null(sourceRegistry.FindSession("antigravity:ag-paseo"));
        Assert.NotNull(sourceRegistry.FindSession("paseo:g1"));
        Assert.True(sourceRegistry.FindSession("antigravity:ag-cli") is { IsHeadless: false, State: AgentState.Working });
        Assert.Null(sourceRegistry.FindSession("claude:old"));

        claudeSide.Sessions = [.. claudeSide.Sessions, new AgentSession { Id = "claude:late", AgentType = AgentType.ClaudeCode, State = AgentState.Working, IsActive = true, StartedAt = DateTime.UtcNow, LastActivityAt = DateTime.UtcNow }];
        Assert.True(await TestAsync.Eventually(() => sourceRegistry.FindSession("claude:late") is not null));

        await daemon.SendAsync(new { type = "session", message = new { type = "agent_update", payload = new { kind = "upsert", agent = new { id = "c2", provider = "claude", cwd = @"Z:\p", title = "t", status = "running", createdAt = "2026-12-03T08:00:00Z", updatedAt = "2026-12-03T08:01:00Z", pendingPermissions = Array.Empty<object>(), persistence = new { sessionId = "late" } } } } });
        Assert.True(await TestAsync.Eventually(() => sourceRegistry.FindSession("paseo:c2") is not null && sourceRegistry.FindSession("claude:late") is null));

        codexSide.Sessions = [new AgentSession { Id = "codex:codex-paseo", AgentType = AgentType.Codex, State = AgentState.Idle, IsActive = true, StartedAt = DateTime.UtcNow, LastActivityAt = DateTime.UtcNow }];
        await daemon.SendAsync(new { type = "session", message = new { type = "agent_update", payload = new { kind = "remove", agentId = "a1" } } });
        Assert.True(await TestAsync.Eventually(() => sourceRegistry.FindSession("paseo:a1") is null));
        await Task.Delay(250);
        Assert.Null(sourceRegistry.FindSession("codex:codex-paseo"));

        codexSide.Sessions = [new AgentSession { Id = "codex:codex-paseo", AgentType = AgentType.Codex, State = AgentState.Working, IsActive = true, StartedAt = DateTime.UtcNow, LastActivityAt = DateTime.UtcNow }];
        Assert.True(await TestAsync.Eventually(() => sourceRegistry.FindSession("codex:codex-paseo") is { State: AgentState.Working }));

        claudeSide.Sessions =
        [
            new AgentSession { Id = "claude:h", AgentType = AgentType.ClaudeCode, State = AgentState.Idle, IsActive = false, StartedAt = DateTime.UtcNow, LastActivityAt = DateTime.UtcNow },
            new AgentSession { Id = "claude:missing", AgentType = AgentType.ClaudeCode, State = AgentState.Idle, IsActive = false, StartedAt = DateTime.UtcNow, LastActivityAt = DateTime.UtcNow }
        ];
        Assert.True(await TestAsync.Eventually(() => sourceRegistry.FindSession("claude:h") is { HasUnreadCompletion: true } && sourceRegistry.FindSession("claude:missing") is { HasUnreadCompletion: true }));

        claudeSide.Sessions = [];
        Assert.True(await TestAsync.Eventually(() => sourceRegistry.FindSession("claude:h") is null || sourceRegistry.FindSession("claude:h")!.HasUnreadCompletion));

        await daemon.StopAsync();
        Assert.True(await TestAsync.Eventually(() => sources.Source == SessionSource.Native && sourceRegistry.FindSession("codex:native") is not null, 15000));
        Assert.Null(sourceRegistry.FindSession("paseo:a1"));

        sources.Mode = PaseoMode.Paseo;
        Assert.True(await TestAsync.Eventually(() => sources.Source == SessionSource.None && sourceRegistry.GetAllAgents().Count == 0));
        lock (switches) Assert.Equal([SessionSource.Native, SessionSource.Paseo, SessionSource.Native, SessionSource.None], switches);
    }
}
