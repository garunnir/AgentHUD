using System.Diagnostics;
using System.Text.Json;
using AgentHud.Discovery;
using AgentHud.Models;
using AgentHud.Sessions;

namespace AgentHud.Tests;

public sealed class ClaudeProviderTests
{
    [Fact]
    public async Task MetadataSharedConversationsHeadlessAndTranscriptStates()
    {
        using var testHome = new TempDir("claude");
        var sessionsRoot = Path.Combine(testHome, ".claude", "sessions");
        Directory.CreateDirectory(sessionsRoot);

        var now = DateTimeOffset.UtcNow;
        var metadata = new
        {
            pid = Environment.ProcessId,
            sessionId = "vscode-session",
            cwd = testHome.Path,
            startedAt = now.AddMinutes(-10).ToUnixTimeMilliseconds(),
            updatedAt = now.ToUnixTimeMilliseconds(),
            status = "working"
        };
        var metadataPath = Path.Combine(sessionsRoot, "session.json");
        await File.WriteAllTextAsync(metadataPath, JsonSerializer.Serialize(metadata));

        var provider = new ClaudeCodeProvider(testHome);
        var found = await provider.DiscoverAsync(CancellationToken.None);
        Assert.Single(found);
        Assert.True(found[0].IsActive);
        Assert.Equal(AgentState.Working, found[0].State);
        Assert.Equal(Environment.ProcessId, found[0].ProcessId);
        Assert.Equal("claude:vscode-session", found[0].Id);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(metadata.updatedAt).UtcDateTime, found[0].LastActivityAt);

        await File.WriteAllTextAsync(metadataPath, JsonSerializer.Serialize(new
        {
            pid = Environment.ProcessId,
            sessionId = "iso-session",
            startedAt = now.ToString("O"),
            updatedAt = now.ToString("O"),
            status = "waiting"
        }));
        found = await provider.DiscoverAsync(CancellationToken.None);
        Assert.Equal(AgentState.WaitingForInput, found.Single().State);

        await File.WriteAllTextAsync(metadataPath, JsonSerializer.Serialize(new
        {
            pid = Environment.ProcessId,
            sessionId = "busy-session",
            updatedAt = now.ToUnixTimeMilliseconds(),
            status = "busy"
        }));
        found = await provider.DiscoverAsync(CancellationToken.None);
        Assert.Equal(AgentState.Working, found.Single().State);

        // 같은 대화를 두 프로세스가 열어도 한 줄로 병합
        var sharedId = Guid.NewGuid().ToString();
        var otherPid = Process.GetProcesses().Select(x => x.Id).First(x => x > 0 && x != Environment.ProcessId);
        var sharedPath = Path.Combine(sessionsRoot, "shared.json");
        await File.WriteAllTextAsync(metadataPath, JsonSerializer.Serialize(new
        {
            pid = Environment.ProcessId,
            sessionId = sharedId,
            startedAt = now.AddMinutes(-5).ToUnixTimeMilliseconds(),
            status = "busy"
        }));
        await File.WriteAllTextAsync(sharedPath, JsonSerializer.Serialize(new
        {
            pid = otherPid,
            sessionId = sharedId,
            startedAt = now.ToUnixTimeMilliseconds(),
            status = "busy"
        }));
        var sharedRegistry = new SessionStore();
        sharedRegistry.Replace(await provider.DiscoverAsync(CancellationToken.None));
        var shared = sharedRegistry.GetAllAgents();
        Assert.Single(shared);
        Assert.Equal($"claude:{sharedId}", shared.Single().Id);
        Assert.Equal(sharedId, shared.Single().ConversationId);
        Assert.All(shared, x => Assert.False(x.IsHeadless));

        var headlessProvider = new ClaudeCodeProvider(testHome, (pid, _) =>
            pid == Environment.ProcessId
                ? "\"C:\\npm\\claude.exe\" -p --output-format json -n queue"
                : "claude.exe --resume=x --input-format stream-json");
        var headlessFound = await headlessProvider.DiscoverAsync(CancellationToken.None);
        Assert.Single(headlessFound);
        Assert.True(headlessFound.Single().IsHeadless);

        await File.WriteAllTextAsync(sharedPath, JsonSerializer.Serialize(new
        {
            pid = otherPid,
            sessionId = sharedId,
            startedAt = now.ToUnixTimeMilliseconds(),
            status = "idle"
        }));
        Assert.Equal(AgentState.Working, (await headlessProvider.DiscoverAsync(CancellationToken.None)).Single().State);
        Assert.All(headlessFound, x => Assert.Null(x.ResolveOpenTarget()));
        Assert.All(headlessFound, x => Assert.IsType<OpenTarget.VsCodeConversation>((x with { ProjectPath = testHome }).ResolveOpenTarget()));

