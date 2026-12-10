using System.Text.Json;
using AgentHud.Discovery;
using AgentHud.Models;
using AgentHud.Sessions;

namespace AgentHud.Tests;

public sealed class CodexProviderTests
{
    [Fact]
    public async Task DiscoveryQuestionsApprovalsAndPolicies()
    {
        using var testHome = new TempDir("codex");
        var claudeSessions = Path.Combine(testHome, ".claude", "sessions");
        Directory.CreateDirectory(claudeSessions);
        await File.WriteAllTextAsync(Path.Combine(claudeSessions, "s.json"),
            JsonSerializer.Serialize(new { pid = Environment.ProcessId, sessionId = Guid.NewGuid().ToString(), status = "idle" }));

        var codexRoot = Path.Combine(testHome, ".codex", "sessions");
        Directory.CreateDirectory(codexRoot);
        await File.WriteAllTextAsync(Path.Combine(codexRoot, "guardian.jsonl"),
            JsonSerializer.Serialize(new
            {
                type = "session_meta",
                payload = new { id = "guardian", session_id = "parent", parent_thread_id = "parent", source = new { subagent = new { other = "guardian" } } }
            }) + "\n");
        await File.WriteAllTextAsync(Path.Combine(codexRoot, "parent.jsonl"),
            "{\"type\":\"session_meta\",\"payload\":{\"session_id\":\"parent\",\"id\":\"parent\"}}\n");
        await File.WriteAllTextAsync(Path.Combine(codexRoot, "child.jsonl"),
            "{\"type\":\"session_meta\",\"payload\":{\"session_id\":\"parent\",\"id\":\"child\",\"parent_thread_id\":\"parent\"}}\n");
        await File.WriteAllTextAsync(Path.Combine(codexRoot, "legacy.jsonl"),
            "{\"type\":\"session_meta\",\"payload\":{\"session_id\":\"legacy\"}}\n");

        var combined = new SessionStore();
        var notifications = 0;
        combined.Updated += _ => notifications++;
        await using var discovery = new AgentDiscoveryService([new ClaudeCodeProvider(testHome), new CodexProvider(testHome)], combined);
        await discovery.RefreshAsync(CancellationToken.None);
        Assert.Equal(4, combined.GetAllAgents().Count);
        Assert.Equal("codex:parent", combined.FindSession("codex:child")?.ParentSessionId);
        Assert.Null(combined.FindSession("codex:guardian"));
        await discovery.RefreshAsync(CancellationToken.None);
        Assert.Equal(2, notifications);

        var livePath = Path.Combine(codexRoot, "live.jsonl");
        var old = DateTime.UtcNow.AddHours(-1);
        await File.WriteAllTextAsync(livePath, "{\"type\":\"session_meta\",\"payload\":{\"id\":\"live\"}}\n");

        async Task AppendEvent(string eventType)
        {
            await File.AppendAllTextAsync(livePath, JsonSerializer.Serialize(new
            {
                timestamp = DateTime.UtcNow.ToString("O"),
                type = "event_msg",
                payload = new { type = eventType }
            }) + "\n");
            File.SetLastWriteTimeUtc(livePath, old);
        }

        async Task AppendResponse(object payload) =>
            await File.AppendAllTextAsync(livePath, JsonSerializer.Serialize(new
            {
                timestamp = DateTime.UtcNow.ToString("O"),
                type = "response_item",
                payload
            }) + "\n");

        async Task AppendRaw(string type, object payload) =>
            await File.AppendAllTextAsync(livePath, JsonSerializer.Serialize(new
            {
                timestamp = DateTime.UtcNow.ToString("O"),
                type,
                payload
            }) + "\n");

        var codex = new CodexProvider(testHome);
        await AppendEvent("task_started");
        var live = (await codex.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == "codex:live");
        Assert.True(live.IsActive);
        Assert.Equal(AgentState.Working, live.State);

        await AppendEvent("task_complete");
        live = (await codex.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == "codex:live");
        Assert.True(live.IsActive);
        Assert.Equal(AgentState.Idle, live.State);

        await AppendEvent("task_started");
        Assert.Equal(AgentState.Working, (await codex.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == "codex:live").State);

        foreach (var name in new[] { "request_user_input", "functions.request_user_input" })
        {
            await AppendResponse(new { type = "function_call", name, call_id = "question" });
            Assert.Equal(AgentState.WaitingForInput, (await codex.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == "codex:live").State);
            Assert.Equal(AgentState.WaitingForInput, (await new CodexProvider(testHome).DiscoverAsync(CancellationToken.None)).Single(x => x.Id == "codex:live").State);

            await AppendResponse(new { type = "function_call_output", call_id = "unrelated", output = "done" });
            Assert.Equal(AgentState.WaitingForInput, (await codex.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == "codex:live").State);

            await AppendResponse(new { type = "function_call_output", call_id = "question", output = "answer" });
            Assert.Equal(AgentState.Working, (await codex.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == "codex:live").State);
        }

        await AppendResponse(new { type = "function_call", name = "request_user_input_async", call_id = "async-question" });
        Assert.Equal(AgentState.WaitingForInput, (await codex.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == "codex:live").State);
        await AppendResponse(new { type = "function_call_output", call_id = "async-question", output = "{\"accepted\":true}" });
        await AppendResponse(new { type = "reasoning" });
        await AppendEvent("task_complete");
        Assert.Equal(AgentState.WaitingForInput, (await codex.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == "codex:live").State);
        Assert.Equal(AgentState.WaitingForInput, (await new CodexProvider(testHome).DiscoverAsync(CancellationToken.None)).Single(x => x.Id == "codex:live").State);
        await AppendEvent("user_message");
        Assert.Equal(AgentState.Working, (await codex.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == "codex:live").State);

        foreach (var approval in new object[]
        {
            new { type = "function_call", name = "exec_command", call_id = "approval", arguments = "{\"sandbox_permissions\":\"require_escalated\"}" },
            new { type = "custom_tool_call", name = "exec", call_id = "approval", input = "text(await tools.exec_command({cmd:\"Get-Location\",sandbox_permissions:\"require_escalated\"}));" },
            new { type = "custom_tool_call", name = "functions.exec", call_id = "approval", input = "await tools.exec_command({sandbox_permissions: \"require_escalated\"});" }
        })
        {
            await AppendResponse(approval);
            Assert.Equal(AgentState.WaitingForApproval, (await codex.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == "codex:live").State);
            await AppendResponse(new { type = "reasoning" });
            Assert.Equal(AgentState.WaitingForApproval, (await new CodexProvider(testHome).DiscoverAsync(CancellationToken.None)).Single(x => x.Id == "codex:live").State);
            await AppendResponse(new { type = "function_call_output", call_id = "unrelated", output = "done" });
            Assert.Equal(AgentState.WaitingForApproval, (await codex.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == "codex:live").State);
            await AppendResponse(new { type = "function_call_output", call_id = "approval", output = "rejected by user" });
            Assert.Equal(AgentState.Working, (await codex.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == "codex:live").State);
        }

        // Yielded code-mode exec approval
        await AppendResponse(new { type = "custom_tool_call", name = "exec", call_id = "yielded-approval", input = "await tools.exec_command({sandbox_permissions: 'require_escalated'});" });
        await AppendResponse(new { type = "custom_tool_call_output", call_id = "yielded-approval", output = new[] { new { type = "input_text", text = "Script running with cell ID 42\nWall time 30 seconds" } } });
        Assert.Equal(AgentState.WaitingForApproval, (await codex.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == "codex:live").State);
        codex = new CodexProvider(testHome);
        Assert.Equal(AgentState.WaitingForApproval, (await codex.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == "codex:live").State);

        await AppendResponse(new { type = "function_call", name = "wait", call_id = "other-wait", arguments = "{\"cell_id\":\"99\"}" });
        await AppendResponse(new { type = "function_call_output", call_id = "other-wait", output = "Script completed" });
        Assert.Equal(AgentState.WaitingForApproval, (await codex.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == "codex:live").State);

        await AppendResponse(new { type = "function_call", name = "functions.wait", call_id = "approval-wait", arguments = "{\"cell_id\":\"42\"}" });
        await AppendResponse(new { type = "function_call_output", call_id = "approval-wait", output = "Script running with cell ID 42\nWall time 10 seconds" });
        Assert.Equal(AgentState.WaitingForApproval, (await codex.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == "codex:live").State);

        await AppendResponse(new { type = "function_call", name = "wait", call_id = "approval-final", arguments = "{\"cell_id\":\"42\"}" });
        codex = new CodexProvider(testHome);
        Assert.Equal(AgentState.WaitingForApproval, (await codex.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == "codex:live").State);

        await AppendResponse(new { type = "function_call_output", call_id = "approval-final", output = new[] { new { type = "input_text", text = "Script completed" } } });
        Assert.Equal(AgentState.Working, (await codex.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == "codex:live").State);

        await AppendResponse(new { type = "custom_tool_call", name = "exec", call_id = "aborted-approval", input = "await tools.exec_command({sandbox_permissions: 'require_escalated'});" });
        await AppendResponse(new { type = "custom_tool_call_output", call_id = "aborted-approval", output = "Script running with cell ID 43" });
        await AppendEvent("turn_aborted");
        Assert.Equal(AgentState.Stopped, (await codex.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == "codex:live").State);

        await AppendEvent("task_started");
        codex.ActiveWindow = TimeSpan.Zero;
        Assert.False((await codex.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == "codex:live").IsActive);
        codex.ActiveWindow = TimeSpan.FromHours(2);
        Assert.True((await codex.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == "codex:live").IsActive);

        await AppendEvent("turn_aborted");
        live = (await codex.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == "codex:live");
        Assert.False(live.IsActive);
        Assert.Equal(AgentState.Stopped, live.State);

        await AppendEvent("task_started");
        await AppendRaw("turn_context", new { approval_policy = "on-request", approvals_reviewer = "auto_review" });
        await AppendResponse(new { type = "custom_tool_call", name = "exec", call_id = "auto-reviewed", input = "await tools.exec_command({sandbox_permissions: 'require_escalated'});" });
        Assert.Equal(AgentState.Working, (await codex.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == "codex:live").State);
        Assert.Equal(AgentState.Working, (await new CodexProvider(testHome).DiscoverAsync(CancellationToken.None)).Single(x => x.Id == "codex:live").State);

        await AppendRaw("event_msg", new { type = "thread_settings_applied", thread_settings = new { approval_policy = "never", approvals_reviewer = "user" } });
        await AppendResponse(new { type = "function_call", name = "exec_command", call_id = "never-policy", arguments = "{\"sandbox_permissions\":\"require_escalated\"}" });
        Assert.Equal(AgentState.Working, (await codex.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == "codex:live").State);

        await AppendRaw("turn_context", new { approval_policy = "on-request", approvals_reviewer = "user" });
        await AppendResponse(new { type = "function_call", name = "exec_command", call_id = "user-review", arguments = "{\"sandbox_permissions\":\"require_escalated\"}" });
        Assert.Equal(AgentState.WaitingForApproval, (await codex.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == "codex:live").State);
    }