        Assert.True(ProcessCommandLine.IsClaudeHeadless("claude --print=text"));
        Assert.False(ProcessCommandLine.IsClaudeHeadless("claude \"fix -p flag\""));
        Assert.False(ProcessCommandLine.IsClaudeHeadless("-p"));

        await File.WriteAllTextAsync(sharedPath, JsonSerializer.Serialize(new { pid = 2147483647, sessionId = sharedId, status = "busy" }));
        Assert.Equal($"claude:{sharedId}", (await provider.DiscoverAsync(CancellationToken.None)).Single().Id);
        File.Delete(sharedPath);

        var titleId = Guid.NewGuid().ToString();
        var emptyVsCodeId = Guid.NewGuid().ToString();
        await File.WriteAllTextAsync(metadataPath, JsonSerializer.Serialize(new
        {
            pid = Environment.ProcessId,
            sessionId = emptyVsCodeId,
            entrypoint = "claude-vscode",
            status = "idle"
        }));
        Assert.Empty(await provider.DiscoverAsync(CancellationToken.None));

        await File.WriteAllTextAsync(metadataPath, JsonSerializer.Serialize(new
        {
            pid = Environment.ProcessId,
            sessionId = emptyVsCodeId,
            entrypoint = "claude-vscode",
            status = "busy"
        }));
        Assert.Equal(AgentState.Working, (await provider.DiscoverAsync(CancellationToken.None)).Single().State);

        var projectLogs = Path.Combine(testHome, ".claude", "projects", "test-project");
        Directory.CreateDirectory(projectLogs);
        var transcript = Path.Combine(projectLogs, titleId + ".jsonl");
        await File.WriteAllTextAsync(metadataPath, JsonSerializer.Serialize(new
        {
            pid = Environment.ProcessId,
            sessionId = titleId,
            name = "derived-88",
            status = "idle",
            entrypoint = "claude-vscode"
        }));
        await File.WriteAllTextAsync(transcript, JsonSerializer.Serialize(new { type = "ai-title", aiTitle = "실제 대화 제목", sessionId = titleId }) + "\n");
        Assert.Equal("실제 대화 제목", (await provider.DiscoverAsync(CancellationToken.None)).Single().SessionTitle);

        await File.AppendAllTextAsync(transcript, JsonSerializer.Serialize(new { type = "ai-title", aiTitle = "변경된 대화 제목", sessionId = titleId }) + "\n");
        Assert.Equal("변경된 대화 제목", (await provider.DiscoverAsync(CancellationToken.None)).Single().SessionTitle);

        await File.WriteAllTextAsync(metadataPath, "{\"pid\":2147483647,\"sessionId\":\"stopped\",\"updatedAt\":9223372036854775807}");
        found = await provider.DiscoverAsync(CancellationToken.None);
        Assert.False(found.Single().IsActive);
        Assert.Equal(AgentState.Stopped, found[0].State);

        async Task AppendClaudeBlock(string type, object block, string? sessionId = null) =>
            await File.AppendAllTextAsync(transcript, JsonSerializer.Serialize(new
            {
                type,
                sessionId = sessionId ?? titleId,
                message = new { content = new[] { block } }
            }) + "\n");

        await File.WriteAllTextAsync(metadataPath, JsonSerializer.Serialize(new { pid = Environment.ProcessId, sessionId = titleId, status = "busy" }));
        await AppendClaudeBlock("assistant", new { type = "tool_use", name = "AskUserQuestion", id = "ask-1" });
        found = await provider.DiscoverAsync(CancellationToken.None);
        Assert.Equal(AgentState.WaitingForInput, found.Single().State);
        Assert.Equal("변경된 대화 제목", found.Single().SessionTitle);
        Assert.Equal(AgentState.WaitingForInput, (await new ClaudeCodeProvider(testHome).DiscoverAsync(CancellationToken.None)).Single().State);

        await AppendClaudeBlock("user", new { type = "tool_result", tool_use_id = "other", content = "done" });
        await AppendClaudeBlock("user", new { type = "tool_result", tool_use_id = "ask-1", content = "answer" }, "other-session");
        Assert.Equal(AgentState.WaitingForInput, (await provider.DiscoverAsync(CancellationToken.None)).Single().State);

        await AppendClaudeBlock("user", new { type = "tool_result", tool_use_id = "ask-1", content = "answer" });
        Assert.Equal(AgentState.Working, (await provider.DiscoverAsync(CancellationToken.None)).Single().State);

        await AppendClaudeBlock("assistant", new { type = "tool_use", name = "AskUserQuestion", id = "ask-2" });
        await AppendClaudeBlock("user", new { type = "tool_result", tool_use_id = "ask-2", is_error = true, content = "cancelled" });
        Assert.Equal(AgentState.Working, (await provider.DiscoverAsync(CancellationToken.None)).Single().State);

        await AppendClaudeBlock("assistant", new { type = "tool_use", name = "AskUserQuestion", id = "ask-3" });
        await File.WriteAllTextAsync(metadataPath, JsonSerializer.Serialize(new { pid = 2147483647, sessionId = titleId, status = "busy" }));
        Assert.Equal(AgentState.Stopped, (await provider.DiscoverAsync(CancellationToken.None)).Single().State);

        // Mid-turn, ScheduleWakeup, Background tasks & Monitor
        var midTurnId = Guid.NewGuid().ToString();
        var midTurnTranscript = Path.Combine(projectLogs, midTurnId + ".jsonl");
        string Line(string type, string stopReason, object block, bool sidechain = false) => JsonSerializer.Serialize(new
        {
            type,
            sessionId = midTurnId,
            isSidechain = sidechain,
            message = new { stop_reason = stopReason, content = new[] { block } }
        }) + "\n";

        await File.WriteAllTextAsync(metadataPath, JsonSerializer.Serialize(new { pid = Environment.ProcessId, sessionId = midTurnId, status = "idle" }));
        await File.WriteAllTextAsync(midTurnTranscript, Line("assistant", "tool_use", new { type = "tool_use", name = "Task", id = "t1" }));
        Assert.Equal(AgentState.Working, (await provider.DiscoverAsync(CancellationToken.None)).Single().State);

        await File.AppendAllTextAsync(midTurnTranscript, Line("user", "", new { type = "tool_result", tool_use_id = "t1", content = "x" }));
        Assert.Equal(AgentState.Working, (await provider.DiscoverAsync(CancellationToken.None)).Single().State);

        await File.AppendAllTextAsync(midTurnTranscript, Line("assistant", "end_turn", new { type = "text", text = "done" }));
        Assert.Equal(AgentState.Idle, (await provider.DiscoverAsync(CancellationToken.None)).Single().State);

        await File.AppendAllTextAsync(midTurnTranscript, Line("assistant", "tool_use", new { type = "tool_use", name = "Read", id = "s1" }, sidechain: true));
        Assert.Equal(AgentState.Idle, (await provider.DiscoverAsync(CancellationToken.None)).Single().State);

        var wakeId = Guid.NewGuid().ToString();
        var wakeTranscript = Path.Combine(projectLogs, wakeId + ".jsonl");
        string Stamped(string type, string stopReason, object block, DateTime at) => JsonSerializer.Serialize(new
        {
            type,
            sessionId = wakeId,
            timestamp = at.ToString("O"),
            message = new { stop_reason = stopReason, content = new[] { block } }
        }) + "\n";

        await File.WriteAllTextAsync(metadataPath, JsonSerializer.Serialize(new { pid = Environment.ProcessId, sessionId = wakeId, status = "idle" }));
        await File.WriteAllTextAsync(wakeTranscript,
            Stamped("assistant", "tool_use", new { type = "tool_use", name = "ScheduleWakeup", id = "w1", input = new { delaySeconds = 120 } }, DateTime.UtcNow)
            + Stamped("assistant", "end_turn", new { type = "text", text = "waiting" }, DateTime.UtcNow));
        var wakeFound = (await provider.DiscoverAsync(CancellationToken.None)).Single();
        Assert.True(wakeFound.WakeupAt > DateTime.UtcNow.AddMinutes(1));
        Assert.Equal(AgentState.Monitoring, wakeFound.State);

        await File.AppendAllTextAsync(wakeTranscript, JsonSerializer.Serialize(new { type = "user", sessionId = wakeId, message = new { content = "wake up" } }) + "\n");
        Assert.Null((await provider.DiscoverAsync(CancellationToken.None)).Single().WakeupAt);

        var bgId = Guid.NewGuid().ToString();
        var bgTranscript = Path.Combine(projectLogs, bgId + ".jsonl");
        string BgLine(string type, object content, bool sidechain = false, string? stopReason = null) => JsonSerializer.Serialize(new
        {
            type,
            sessionId = bgId,
            isSidechain = sidechain,
            timestamp = DateTime.UtcNow.ToString("O"),
            message = new { stop_reason = stopReason, content }
        }) + "\n";