    [Fact]
    public async Task RateLimitAndHeadlessDetection()
    {
        using var limitHome = new TempDir("codex-limit");
        var codexDir = Path.Combine(limitHome, ".codex", "sessions");
        Directory.CreateDirectory(codexDir);
        var threadId = Guid.NewGuid().ToString();
        var rollout = Path.Combine(codexDir, "rollout-limit.jsonl");
        var stamp = DateTime.UtcNow.AddMinutes(-2);
        string Line(DateTime time, string type, object payload) => JsonSerializer.Serialize(new { timestamp = time.ToString("O"), type, payload }) + "\n";

        var resetAt = DateTimeOffset.UtcNow.AddHours(2).ToUnixTimeSeconds();
        await File.WriteAllTextAsync(rollout,
            Line(stamp, "session_meta", new { id = threadId, cwd = limitHome.Path, timestamp = stamp.ToString("O") })
            + Line(stamp, "event_msg", new { type = "task_started" })
            + Line(stamp, "event_msg", new { type = "token_count", rate_limits = new { primary = new { used_percent = 100.0, window_minutes = 300, resets_at = resetAt } } })
            + Line(stamp, "event_msg", new { type = "task_complete", error = new { message = "You've hit your usage limit. Upgrade to Pro.", codex_error_info = "usage_limit_exceeded" } }));

        var limitedCodex = new CodexProvider(limitHome) { ActiveWindow = TimeSpan.Zero };
        var limited = (await limitedCodex.DiscoverAsync(CancellationToken.None)).Single();
        Assert.Equal(AgentState.RateLimited, limited.State);
        Assert.True(limited.IsActive);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(resetAt).UtcDateTime, limited.RateLimitResetAt);