        await File.WriteAllTextAsync(metadataPath, JsonSerializer.Serialize(new { pid = Environment.ProcessId, sessionId = bgId, status = "idle" }));
        await File.WriteAllTextAsync(bgTranscript,
            BgLine("user", new[] { new { type = "tool_result", tool_use_id = "plain", content = "Command running in background with ID: quoted1 (just quoted text)" } })
            + BgLine("assistant", new object[]
            {
                new { type = "tool_use", id = "b1", name = "Bash", input = new { command = "sleep 75", run_in_background = true } },
                new { type = "tool_use", id = "b2", name = "Agent", input = new { prompt = "x" } }
            })
            + BgLine("user", new[] { new { type = "tool_result", tool_use_id = "b1", content = "Command running in background with ID: bash1. Output is being written to: x" } })
            + BgLine("user", new[] { new { type = "tool_result", tool_use_id = "b2", content = new[] { new { type = "text", text = "Async agent launched successfully.\nagentId: agent1 (internal)" } } } }));
        var bgFound = (await provider.DiscoverAsync(CancellationToken.None)).Single();
        Assert.True(bgFound.HasBackgroundTasks);
        Assert.Equal(AgentState.Working, bgFound.State);

        await File.AppendAllTextAsync(bgTranscript, BgLine("assistant", new[] { new { type = "text", text = "Waiting for background tasks." } }, stopReason: "end_turn"));
        bgFound = (await provider.DiscoverAsync(CancellationToken.None)).Single();
        Assert.True(bgFound.HasBackgroundTasks);
        Assert.Equal(AgentState.Monitoring, bgFound.State);

        await File.AppendAllTextAsync(bgTranscript, BgLine("user", "<task-notification>\n<task-id>bash1</task-id>\n<status>completed</status>\n</task-notification>"));
        Assert.True((await provider.DiscoverAsync(CancellationToken.None)).Single().HasBackgroundTasks);

        await File.AppendAllTextAsync(bgTranscript, BgLine("user", "<task-notification>\n<task-id>agent1</task-id>\n<status>completed</status>\n</task-notification>"));
        Assert.False((await provider.DiscoverAsync(CancellationToken.None)).Single().HasBackgroundTasks);

        await File.AppendAllTextAsync(bgTranscript, BgLine("user", new[] { new { type = "tool_result", tool_use_id = "b3", content = "Command running in background with ID: bash2" } }, sidechain: true));
        Assert.False((await provider.DiscoverAsync(CancellationToken.None)).Single().HasBackgroundTasks);

        const string queuedNotice = "<task-notification>\n<task-id>bash3</task-id>\n<status>completed</status>\n</task-notification>";
        string BgStart(string callId, string taskId) =>
            BgLine("assistant", new object[] { new { type = "tool_use", id = callId, name = "Bash", input = new { command = "sleep 75", run_in_background = true } } })
            + BgLine("user", new[] { new { type = "tool_result", tool_use_id = callId, content = $"Command running in background with ID: {taskId}. Output is being written to: x" } });

        await File.AppendAllTextAsync(bgTranscript, BgStart("b4", "bash3"));
        Assert.True((await provider.DiscoverAsync(CancellationToken.None)).Single().HasBackgroundTasks);
        await File.AppendAllTextAsync(bgTranscript, JsonSerializer.Serialize(new { type = "queue-operation", operation = "enqueue", sessionId = bgId, content = queuedNotice }) + "\n");
        Assert.False((await provider.DiscoverAsync(CancellationToken.None)).Single().HasBackgroundTasks);

        await File.AppendAllTextAsync(bgTranscript, BgStart("b5", "bash4") + JsonSerializer.Serialize(new
        {
            type = "attachment",
            sessionId = bgId,
            isSidechain = false,
            attachment = new { type = "queued_command", prompt = queuedNotice.Replace("bash3", "bash4") }
        }) + "\n");
        Assert.False((await provider.DiscoverAsync(CancellationToken.None)).Single().HasBackgroundTasks);

        await File.AppendAllTextAsync(bgTranscript,
            BgLine("assistant", new[] { new { type = "tool_use", id = "m1", name = "Monitor", input = new { command = "watch", description = "delegated work" } } })
            + BgLine("user", new[] { new { type = "tool_result", tool_use_id = "m1", content = "Monitor started (task monitor1, expires in 5m unless the source ends first)." } })
            + BgLine("assistant", new[] { new { type = "text", text = "Waiting for the delegated task." } }, stopReason: "end_turn"));
        var monitorWaiting = (await provider.DiscoverAsync(CancellationToken.None)).Single();
        Assert.True(monitorWaiting.HasBackgroundTasks);
        Assert.Equal(AgentState.Monitoring, monitorWaiting.State);