        await File.AppendAllTextAsync(rollout, Line(DateTime.UtcNow, "event_msg", new { type = "user_message" }));
        limited = (await limitedCodex.DiscoverAsync(CancellationToken.None)).Single();
        Assert.Null(limited.RateLimitResetAt);
        Assert.Equal(AgentState.Working, limited.State);

        var oldStamp = DateTime.UtcNow.AddHours(-3);
        await File.WriteAllTextAsync(rollout,
            Line(oldStamp, "session_meta", new { id = threadId, cwd = limitHome.Path, timestamp = oldStamp.ToString("O") })
            + Line(oldStamp, "event_msg", new { type = "task_complete", error = new { message = "try again in 1 hours", codex_error_info = "usage_limit_exceeded" } }));
        Assert.Empty(await new CodexProvider(limitHome) { ActiveWindow = TimeSpan.Zero }.DiscoverAsync(CancellationToken.None));

        using var execHome = new TempDir("codex-exec");
        var execRoot = Path.Combine(execHome, ".codex", "sessions");
        Directory.CreateDirectory(execRoot);
        var nowStamp = DateTime.UtcNow.ToString("O");
        await File.WriteAllTextAsync(Path.Combine(execRoot, "rollout-exec.jsonl"),
            JsonSerializer.Serialize(new { timestamp = nowStamp, type = "session_meta", payload = new { id = "exec1", timestamp = nowStamp, originator = "codex_exec", source = "exec", cwd = @"C:\p" } }) + Environment.NewLine);
        await File.WriteAllTextAsync(Path.Combine(execRoot, "rollout-ide.jsonl"),
            JsonSerializer.Serialize(new { timestamp = nowStamp, type = "session_meta", payload = new { id = "ide1", timestamp = nowStamp, originator = "codex_vscode", source = "vscode", cwd = @"C:\p" } }) + Environment.NewLine);

        var execFound = await new CodexProvider(execHome).DiscoverAsync(CancellationToken.None);
        Assert.True(execFound.Single(x => x.Id == "codex:exec1").IsHeadless);
        Assert.False(execFound.Single(x => x.Id == "codex:ide1").IsHeadless);
    }
}