        await File.AppendAllTextAsync(bgTranscript, BgLine("user", "<task-notification>\n<task-id>monitor1</task-id>\n<status>completed</status>\n</task-notification>"));
        Assert.False((await provider.DiscoverAsync(CancellationToken.None)).Single().HasBackgroundTasks);
    }

    [Fact]
    public async Task ClaudeRateLimitDetection()
    {
        using var limitHome = new TempDir("claude-limit");
        var claudeSessions = Path.Combine(limitHome, ".claude", "sessions");
        var claudeProject = Path.Combine(limitHome, ".claude", "projects", "p");
        Directory.CreateDirectory(claudeSessions);
        Directory.CreateDirectory(claudeProject);

        var claudeId = Guid.NewGuid().ToString();
        await File.WriteAllTextAsync(Path.Combine(claudeSessions, "s.json"), JsonSerializer.Serialize(new
        {
            pid = Environment.ProcessId,
            sessionId = claudeId,
            cwd = limitHome.Path,
            status = "idle"
        }));
        var claudeLog = Path.Combine(claudeProject, claudeId + ".jsonl");
        string ClaudeLine(string type, string text, bool apiError = false, string? error = null) => JsonSerializer.Serialize(new
        {
            type,
            sessionId = claudeId,
            timestamp = DateTime.UtcNow.ToString("O"),
            isApiErrorMessage = apiError,
            error,
            message = new { content = new[] { new { type = "text", text } } }
        }) + "\n";

        var resetLocal = DateTime.Now.AddHours(1);
        await File.WriteAllTextAsync(claudeLog, ClaudeLine("user", "작업해줘")
            + ClaudeLine("assistant", $"You've hit your limit · resets {resetLocal.ToString("h:mmtt", System.Globalization.CultureInfo.InvariantCulture)}", true, "rate_limit"));
        var claude = (await new ClaudeCodeProvider(limitHome).DiscoverAsync(CancellationToken.None)).Single();
        Assert.Equal(AgentState.RateLimited, claude.State);
        Assert.NotNull(claude.RateLimitResetAt);
        Assert.True(Math.Abs((claude.RateLimitResetAt!.Value - resetLocal.ToUniversalTime()).TotalMinutes) < 1);

        await File.AppendAllTextAsync(claudeLog, JsonSerializer.Serialize(new
        {
            type = "assistant",
            sessionId = claudeId,
            message = new { content = new[] { new { type = "tool_use", name = "AskUserQuestion", id = "limited-question" } } }
        }) + "\n" + ClaudeLine("assistant", "try again in 1 hours", true, "rate_limit"));
        claude = (await new ClaudeCodeProvider(limitHome).DiscoverAsync(CancellationToken.None)).Single();
        Assert.Equal(AgentState.WaitingForInput, claude.State);
        Assert.True(claude.RateLimitResetAt > DateTime.UtcNow);

        await File.AppendAllTextAsync(claudeLog, JsonSerializer.Serialize(new
        {
            type = "user",
            sessionId = claudeId,
            message = new { content = new[] { new { type = "tool_result", tool_use_id = "limited-question", content = "answer" } } }
        }) + "\n" + ClaudeLine("assistant", "try again in 1 hours", true, "rate_limit"));
        Assert.Equal(AgentState.RateLimited, (await new ClaudeCodeProvider(limitHome).DiscoverAsync(CancellationToken.None)).Single().State);

        await File.AppendAllTextAsync(claudeLog, ClaudeLine("user", "계속"));
        claude = (await new ClaudeCodeProvider(limitHome).DiscoverAsync(CancellationToken.None)).Single();
        Assert.Null(claude.RateLimitResetAt);
        Assert.Equal(AgentState.Idle, claude.State);

        await File.AppendAllTextAsync(claudeLog, ClaudeLine("assistant", "Credit balance is too low", true, "billing_error"));
        Assert.Null((await new ClaudeCodeProvider(limitHome).DiscoverAsync(CancellationToken.None)).Single().RateLimitResetAt);
    }

    [Fact]
    public void ClaudeLimitParsingAndPolicy()
    {
        var now = new DateTime(2026, 10, 18, 12, 0, 0, DateTimeKind.Utc);
        string StatusJson(double five, DateTime fiveReset, double seven, DateTime sevenReset) =>
            $"{{\"rate_limits\":{{\"five_hour\":{{\"used_percentage\":{five},\"resets_at\":{new DateTimeOffset(fiveReset).ToUnixTimeSeconds()}}}," +
            $"\"seven_day\":{{\"used_percentage\":{seven},\"resets_at\":{new DateTimeOffset(sevenReset).ToUnixTimeSeconds()}}}}}}}";
        ClaudeLimitSnapshot StatusLineAt(DateTime age, double five = 40, double seven = 20, DateTime? fiveReset = null, DateTime? sevenReset = null) =>
            ClaudeLimitSnapshot.ParseStatusLine(StatusJson(five, fiveReset ?? now.AddHours(2), seven, sevenReset ?? now.AddDays(3)), age);
        ClaudeLimitSnapshot ApiAt(DateTime age, double five = 40, double seven = 20) =>
            new(ClaudeLimitSource.UsageApi, new LimitWindow(five, now.AddHours(2)), new LimitWindow(seven, now.AddDays(3)), age);

        var parsed = ClaudeLimitSnapshot.ParseStatusLine(StatusJson(40, now.AddHours(2), 20, now.AddDays(3)), now);
        Assert.Equal(40, parsed.FiveHour?.UsedPercent);
        Assert.Equal(now.AddHours(2).ToUniversalTime(), parsed.FiveHour?.ResetsAt);
        Assert.Equal(20, parsed.SevenDay?.UsedPercent);

        Assert.Equal(ClaudeLimitSnapshot.None, ClaudeLimitSnapshot.ParseStatusLine("{broken", now));
        Assert.Equal(ClaudeLimitSnapshot.None, ClaudeLimitSnapshot.ParseStatusLine("{}", now));
        var missingReset = ClaudeLimitSnapshot.ParseStatusLine("{\"rate_limits\":{\"five_hour\":{\"used_percentage\":40},\"seven_day\":{\"used_percentage\":20,\"resets_at\":" + new DateTimeOffset(now.AddDays(3)).ToUnixTimeSeconds() + "}}}", now);
        Assert.Null(missingReset.FiveHour);
        Assert.NotNull(missingReset.SevenDay);

        var fresh = ClaudeLimitPolicy.Pick(StatusLineAt(now), ClaudeLimitSnapshot.None, now, null);
        Assert.Equal(ClaudeLimitSource.StatusLine, fresh.Source);
        Assert.False(fresh.FiveHourStale);
        Assert.False(fresh.SevenDayStale);

        Assert.Equal(ClaudeLimitSource.UsageApi, ClaudeLimitPolicy.Pick(StatusLineAt(now.AddHours(-3)), ApiAt(now.AddMinutes(-10)), now, null).Source);
        Assert.Equal(ClaudeLimitSource.StatusLine, ClaudeLimitPolicy.Pick(StatusLineAt(now.AddMinutes(-10)), ApiAt(now.AddHours(-3)), now, null).Source);
        Assert.Equal(ClaudeLimitSource.StatusLine, ClaudeLimitPolicy.Pick(StatusLineAt(now), ApiAt(now), now, null).Source);

        var apiEmpty = ClaudeLimitPolicy.Pick(StatusLineAt(now), ClaudeLimitSnapshot.None, now, null);
        Assert.Equal(ClaudeLimitSource.StatusLine, apiEmpty.Source);
        Assert.NotNull(apiEmpty.FiveHour);
        Assert.NotNull(apiEmpty.SevenDay);

        var oldNoActivity = ClaudeLimitPolicy.Pick(StatusLineAt(now.AddHours(-13)), ClaudeLimitSnapshot.None, now, null);
        Assert.True(oldNoActivity.FiveHourStale);
        Assert.True(oldNoActivity.SevenDayStale);
        Assert.NotNull(oldNoActivity.FiveHour);

        Assert.True(ClaudeLimitPolicy.Pick(StatusLineAt(now.AddDays(-2)), ClaudeLimitSnapshot.None, now, now.AddMinutes(-1)).FiveHourStale);
        Assert.False(ClaudeLimitPolicy.Pick(StatusLineAt(now.AddMinutes(-5)), ClaudeLimitSnapshot.None, now, now.AddMinutes(-3)).FiveHourStale);

        var perWindow = ClaudeLimitPolicy.Pick(StatusLineAt(now, fiveReset: now.AddMinutes(-1), sevenReset: now.AddDays(4)), ClaudeLimitSnapshot.None, now, null);
        Assert.True(perWindow.FiveHourStale);
        Assert.False(perWindow.SevenDayStale);

        Assert.True(ClaudeLimitPolicy.Pick(ClaudeLimitSnapshot.None, ApiAt(now.AddMinutes(-45)), now, now.AddMinutes(-1)).FiveHourStale);
        Assert.False(ClaudeLimitPolicy.Pick(ClaudeLimitSnapshot.None, ApiAt(now.AddMinutes(-5)), now, now.AddSeconds(-1)).FiveHourStale);

        var apiJson = "{\"five_hour\":{\"utilization\":12,\"resets_at\":\"2026-10-18T14:00:00+00:00\"},\"seven_day\":{\"utilization\":30,\"resets_at\":\"2026-10-21T12:00:00+00:00\"}," +
            "\"seven_day_opus\":null,\"seven_day_fable\":{\"utilization\":55,\"resets_at\":\"2026-10-21T12:00:00+00:00\"}}";
        var apiParsed = ClaudeLimitSnapshot.ParseUsageApi(apiJson, now);
        Assert.Equal(ClaudeLimitSource.UsageApi, apiParsed.Source);
        Assert.Equal(12, apiParsed.FiveHour?.UsedPercent);
        Assert.Equal(30, apiParsed.SevenDay?.UsedPercent);
        Assert.Equal(55, apiParsed.Fable?.UsedPercent);
        Assert.Equal(new DateTime(2026, 10, 21, 12, 0, 0, DateTimeKind.Utc), apiParsed.Fable?.ResetsAt);

        var apiNoFable = ClaudeLimitSnapshot.ParseUsageApi("{\"five_hour\":{\"utilization\":12,\"resets_at\":null},\"seven_day\":null,\"seven_day_fable\":null}", now);
        Assert.Equal(DateTime.MaxValue, apiNoFable.FiveHour?.ResetsAt);
        Assert.Null(apiNoFable.Fable);

        var includedFable = ClaudeLimitSnapshot.ParseUsageApi(apiJson.Replace("seven_day_fable", "seven_day_overage_included"), now);
        Assert.Equal(55, includedFable.Fable?.UsedPercent);
        Assert.Equal(apiParsed.Fable!.ResetsAt, includedFable.Fable!.ResetsAt);

        var versionedFable = ClaudeLimitSnapshot.ParseUsageApi(apiJson.Replace("\"seven_day_fable\":", "\"seven_day_fable\":null,\"seven_day_fable_5\":"), now);
        Assert.Equal(55, versionedFable.Fable?.UsedPercent);

        var scopedFable = ClaudeLimitSnapshot.ParseUsageApi("""
            {"five_hour":{"utilization":12},"seven_day_fable":null,"limits":[
              null,{"kind":1},{"kind":"weekly_scoped","percent":99,"scope":{"model":{"display_name":"Opus"}}},
              {"kind":"weekly_scoped","percent":65,"resets_at":"2026-10-21T12:00:00Z","scope":{"model":{"display_name":"Fable 5"}}}]}
            """, now);
        Assert.Equal(65, scopedFable.Fable?.UsedPercent);
        Assert.Equal(apiParsed.Fable!.ResetsAt, scopedFable.Fable!.ResetsAt);

        Assert.Equal(7, ClaudeLimitSnapshot.ParseUsageApi("{\"seven_day_fable_5\":{\"utilization\":7,\"resets_at\":null},\"seven_day\":{\"utilization\":1,\"resets_at\":null}}", now).Fable?.UsedPercent);
        Assert.Equal(ClaudeLimitSnapshot.None, ClaudeLimitSnapshot.ParseUsageApi("{\"seven_day_fable\":{\"utilization\":7}}", now));

        var fableFromApi = ClaudeLimitPolicy.Pick(StatusLineAt(now), apiParsed with { UpdatedAt = now.AddMinutes(-5) }, now, null);
        Assert.Equal(ClaudeLimitSource.StatusLine, fableFromApi.Source);
        Assert.Equal(55, fableFromApi.Fable?.UsedPercent);
        Assert.False(fableFromApi.FableStale);

        Assert.Null(ClaudeLimitPolicy.Pick(StatusLineAt(now), apiParsed with { UpdatedAt = now.AddHours(-1) }, now, null).Fable);
        Assert.Null(ClaudeLimitPolicy.Pick(StatusLineAt(now), ClaudeLimitSnapshot.None, now, null).Fable);

        var neither = ClaudeLimitPolicy.Pick(ClaudeLimitSnapshot.None, ClaudeLimitSnapshot.None, now, null);
        Assert.Equal(ClaudeLimitSource.None, neither.Source);
        Assert.Null(neither.FiveHour);
        Assert.Null(neither.SevenDay);
    }

    [Fact]
    public async Task MultiAccountConfigRootsAndStatusLineLinks()
    {
        using var accountHome = new TempDir("account");
        var orgA = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa";
        var orgB = "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb";

        await File.WriteAllTextAsync(Path.Combine(accountHome, ".claude.json"),
            $"{{\"oauthAccount\":{{\"organizationUuid\":\"{orgA}\",\"emailAddress\":\"a@example.com\",\"displayName\":\"Alice\"}}}}");
        var identity = ClaudeAccountIdentity.Read(Path.Combine(accountHome, ".claude.json"));
        Assert.Equal(orgA, identity.OrganizationUuid);
        Assert.Equal("a@example.com", identity.Email);
        Assert.Equal("a@example.com", identity.Label);
        Assert.True(identity.HasOrg);
        Assert.Equal(ClaudeAccountIdentity.None, ClaudeAccountIdentity.Read(Path.Combine(accountHome, "missing.json")));

        var work = Path.Combine(accountHome, ".claude-work");
        Directory.CreateDirectory(Path.Combine(work, "sessions"));
        await File.WriteAllTextAsync(Path.Combine(work, ".claude.json"),
            $"{{\"oauthAccount\":{{\"organizationUuid\":\"{orgB}\",\"emailAddress\":\"b@example.com\"}}}}");
        var roots = ClaudeConfigRoot.Discover(accountHome);
        Assert.Contains(roots, x => x.IsDefault);
        Assert.Contains(roots, x => !x.IsDefault && x.ConfigDir.Equals(Path.GetFullPath(work), StringComparison.OrdinalIgnoreCase));
        Assert.Equal(orgB, roots.Single(x => !x.IsDefault).Identity.OrganizationUuid);

        Directory.CreateDirectory(Path.Combine(accountHome, ".claude", "sessions"));
        var sessionId = Guid.NewGuid().ToString();
        await File.WriteAllTextAsync(Path.Combine(accountHome, ".claude", "sessions", "a.json"),
            JsonSerializer.Serialize(new { pid = Environment.ProcessId, sessionId, status = "busy" }));
        var workSession = Guid.NewGuid().ToString();
        await File.WriteAllTextAsync(Path.Combine(work, "sessions", "b.json"),
            JsonSerializer.Serialize(new { pid = Environment.ProcessId, sessionId = workSession, status = "busy" }));

        var found = await new ClaudeCodeProvider(accountHome).DiscoverAsync(CancellationToken.None);
        Assert.Equal(2, found.Count);
        Assert.Equal(orgA, found.Single(x => x.Id == "claude:" + sessionId).Claude?.AccountOrgId);
        Assert.Equal(orgB, found.Single(x => x.Id == "claude:" + workSession).Claude?.AccountOrgId);
        Assert.True(found.Single(x => x.Id == "claude:" + workSession).Claude?.ConfigDir?.Equals(Path.GetFullPath(work), StringComparison.OrdinalIgnoreCase));

        var appData = Path.Combine(accountHome, "appdata");
        await File.WriteAllTextAsync(Path.Combine(work, "settings.json"), "{\"statusLine\":{\"type\":\"command\",\"command\":\"echo work\"}}");
        var links = new ClaudeLimitLinks(accountHome, appData);
        links.Link();
        Assert.True(links.IsLinked);
        Assert.Equal(2, links.Links.Count);
        Assert.All(links.Links, x => Assert.True(x.IsLinked));

        var workDir = ClaudeLimitLink.DataDirectoryFor(roots.Single(x => !x.IsDefault), appData);
        Assert.NotEqual(appData, workDir);
        Assert.Equal("echo work", File.ReadAllText(Path.Combine(workDir, "claude-statusline-inner.txt")));

        var reset = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds();
        await File.WriteAllTextAsync(Path.Combine(workDir, "claude-limits.json"), $"{{\"rate_limits\":{{\"five_hour\":{{\"used_percentage\":42,\"resets_at\":{reset}}}}}}}");
        Assert.Equal(42, links.ReadSnapshot(work).FiveHour?.UsedPercent);
        Assert.False(links.ReadSnapshot(null).HasData);
        Assert.False(links.ReadSnapshot(Path.Combine(accountHome, ".claude-unknown")).HasData);

        links.Unlink();
        Assert.DoesNotContain(links.Links, x => x.IsLinked);
        Assert.Contains("echo work", File.ReadAllText(Path.Combine(work, "settings.json")));

        var linkTime = new TestTimeProvider();
        var lazy = new ClaudeLimitLinks(accountHome, appData, linkTime);
        lazy.Link();
        var late = Path.Combine(accountHome, ".claude-late");
        Directory.CreateDirectory(Path.Combine(late, "sessions"));
        lazy.Sync(true);
        Assert.Equal(2, lazy.Links.Count);
        linkTime.Now += TimeSpan.FromMinutes(2);
        lazy.Sync(true);
        Assert.Equal(3, lazy.Links.Count);
        Assert.All(lazy.Links, x => Assert.True(x.IsLinked));
        lazy.Unlink();
    }
}
