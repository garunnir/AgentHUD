using AgentHud;
using AgentHud.Discovery;
using AgentHud.Models;

var registry = new AgentSessionRegistry();
var a = new AgentSession { Id="claude:a", AgentType=AgentType.ClaudeCode, State=AgentState.Working, ProcessId=42, ProjectPath="C:\\repo", StartedAt=DateTime.UtcNow, LastActivityAt=DateTime.UtcNow, IsActive=true };
registry.Register(a);
Assert(registry.GetActiveAgents().Count == 1, "active lookup");
Assert(registry.GetByProcessId(42)?.Id == a.Id, "pid lookup");
registry.Update(a with { State=AgentState.Stopped, IsActive=false });
Assert(registry.GetActiveAgents().Count == 0, "update");
Assert(registry.Remove(a.Id), "remove");
registry.Replace([a with { LastActivityAt = a.LastActivityAt.AddMinutes(-1) }, a]);
Assert(registry.GetAllAgents().Count == 1 && registry.FindSession(a.Id) == a, "duplicate observations keep newest session");
var older = a with { Id = "codex:older", AgentType = AgentType.Codex, LastActivityAt = a.LastActivityAt.AddMinutes(-5) };
var recentIdle = a with { Id = "claude:recent", IsActive = false, LastActivityAt = a.LastActivityAt.AddMinutes(1) };
registry.Replace([older, a, recentIdle]);
Assert(registry.GetAllAgents().Select(x => x.Id).SequenceEqual(["claude:recent", a.Id, "codex:older"]), "most recently active sessions are listed first");
var monitoringNewer = a with { Id = "claude:mon", State = AgentState.Monitoring, HasBackgroundTasks = true, LastActivityAt = a.LastActivityAt.AddMinutes(5) };
var backgroundNewer = a with { Id = "paseo:bg", State = AgentState.Working, IsBackground = true, LastActivityAt = a.LastActivityAt.AddMinutes(6) };
registry.Replace([monitoringNewer, backgroundNewer, older, a, recentIdle]);
Assert(registry.GetAllAgents().Select(x => x.Id).SequenceEqual(["claude:recent", a.Id, "codex:older", "paseo:bg", "claude:mon"]), "background and Monitoring sessions sort after foreground sessions");
registry.Replace([monitoringNewer with { State = AgentState.Working, HasBackgroundTasks = false }, backgroundNewer, older, a, recentIdle]);
Assert(registry.GetAllAgents()[0].Id == "claude:mon" && registry.GetAllAgents()[^1].Id == "paseo:bg", "a Monitoring session moves back ahead once it resumes foreground work");
var testHome = Path.Combine(Path.GetTempPath(), "AgentHud-tests-" + Guid.NewGuid().ToString("N"));
var completionRegistry = new AgentSessionRegistry();
completionRegistry.Replace([a with { State = AgentState.Idle }]);
Assert(!completionRegistry.FindSession(a.Id)!.HasUnreadCompletion, "existing idle sessions do not notify on startup");
completionRegistry.Replace([a]);
completionRegistry.Replace([a with { State = AgentState.Idle }]);
Assert(completionRegistry.FindSession(a.Id)!.HasUnreadCompletion, "work ending creates unread completion");
completionRegistry.Replace([a with { State = AgentState.Idle, IsActive = false }]);
Assert(completionRegistry.FindSession(a.Id)!.DisplayState == AgentState.Completed, "completion persists through refresh and inactivity");
completionRegistry.Replace([]);
Assert(completionRegistry.FindSession(a.Id)!.HasUnreadCompletion, "missing session retained until acknowledged");
completionRegistry.AcknowledgeCompletion(a.Id);
completionRegistry.Replace([a with { State = AgentState.Idle }]);
Assert(!completionRegistry.FindSession(a.Id)!.HasUnreadCompletion, "refresh does not re-notify acknowledged completion");
completionRegistry.Replace([a]);
completionRegistry.Replace([a with { State = AgentState.Idle }]);
Assert(completionRegistry.FindSession(a.Id)!.HasUnreadCompletion, "next completion notifies again");
foreach (var resumedState in new[] { AgentState.Starting, AgentState.Working, AgentState.Thinking, AgentState.WaitingForInput, AgentState.WaitingForApproval })
{
    completionRegistry.Replace([a with { State = resumedState }]);
    Assert(!completionRegistry.FindSession(a.Id)!.HasUnreadCompletion
        && completionRegistry.FindSession(a.Id)!.DisplayState == resumedState,
        $"new work clears unread completion and displays {resumedState}");
    completionRegistry.Update(a);
    completionRegistry.Update(a with { State = AgentState.Idle });
    Assert(completionRegistry.FindSession(a.Id)!.HasUnreadCompletion, "completion after resumed work notifies again");
}
completionRegistry.Update(a);
Assert(!completionRegistry.FindSession(a.Id)!.HasUnreadCompletion, "direct update also clears completion on new work");
completionRegistry.Update(a with { State = AgentState.Idle });
completionRegistry.AcknowledgeCompletion(a.Id);
completionRegistry.Replace([a with { State = AgentState.Completed }]);
completionRegistry.AcknowledgeCompletion(a.Id);
completionRegistry.Replace([a with { State = AgentState.Completed }]);
Assert(!completionRegistry.FindSession(a.Id)!.HasUnreadCompletion, "explicit completion stays acknowledged");
var sessionsRoot = Path.Combine(testHome, ".claude", "sessions");
var clock = new TestTimeProvider();
var expiring = new AgentSessionRegistry(clock);
expiring.Replace([a]);
expiring.Replace([a with { State = AgentState.Idle }]);
clock.Now = clock.Now.AddMinutes(4).AddSeconds(59);
expiring.Replace([a with { State = AgentState.Idle, LastActivityAt = a.LastActivityAt.AddMinutes(4) }]);
Assert(expiring.FindSession(a.Id)!.HasUnreadCompletion, "completion remains blue before five minutes despite refresh");
clock.Now = clock.Now.AddSeconds(1);
expiring.Replace([a with { State = AgentState.Idle }]);
Assert(!expiring.FindSession(a.Id)!.HasUnreadCompletion && expiring.FindSession(a.Id)!.DisplayState == AgentState.Idle,
    "completion expires to idle at five minutes");
expiring.Replace([a with { State = AgentState.Idle }]);
Assert(!expiring.FindSession(a.Id)!.HasUnreadCompletion, "expired notification does not return on refresh");
expiring.Update(a);
expiring.Update(a with { State = AgentState.Completed });
Assert(expiring.FindSession(a.Id)!.HasUnreadCompletion, "next task gets a fresh completion timer");
clock.Now = clock.Now.AddMinutes(5);
expiring.Update(a with { State = AgentState.Completed });
Assert(expiring.FindSession(a.Id)!.DisplayState == AgentState.Idle, "explicit completed state displays idle after timeout");
expiring.Update(a);
expiring.Update(a with { State = AgentState.Idle });
expiring.Replace([]);
Assert(expiring.FindSession(a.Id)!.HasUnreadCompletion, "missing completion retained before timeout");
clock.Now = clock.Now.AddMinutes(5);
expiring.Replace([]);
Assert(expiring.FindSession(a.Id) is null, "missing completion removed after timeout");
var wakeClock = new TestTimeProvider();
var wakeRegistry = new AgentSessionRegistry(wakeClock);
wakeRegistry.Replace([a]);
wakeRegistry.Replace([a with { State = AgentState.Idle, WakeupAt = wakeClock.Now.UtcDateTime.AddMinutes(2) }]);
Assert(!wakeRegistry.FindSession(a.Id)!.HasUnreadCompletion, "idle before a scheduled wakeup is not a completion");
wakeRegistry.Replace([a]);
wakeClock.Now = wakeClock.Now.AddMinutes(3);
wakeRegistry.Replace([a with { State = AgentState.Idle, WakeupAt = wakeClock.Now.UtcDateTime.AddMinutes(-1) }]);
Assert(wakeRegistry.FindSession(a.Id)!.HasUnreadCompletion, "idle after the wakeup time passed is a completion again");
Directory.CreateDirectory(sessionsRoot);
try
{
    var now = DateTimeOffset.UtcNow;
    var metadata = new { pid = Environment.ProcessId, sessionId = "vscode-session", cwd = testHome,
        startedAt = now.AddMinutes(-10).ToUnixTimeMilliseconds(), updatedAt = now.ToUnixTimeMilliseconds(), status = "working" };
    var metadataPath = Path.Combine(sessionsRoot, "session.json");
    await File.WriteAllTextAsync(metadataPath, System.Text.Json.JsonSerializer.Serialize(metadata));
    var provider = new ClaudeCodeProvider(testHome);
    var found = await provider.DiscoverAsync(CancellationToken.None);
    Assert(found.Count == 1, "camelCase metadata with numeric timestamps is discovered");
    Assert(found[0].IsActive && found[0].State == AgentState.Working, "live VS Code session remains active");
    Assert(found[0].ProcessId == Environment.ProcessId && found[0].Id == "claude:vscode-session", "session identity");
    Assert(found[0].LastActivityAt == DateTimeOffset.FromUnixTimeMilliseconds(metadata.updatedAt).UtcDateTime, "Unix millisecond timestamp");

    await File.WriteAllTextAsync(metadataPath, System.Text.Json.JsonSerializer.Serialize(new {
        pid = Environment.ProcessId, sessionId = "iso-session", startedAt = now.ToString("O"), updatedAt = now.ToString("O"), status = "waiting" }));
    found = await provider.DiscoverAsync(CancellationToken.None);
    Assert(found.Single().State == AgentState.WaitingForInput, "ISO timestamp compatibility");
    await File.WriteAllTextAsync(metadataPath, System.Text.Json.JsonSerializer.Serialize(new {
        pid = Environment.ProcessId, sessionId = "busy-session", updatedAt = now.ToUnixTimeMilliseconds(), status = "busy" }));
    found = await provider.DiscoverAsync(CancellationToken.None);
    Assert(found.Single().State == AgentState.Working, "Claude busy status maps to Working");
    // 같은 대화를 두 프로세스가 열어도 한 줄로 병합
    var sharedId = Guid.NewGuid().ToString();
    var otherPid = System.Diagnostics.Process.GetProcesses().Select(x => x.Id).First(x => x > 0 && x != Environment.ProcessId);
    var sharedPath = Path.Combine(sessionsRoot, "shared.json");
    await File.WriteAllTextAsync(metadataPath, System.Text.Json.JsonSerializer.Serialize(new {
        pid = Environment.ProcessId, sessionId = sharedId, startedAt = now.AddMinutes(-5).ToUnixTimeMilliseconds(), status = "busy" }));
    await File.WriteAllTextAsync(sharedPath, System.Text.Json.JsonSerializer.Serialize(new {
        pid = otherPid, sessionId = sharedId, startedAt = now.ToUnixTimeMilliseconds(), status = "busy" }));
    var sharedRegistry = new AgentSessionRegistry();
    sharedRegistry.Replace(await provider.DiscoverAsync(CancellationToken.None));
    var shared = sharedRegistry.GetAllAgents();
    Assert(shared.Count == 1, "two live processes on one Claude conversation merge into one row");
    Assert(shared.Single().Id == $"claude:{sharedId}" && shared.Single().ConversationId == sharedId, "merged conversation keeps a stable Id");
    Assert(shared.All(x => !x.IsHeadless), "without a -p command line no row is marked headless");
    // 헤드리스 표시는 프로세스 명령줄의 -p/--print로 판단(따옴표 안 인자는 무시)
    var headlessProvider = new ClaudeCodeProvider(testHome, (pid, _) => pid == Environment.ProcessId ? "\"C:\\npm\\claude.exe\" -p --output-format json -n queue" : "claude.exe --resume=x --input-format stream-json");
    var headlessFound = await headlessProvider.DiscoverAsync(CancellationToken.None);
    Assert(headlessFound.Count == 1 && headlessFound.Single().IsHeadless, "headless and interactive processes share one conversation row");
    await File.WriteAllTextAsync(sharedPath, System.Text.Json.JsonSerializer.Serialize(new {
        pid = otherPid, sessionId = sharedId, startedAt = now.ToUnixTimeMilliseconds(), status = "idle" }));
    Assert((await headlessProvider.DiscoverAsync(CancellationToken.None)).Single().State == AgentState.Working, "idle process does not hide working headless process");
    Assert(headlessFound.All(x => x.OpenHint is null) && headlessFound.All(x => (x with { ProjectPath = testHome }).OpenHint == Loc.T("Session.OpenVsCodeConversation")), "headless row double-click opens the same conversation as the VS Code row");
    Assert(ProcessCommandLine.IsClaudeHeadless("claude --print=text") && !ProcessCommandLine.IsClaudeHeadless("claude \"fix -p flag\"") && !ProcessCommandLine.IsClaudeHeadless("-p"), "headless flag parsing ignores quoted text and the exe token");
    await File.WriteAllTextAsync(sharedPath, System.Text.Json.JsonSerializer.Serialize(new { pid = 2147483647, sessionId = sharedId, status = "busy" }));
    Assert((await provider.DiscoverAsync(CancellationToken.None)).Single().Id == $"claude:{sharedId}", "dead duplicate is dropped when a live process remains");
    File.Delete(sharedPath);
    var titleId = Guid.NewGuid().ToString();
    var emptyVsCodeId = Guid.NewGuid().ToString();
    await File.WriteAllTextAsync(metadataPath, System.Text.Json.JsonSerializer.Serialize(new {
        pid = Environment.ProcessId, sessionId = emptyVsCodeId, entrypoint = "claude-vscode", status = "idle" }));
    Assert((await provider.DiscoverAsync(CancellationToken.None)).Count == 0, "unused VS Code idle process is hidden");
    await File.WriteAllTextAsync(metadataPath, System.Text.Json.JsonSerializer.Serialize(new {
        pid = Environment.ProcessId, sessionId = emptyVsCodeId, entrypoint = "claude-vscode", status = "busy" }));
    Assert((await provider.DiscoverAsync(CancellationToken.None)).Single().State == AgentState.Working,
        "VS Code working session is visible even before transcript is created");
    var projectLogs = Path.Combine(testHome, ".claude", "projects", "test-project");
    Directory.CreateDirectory(projectLogs);
    var transcript = Path.Combine(projectLogs, titleId + ".jsonl");
    await File.WriteAllTextAsync(metadataPath, System.Text.Json.JsonSerializer.Serialize(new {
        pid = Environment.ProcessId, sessionId = titleId, name = "derived-88", status = "idle", entrypoint = "claude-vscode" }));
    await File.WriteAllTextAsync(transcript, System.Text.Json.JsonSerializer.Serialize(new {
        type = "ai-title", aiTitle = "실제 대화 제목", sessionId = titleId }) + "\n");
    found = await provider.DiscoverAsync(CancellationToken.None);
    Assert(found.Single().SessionTitle == "실제 대화 제목", "Claude conversation title overrides derived name");
    await File.AppendAllTextAsync(transcript, System.Text.Json.JsonSerializer.Serialize(new {
        type = "ai-title", aiTitle = "변경된 대화 제목", sessionId = titleId }) + "\n");
    found = await provider.DiscoverAsync(CancellationToken.None);
    Assert(found.Single().SessionTitle == "변경된 대화 제목", "Claude title refreshes on transcript growth");

    await File.WriteAllTextAsync(metadataPath, "{\"pid\":2147483647,\"sessionId\":\"stopped\",\"updatedAt\":9223372036854775807}");
    found = await provider.DiscoverAsync(CancellationToken.None);
    Assert(!found.Single().IsActive && found[0].State == AgentState.Stopped, "dead process and invalid timestamp fallback");

    async Task AppendClaudeBlock(string type, object block, string? sessionId = null)
    {
        await File.AppendAllTextAsync(transcript, System.Text.Json.JsonSerializer.Serialize(new {
            type, sessionId = sessionId ?? titleId, message = new { content = new[] { block } }
        }) + "\n");
    }
    await File.WriteAllTextAsync(metadataPath, System.Text.Json.JsonSerializer.Serialize(new {
        pid = Environment.ProcessId, sessionId = titleId, status = "busy" }));
    await AppendClaudeBlock("assistant", new { type = "tool_use", name = "AskUserQuestion", id = "ask-1" });
    found = await provider.DiscoverAsync(CancellationToken.None);
    Assert(found.Single().State == AgentState.WaitingForInput, "Claude question overrides busy metadata");
    Assert(found.Single().SessionTitle == "변경된 대화 제목", "question scanning preserves title");
    Assert((await new ClaudeCodeProvider(testHome).DiscoverAsync(CancellationToken.None)).Single().State == AgentState.WaitingForInput,
        "Claude question detected after provider restart");
    await AppendClaudeBlock("user", new { type = "tool_result", tool_use_id = "other", content = "done" });
    await AppendClaudeBlock("user", new { type = "tool_result", tool_use_id = "ask-1", content = "answer" }, "other-session");
    Assert((await provider.DiscoverAsync(CancellationToken.None)).Single().State == AgentState.WaitingForInput,
        "unrelated Claude tool results and sessions do not clear question");
    await AppendClaudeBlock("user", new { type = "tool_result", tool_use_id = "ask-1", content = "answer" });
    Assert((await provider.DiscoverAsync(CancellationToken.None)).Single().State == AgentState.Working,
        "Claude answer restores metadata state");
    await AppendClaudeBlock("assistant", new { type = "tool_use", name = "AskUserQuestion", id = "ask-2" });
    await AppendClaudeBlock("user", new { type = "tool_result", tool_use_id = "ask-2", is_error = true, content = "cancelled" });
    Assert((await provider.DiscoverAsync(CancellationToken.None)).Single().State == AgentState.Working,
        "Claude cancelled question clears wait");
    await AppendClaudeBlock("assistant", new { type = "tool_use", name = "AskUserQuestion", id = "ask-3" });
    await File.WriteAllTextAsync(metadataPath, System.Text.Json.JsonSerializer.Serialize(new {
        pid = 2147483647, sessionId = titleId, status = "busy" }));
    Assert((await provider.DiscoverAsync(CancellationToken.None)).Single().State == AgentState.Stopped,
        "pending Claude question does not override dead process");
    var midTurnId = Guid.NewGuid().ToString();
    var midTurnTranscript = Path.Combine(projectLogs, midTurnId + ".jsonl");
    string Line(string type, string stopReason, object block, bool sidechain = false) => System.Text.Json.JsonSerializer.Serialize(new {
        type, sessionId = midTurnId, isSidechain = sidechain, message = new { stop_reason = stopReason, content = new[] { block } } }) + "\n";
    await File.WriteAllTextAsync(metadataPath, System.Text.Json.JsonSerializer.Serialize(new {
        pid = Environment.ProcessId, sessionId = midTurnId, status = "idle" }));
    await File.WriteAllTextAsync(midTurnTranscript, Line("assistant", "tool_use", new { type = "tool_use", name = "Task", id = "t1" }));
    Assert((await provider.DiscoverAsync(CancellationToken.None)).Single().State == AgentState.Working,
        "idle status with an open turn (tool_use) stays Working");
    await File.AppendAllTextAsync(midTurnTranscript, Line("user", "", new { type = "tool_result", tool_use_id = "t1", content = "x" }));
    Assert((await provider.DiscoverAsync(CancellationToken.None)).Single().State == AgentState.Working,
        "idle status after tool_result stays Working until the turn ends");
    await File.AppendAllTextAsync(midTurnTranscript, Line("assistant", "end_turn", new { type = "text", text = "done" }));
    Assert((await provider.DiscoverAsync(CancellationToken.None)).Single().State == AgentState.Idle,
        "end_turn closes the turn so idle is a real completion");
    await File.AppendAllTextAsync(midTurnTranscript, Line("assistant", "tool_use", new { type = "tool_use", name = "Read", id = "s1" }, sidechain: true));
    Assert((await provider.DiscoverAsync(CancellationToken.None)).Single().State == AgentState.Idle,
        "sidechain records do not reopen the turn");
    var wakeId = Guid.NewGuid().ToString();
    var wakeTranscript = Path.Combine(projectLogs, wakeId + ".jsonl");
    string Stamped(string type, string stopReason, object block, DateTime at) => System.Text.Json.JsonSerializer.Serialize(new {
        type, sessionId = wakeId, timestamp = at.ToString("O"), message = new { stop_reason = stopReason, content = new[] { block } } }) + "\n";
    await File.WriteAllTextAsync(metadataPath, System.Text.Json.JsonSerializer.Serialize(new {
        pid = Environment.ProcessId, sessionId = wakeId, status = "idle" }));
    await File.WriteAllTextAsync(wakeTranscript,
        Stamped("assistant", "tool_use", new { type = "tool_use", name = "ScheduleWakeup", id = "w1", input = new { delaySeconds = 120 } }, DateTime.UtcNow)
        + Stamped("assistant", "end_turn", new { type = "text", text = "waiting" }, DateTime.UtcNow));
    var wakeFound = (await provider.DiscoverAsync(CancellationToken.None)).Single();
    Assert(wakeFound.WakeupAt > DateTime.UtcNow.AddMinutes(1), "ScheduleWakeup delay is read from the transcript");
    Assert(wakeFound.State == AgentState.Monitoring, "idle before a scheduled wakeup is shown as Monitoring");
    await File.AppendAllTextAsync(wakeTranscript, System.Text.Json.JsonSerializer.Serialize(new {
        type = "user", sessionId = wakeId, message = new { content = "wake up" } }) + "\n");
    Assert((await provider.DiscoverAsync(CancellationToken.None)).Single().WakeupAt is null, "wakeup prompt ends the scheduled wait");
    var bgId = Guid.NewGuid().ToString();
    var bgTranscript = Path.Combine(projectLogs, bgId + ".jsonl");
    string BgLine(string type, object content, bool sidechain = false, string? stopReason = null) => System.Text.Json.JsonSerializer.Serialize(new {
        type, sessionId = bgId, isSidechain = sidechain, timestamp = DateTime.UtcNow.ToString("O"), message = new { stop_reason = stopReason, content } }) + "\n";
    await File.WriteAllTextAsync(metadataPath, System.Text.Json.JsonSerializer.Serialize(new {
        pid = Environment.ProcessId, sessionId = bgId, status = "idle" }));
    await File.WriteAllTextAsync(bgTranscript,
        BgLine("user", new[] { new { type = "tool_result", tool_use_id = "plain", content = "Command running in background with ID: quoted1 (just quoted text)" } })
        + BgLine("assistant", new object[] {
            new { type = "tool_use", id = "b1", name = "Bash", input = new { command = "sleep 75", run_in_background = true } },
            new { type = "tool_use", id = "b2", name = "Agent", input = new { prompt = "x" } } })
        + BgLine("user", new[] { new { type = "tool_result", tool_use_id = "b1", content = "Command running in background with ID: bash1. Output is being written to: x" } })
        + BgLine("user", new[] { new { type = "tool_result", tool_use_id = "b2", content = new[] { new { type = "text", text = "Async agent launched successfully.\nagentId: agent1 (internal)" } } } }));
    var bgFound = (await provider.DiscoverAsync(CancellationToken.None)).Single();
    Assert(bgFound.HasBackgroundTasks && bgFound.State == AgentState.Working, "background launch mid-turn stays Working until end_turn");
    await File.AppendAllTextAsync(bgTranscript, BgLine("assistant", new[] { new { type = "text", text = "Waiting for background tasks." } }, stopReason: "end_turn"));
    bgFound = (await provider.DiscoverAsync(CancellationToken.None)).Single();
    Assert(bgFound.HasBackgroundTasks && bgFound.State == AgentState.Monitoring, "idle after end_turn with background Bash/Agent is shown as Monitoring");
    await File.AppendAllTextAsync(bgTranscript, BgLine("user", "<task-notification>\n<task-id>bash1</task-id>\n<status>completed</status>\n</task-notification>"));
    Assert((await provider.DiscoverAsync(CancellationToken.None)).Single().HasBackgroundTasks, "one finished task leaves the other pending");
    await File.AppendAllTextAsync(bgTranscript, BgLine("user", "<task-notification>\n<task-id>agent1</task-id>\n<status>completed</status>\n</task-notification>"));
    Assert(!(await provider.DiscoverAsync(CancellationToken.None)).Single().HasBackgroundTasks, "task-notification clears finished background tasks");
    await File.AppendAllTextAsync(bgTranscript, BgLine("user", new[] { new { type = "tool_result", tool_use_id = "b3", content = "Command running in background with ID: bash2" } }, sidechain: true));
    Assert(!(await provider.DiscoverAsync(CancellationToken.None)).Single().HasBackgroundTasks, "sidechain background tasks are ignored");
    const string queuedNotice = "<task-notification>\n<task-id>bash3</task-id>\n<status>completed</status>\n</task-notification>";
    string BgStart(string callId, string taskId) =>
        BgLine("assistant", new object[] { new { type = "tool_use", id = callId, name = "Bash", input = new { command = "sleep 75", run_in_background = true } } })
        + BgLine("user", new[] { new { type = "tool_result", tool_use_id = callId, content = $"Command running in background with ID: {taskId}. Output is being written to: x" } });
    await File.AppendAllTextAsync(bgTranscript, BgStart("b4", "bash3"));
    Assert((await provider.DiscoverAsync(CancellationToken.None)).Single().HasBackgroundTasks, "second background Bash is tracked");
    await File.AppendAllTextAsync(bgTranscript, System.Text.Json.JsonSerializer.Serialize(new {
        type = "queue-operation", operation = "enqueue", sessionId = bgId, content = queuedNotice }) + "\n");
    Assert(!(await provider.DiscoverAsync(CancellationToken.None)).Single().HasBackgroundTasks, "queued mid-turn task-notification clears the background task");
    await File.AppendAllTextAsync(bgTranscript, BgStart("b5", "bash4") + System.Text.Json.JsonSerializer.Serialize(new {
        type = "attachment", sessionId = bgId, isSidechain = false,
        attachment = new { type = "queued_command", prompt = queuedNotice.Replace("bash3", "bash4") } }) + "\n");
    Assert(!(await provider.DiscoverAsync(CancellationToken.None)).Single().HasBackgroundTasks, "queued_command attachment clears the background task");
    await File.AppendAllTextAsync(bgTranscript,
        BgLine("assistant", new[] { new { type = "tool_use", id = "m1", name = "Monitor", input = new { command = "watch", description = "delegated work" } } })
        + BgLine("user", new[] { new { type = "tool_result", tool_use_id = "m1", content = "Monitor started (task monitor1, expires in 5m unless the source ends first)." } })
        + BgLine("assistant", new[] { new { type = "text", text = "Waiting for the delegated task." } }, stopReason: "end_turn"));
    var monitorWaiting = (await provider.DiscoverAsync(CancellationToken.None)).Single();
    Assert(monitorWaiting.HasBackgroundTasks && monitorWaiting.State == AgentState.Monitoring,
        "idle while Monitor waits for delegated work is shown as Monitoring");
    await File.AppendAllTextAsync(bgTranscript, BgLine("user", "<task-notification>\n<task-id>monitor1</task-id>\n<status>completed</status>\n</task-notification>"));
    Assert(!(await provider.DiscoverAsync(CancellationToken.None)).Single().HasBackgroundTasks,
        "Monitor task notification clears the delegated wait");
    var bgRegistry = new AgentSessionRegistry(new TestTimeProvider());
    bgRegistry.Replace([a]);
    bgRegistry.Replace([a with { State = AgentState.Monitoring, HasBackgroundTasks = true }]);
    Assert(!bgRegistry.FindSession(a.Id)!.HasUnreadCompletion, "Working -> Monitoring is not a completion");
    bgRegistry.Replace([a with { State = AgentState.Idle }]);
    Assert(bgRegistry.FindSession(a.Id)!.HasUnreadCompletion, "Monitoring -> Idle triggers completion");
    bgRegistry.Replace([a]);
    bgRegistry.Replace([a with { State = AgentState.Idle, HasBackgroundTasks = true }]);
    Assert(!bgRegistry.FindSession(a.Id)!.HasUnreadCompletion, "idle with background tasks running is not a completion");
    bgRegistry.Replace([a]);
    bgRegistry.Replace([a with { State = AgentState.Idle }]);
    Assert(bgRegistry.FindSession(a.Id)!.HasUnreadCompletion, "idle after the notification-driven turn finishes is a completion");
    var codexRoot = Path.Combine(testHome, ".codex", "sessions");
    Directory.CreateDirectory(codexRoot);
    await File.WriteAllTextAsync(Path.Combine(codexRoot, "guardian.jsonl"),
        System.Text.Json.JsonSerializer.Serialize(new { type = "session_meta", payload = new {
            id = "guardian", session_id = "parent", parent_thread_id = "parent",
            source = new { subagent = new { other = "guardian" } }
        } }) + "\n");
    await File.WriteAllTextAsync(Path.Combine(codexRoot, "parent.jsonl"),
        "{\"type\":\"session_meta\",\"payload\":{\"session_id\":\"parent\",\"id\":\"parent\"}}\n");
    await File.WriteAllTextAsync(Path.Combine(codexRoot, "child.jsonl"),
        "{\"type\":\"session_meta\",\"payload\":{\"session_id\":\"parent\",\"id\":\"child\",\"parent_thread_id\":\"parent\"}}\n");
    await File.WriteAllTextAsync(Path.Combine(codexRoot, "legacy.jsonl"),
        "{\"type\":\"session_meta\",\"payload\":{\"session_id\":\"legacy\"}}\n");
    var combined = new AgentSessionRegistry();
    var notifications = 0;
    combined.Changed += (_, _) => notifications++;
    await using var discovery = new AgentDiscoveryService([provider, new CodexProvider(testHome)], combined);
    await discovery.RefreshAsync(CancellationToken.None);
    Assert(combined.GetAllAgents().Count == 4, "parent, child, legacy and Claude reach HUD registry together");
    Assert(combined.FindSession("codex:child")?.ParentSessionId == "codex:parent", "child thread identity and parent link");
    Assert(combined.FindSession("codex:guardian") is null, "internal guardian is excluded while task subagents remain visible");
    await discovery.RefreshAsync(CancellationToken.None);
    Assert(notifications == 2, "HUD notifications continue after repeated refresh");
    Assert(AgentDiscoveryService.IsIgnoredChange(@"C:\x\conversation_summaries.db-shm") && AgentDiscoveryService.IsIgnoredChange(@"C:\x\state.vscdb-SHM"), "SQLite -shm touches from our own reads do not trigger rescans");
    Assert(!AgentDiscoveryService.IsIgnoredChange(@"C:\x\conversations\a.db-wal") && !AgentDiscoveryService.IsIgnoredChange(@"C:\x\opencode.db") && !AgentDiscoveryService.IsIgnoredChange(@"C:\x\s.jsonl"), "real writes (-wal, db, jsonl) still trigger rescans");
    {
        var burstRoot = Directory.CreateTempSubdirectory("agenthud-burst-").FullName;
        var counter = new CountingProvider(burstRoot);
        await using (var burst = new AgentDiscoveryService([counter], new AgentSessionRegistry()))
        {
            burst.Start();
            await Task.Delay(300);
            var before = counter.Calls;
            for (var i = 0; i < 30; i++) await File.WriteAllTextAsync(Path.Combine(burstRoot, "x.db-shm"), i.ToString());
            await Task.Delay(AgentDiscoveryService.ChangeDelay + TimeSpan.FromMilliseconds(200));
            Assert(counter.Calls == before, "-shm-only changes do not trigger a rescan");
            for (var i = 0; i < 30; i++) await File.AppendAllTextAsync(Path.Combine(burstRoot, "s.jsonl"), "{}\n");
            await Task.Delay(AgentDiscoveryService.ChangeDelay * 2);
            var scans = counter.Calls - before;
            Assert(scans is >= 1 and <= 2, $"a burst of watcher events coalesces into one rescan (got {scans})");
        }
        Directory.Delete(burstRoot, true);
    }
    var livePath = Path.Combine(codexRoot, "live.jsonl");
    var old = DateTime.UtcNow.AddHours(-1);
    await File.WriteAllTextAsync(livePath, "{\"type\":\"session_meta\",\"payload\":{\"id\":\"live\"}}\n");
    async Task AppendEvent(string eventType)
    {
        await File.AppendAllTextAsync(livePath, System.Text.Json.JsonSerializer.Serialize(new {
            timestamp = DateTime.UtcNow.ToString("O"), type = "event_msg", payload = new { type = eventType }
        }) + "\n");
        File.SetLastWriteTimeUtc(livePath, old);
    }
    var codex = new CodexProvider(testHome);
    await AppendEvent("task_started");
    var live = (await codex.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == "codex:live");
    Assert(live.IsActive && live.State == AgentState.Working, "recent event in file with stale mtime is active");
    await AppendEvent("task_complete");
    live = (await codex.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == "codex:live");
    Assert(live.IsActive && live.State == AgentState.Idle, "size change updates completion to idle despite unchanged mtime");
    await AppendEvent("task_started");
    live = (await codex.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == "codex:live");
    Assert(live.State == AgentState.Working, "next turn resumes working");
    async Task AppendResponse(object payload)
    {
        await File.AppendAllTextAsync(livePath, System.Text.Json.JsonSerializer.Serialize(new {
            timestamp = DateTime.UtcNow.ToString("O"), type = "response_item", payload
        }) + "\n");
    }
    foreach (var name in new[] { "request_user_input", "functions.request_user_input" })
    {
        await AppendResponse(new { type = "function_call", name, call_id = "question" });
        live = (await codex.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == "codex:live");
        Assert(live.State == AgentState.WaitingForInput, "question tool enters input wait");
        live = (await new CodexProvider(testHome).DiscoverAsync(CancellationToken.None)).Single(x => x.Id == "codex:live");
        Assert(live.State == AgentState.WaitingForInput, "question wait discovered on startup");
        await AppendResponse(new { type = "function_call_output", call_id = "unrelated", output = "done" });
        live = (await codex.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == "codex:live");
        Assert(live.State == AgentState.WaitingForInput, "unrelated output does not answer question");
        await AppendResponse(new { type = "function_call_output", call_id = "question", output = "answer" });
        live = (await codex.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == "codex:live");
        Assert(live.State == AgentState.Working, "question response resumes work");
    }
    await AppendResponse(new { type = "function_call", name = "request_user_input_async", call_id = "async-question" });
    live = (await codex.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == "codex:live");
    Assert(live.State == AgentState.WaitingForInput, "async question waits for user");
    await AppendResponse(new { type = "function_call_output", call_id = "async-question", output = "{\"accepted\":true}" });
    await AppendResponse(new { type = "reasoning" });
    await AppendEvent("task_complete");
    live = (await codex.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == "codex:live");
    Assert(live.State == AgentState.WaitingForInput, "async acceptance and turn completion do not answer question");
    live = (await new CodexProvider(testHome).DiscoverAsync(CancellationToken.None)).Single(x => x.Id == "codex:live");
    Assert(live.State == AgentState.WaitingForInput, "async wait survives provider restart");
    await AppendEvent("user_message");
    live = (await codex.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == "codex:live");
    Assert(live.State == AgentState.Working, "user message clears inferred async wait");
    foreach (var approval in new object[] {
        new { type = "function_call", name = "exec_command", call_id = "approval", arguments = "{\"sandbox_permissions\":\"require_escalated\"}" },
        new { type = "custom_tool_call", name = "exec", call_id = "approval", input = "text(await tools.exec_command({cmd:\"Get-Location\",sandbox_permissions:\"require_escalated\"}));" },
        new { type = "custom_tool_call", name = "functions.exec", call_id = "approval", input = "await tools.exec_command({sandbox_permissions: \"require_escalated\"});" }
    })
    {
        await AppendResponse(approval);
        live = (await codex.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == "codex:live");
        Assert(live.State == AgentState.WaitingForApproval, "escalated command waits for approval");
        await AppendResponse(new { type = "reasoning" });
        live = (await new CodexProvider(testHome).DiscoverAsync(CancellationToken.None)).Single(x => x.Id == "codex:live");
        Assert(live.State == AgentState.WaitingForApproval, "approval survives reasoning and provider restart");
        await AppendResponse(new { type = "function_call_output", call_id = "unrelated", output = "done" });
        live = (await codex.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == "codex:live");
        Assert(live.State == AgentState.WaitingForApproval, "unrelated output keeps approval pending");
        await AppendResponse(new { type = "function_call_output", call_id = "approval", output = "rejected by user" });
        live = (await codex.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == "codex:live");
        Assert(live.State == AgentState.Working, "approval result clears wait");
    }
    // Code-mode exec may yield before the user approves; only its cell's final result ends the wait.
    await AppendResponse(new { type = "custom_tool_call", name = "exec", call_id = "yielded-approval", input = "await tools.exec_command({sandbox_permissions: 'require_escalated'});" });
    await AppendResponse(new { type = "custom_tool_call_output", call_id = "yielded-approval", output = new[] { new { type = "input_text", text = "Script running with cell ID 42\nWall time 30 seconds" } } });
    live = (await codex.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == "codex:live");
    Assert(live.State == AgentState.WaitingForApproval, "yielded exec preserves approval wait");
    codex = new CodexProvider(testHome);
    live = (await codex.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == "codex:live");
    Assert(live.State == AgentState.WaitingForApproval, "yielded approval survives restart");
    await AppendResponse(new { type = "function_call", name = "wait", call_id = "other-wait", arguments = "{\"cell_id\":\"99\"}" });
    await AppendResponse(new { type = "function_call_output", call_id = "other-wait", output = "Script completed" });
    live = (await codex.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == "codex:live");
    Assert(live.State == AgentState.WaitingForApproval, "unrelated cell completion preserves approval wait");
    await AppendResponse(new { type = "function_call", name = "functions.wait", call_id = "approval-wait", arguments = "{\"cell_id\":\"42\"}" });
    await AppendResponse(new { type = "function_call_output", call_id = "approval-wait", output = "Script running with cell ID 42\nWall time 10 seconds" });
    live = (await codex.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == "codex:live");
    Assert(live.State == AgentState.WaitingForApproval, "repeated yield preserves approval wait");
    await AppendResponse(new { type = "function_call", name = "wait", call_id = "approval-final", arguments = "{\"cell_id\":\"42\"}" });
    codex = new CodexProvider(testHome);
    live = (await codex.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == "codex:live");
    Assert(live.State == AgentState.WaitingForApproval, "pending wait call survives restart");
    await AppendResponse(new { type = "function_call_output", call_id = "approval-final", output = new[] { new { type = "input_text", text = "Script completed" } } });
    live = (await codex.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == "codex:live");
    Assert(live.State == AgentState.Working, "final cell result clears approval wait");
    await AppendResponse(new { type = "custom_tool_call", name = "exec", call_id = "aborted-approval", input = "await tools.exec_command({sandbox_permissions: 'require_escalated'});" });
    await AppendResponse(new { type = "custom_tool_call_output", call_id = "aborted-approval", output = "Script running with cell ID 43" });
    await AppendEvent("turn_aborted");
    live = (await codex.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == "codex:live");
    Assert(live.State == AgentState.Stopped, "abort clears yielded approval");
    await AppendEvent("task_started");
    codex.ActiveWindow = TimeSpan.Zero;
    live = (await codex.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == "codex:live");
    Assert(!live.IsActive, "configured active window expires recent session");
    codex.ActiveWindow = TimeSpan.FromHours(2);
    live = (await codex.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == "codex:live");
    Assert(live.IsActive, "longer active window keeps session active");
    await AppendEvent("turn_aborted");
    live = (await codex.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == "codex:live");
    Assert(!live.IsActive && live.State == AgentState.Stopped, "aborted turn stops");
    // Auto-review(가디언)나 approval_policy=never는 사용자에게 묻지 않음
    async Task AppendRaw(string type, object payload) => await File.AppendAllTextAsync(livePath, System.Text.Json.JsonSerializer.Serialize(new {
        timestamp = DateTime.UtcNow.ToString("O"), type, payload }) + "\n");
    await AppendEvent("task_started");
    await AppendRaw("turn_context", new { approval_policy = "on-request", approvals_reviewer = "auto_review" });
    await AppendResponse(new { type = "custom_tool_call", name = "exec", call_id = "auto-reviewed", input = "await tools.exec_command({sandbox_permissions: 'require_escalated'});" });
    live = (await codex.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == "codex:live");
    Assert(live.State == AgentState.Working, "auto-reviewed escalation does not wait for user approval");
    live = (await new CodexProvider(testHome).DiscoverAsync(CancellationToken.None)).Single(x => x.Id == "codex:live");
    Assert(live.State == AgentState.Working, "auto-review setting is read on startup");
    await AppendRaw("event_msg", new { type = "thread_settings_applied", thread_settings = new { approval_policy = "never", approvals_reviewer = "user" } });
    await AppendResponse(new { type = "function_call", name = "exec_command", call_id = "never-policy", arguments = "{\"sandbox_permissions\":\"require_escalated\"}" });
    live = (await codex.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == "codex:live");
    Assert(live.State == AgentState.Working, "never policy does not wait for approval");
    await AppendRaw("turn_context", new { approval_policy = "on-request", approvals_reviewer = "user" });
    await AppendResponse(new { type = "function_call", name = "exec_command", call_id = "user-review", arguments = "{\"sandbox_permissions\":\"require_escalated\"}" });
    live = (await codex.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == "codex:live");
    Assert(live.State == AgentState.WaitingForApproval, "user reviewer waits for approval");
}
finally { Directory.Delete(testHome, recursive: true); }
var memoPath = Path.Combine(Path.GetTempPath(), "AgentHud-memos-" + Guid.NewGuid().ToString("N") + ".json");
try
{
    var memos = new AgentHud.MemoStore(memoPath);
    var changes = 0;
    memos.Changed += (_, _) => changes++;
    memos.SetGlobal("todo");
    memos.SetProject("C:\\Repo\\", "project note");
    Assert(memos.HasProject("c:\\repo") && memos.GetProject("C:\\Repo") == "project note", "project memo lookup ignores case and trailing separator");
    Assert(!memos.HasProject("C:\\other") && !memos.HasProject(null), "missing project memo");
    memos.SetGlobal("todo");
    Assert(changes == 2, "unchanged memo does not save");
    var reloaded = new AgentHud.MemoStore(memoPath);
    Assert(reloaded.Global == "todo" && reloaded.GetProject("c:\\REPO") == "project note", "memos persist across reload");
    reloaded.SetProject("C:\\Repo", "  ");
    Assert(!new AgentHud.MemoStore(memoPath).HasProject("C:\\Repo"), "blank project memo removes it");
}
finally { File.Delete(memoPath); }
var seoul = TimeZoneInfo.FindSystemTimeZoneById("Asia/Seoul");
var limitEvent = new DateTime(2026, 9, 29, 5, 29, 3, DateTimeKind.Utc); // 14:29 KST
Assert(RateLimitParser.ParseReset("You've hit your usage limit. ... or try again at 4:34 PM.", limitEvent, seoul) == new DateTime(2026, 9, 29, 7, 34, 0, DateTimeKind.Utc),
    "Codex reset clock time in local zone");
Assert(RateLimitParser.ParseReset("try again at 1:05 PM.", limitEvent, seoul) == new DateTime(2026, 9, 30, 4, 5, 0, DateTimeKind.Utc),
    "reset clock earlier than event rolls to next day");
Assert(RateLimitParser.ParseReset("You've hit your limit · resets 3pm (Asia/Seoul)", limitEvent) == new DateTime(2026, 9, 29, 6, 0, 0, DateTimeKind.Utc),
    "Claude reset with IANA time zone");
Assert(RateLimitParser.ParseReset("Weekly limit reached ∙ resets Oct 3, 4:30pm", limitEvent, seoul) == new DateTime(2026, 10, 3, 7, 30, 0, DateTimeKind.Utc),
    "reset with month and day");
Assert(RateLimitParser.ParseReset("Claude AI usage limit reached|1790686347", limitEvent) == DateTimeOffset.FromUnixTimeSeconds(1790686347).UtcDateTime,
    "legacy unix reset suffix");
Assert(RateLimitParser.ParseReset("try again in 2 hours 15 minutes", limitEvent) == limitEvent.AddMinutes(135), "relative reset");
Assert(RateLimitParser.ParseReset("Credit balance is too low", limitEvent) is null && !RateLimitParser.LooksLikeUsageLimit("Credit balance is too low"),
    "billing error is not a usage limit");
var limitHome = Path.Combine(Path.GetTempPath(), "AgentHud-limit-" + Guid.NewGuid().ToString("N"));
try
{
    var codexDir = Path.Combine(limitHome, ".codex", "sessions");
    Directory.CreateDirectory(codexDir);
    var threadId = Guid.NewGuid().ToString();
    var rollout = Path.Combine(codexDir, "rollout-limit.jsonl");
    var stamp = DateTime.UtcNow.AddMinutes(-2);
    string Line(DateTime time, string type, object payload) => System.Text.Json.JsonSerializer.Serialize(new { timestamp = time.ToString("O"), type, payload }) + "\n";
    var resetAt = DateTimeOffset.UtcNow.AddHours(2).ToUnixTimeSeconds();
    await File.WriteAllTextAsync(rollout,
        Line(stamp, "session_meta", new { id = threadId, cwd = limitHome, timestamp = stamp.ToString("O") })
        + Line(stamp, "event_msg", new { type = "task_started" })
        + Line(stamp, "event_msg", new { type = "token_count", rate_limits = new { primary = new { used_percent = 100.0, window_minutes = 300, resets_at = resetAt } } })
        + Line(stamp, "event_msg", new { type = "task_complete", error = new { message = "You've hit your usage limit. Upgrade to Pro.", codex_error_info = "usage_limit_exceeded" } }));
    var limitedCodex = new CodexProvider(limitHome) { ActiveWindow = TimeSpan.Zero };
    var limited = (await limitedCodex.DiscoverAsync(CancellationToken.None)).Single();
    Assert(limited.State == AgentState.RateLimited && limited.IsActive, "Codex usage limit is rate limited and kept active");
    Assert(limited.RateLimitResetAt == DateTimeOffset.FromUnixTimeSeconds(resetAt).UtcDateTime, "Codex reset falls back to exhausted window");
    await File.AppendAllTextAsync(rollout, Line(DateTime.UtcNow, "event_msg", new { type = "user_message" }));
    limited = (await limitedCodex.DiscoverAsync(CancellationToken.None)).Single();
    Assert(limited.RateLimitResetAt is null && limited.State == AgentState.Working, "new Codex turn clears usage limit");
    var oldStamp = DateTime.UtcNow.AddHours(-3);
    await File.WriteAllTextAsync(rollout,
        Line(oldStamp, "session_meta", new { id = threadId, cwd = limitHome, timestamp = oldStamp.ToString("O") })
        + Line(oldStamp, "event_msg", new { type = "task_complete", error = new { message = "try again in 1 hours", codex_error_info = "usage_limit_exceeded" } }));
    Assert((await new CodexProvider(limitHome) { ActiveWindow = TimeSpan.Zero }.DiscoverAsync(CancellationToken.None)).Count == 0,
        "long-expired Codex limit does not keep session visible");

    var claudeSessions = Path.Combine(limitHome, ".claude", "sessions");
    var claudeProject = Path.Combine(limitHome, ".claude", "projects", "p");
    Directory.CreateDirectory(claudeSessions);
    Directory.CreateDirectory(claudeProject);
    var claudeId = Guid.NewGuid().ToString();
    await File.WriteAllTextAsync(Path.Combine(claudeSessions, "s.json"), System.Text.Json.JsonSerializer.Serialize(new {
        pid = Environment.ProcessId, sessionId = claudeId, cwd = limitHome, status = "idle" }));
    var claudeLog = Path.Combine(claudeProject, claudeId + ".jsonl");
    string ClaudeLine(string type, string text, bool apiError = false, string? error = null) => System.Text.Json.JsonSerializer.Serialize(new {
        type, sessionId = claudeId, timestamp = DateTime.UtcNow.ToString("O"), isApiErrorMessage = apiError, error,
        message = new { content = new[] { new { type = "text", text } } } }) + "\n";
    var resetLocal = DateTime.Now.AddHours(1);
    await File.WriteAllTextAsync(claudeLog, ClaudeLine("user", "작업해줘")
        + ClaudeLine("assistant", $"You've hit your limit · resets {resetLocal.ToString("h:mmtt", System.Globalization.CultureInfo.InvariantCulture)}", true, "rate_limit"));
    var claude = (await new ClaudeCodeProvider(limitHome).DiscoverAsync(CancellationToken.None)).Single();
    Assert(claude.State == AgentState.RateLimited && claude.RateLimitResetAt is { } claudeReset
        && Math.Abs((claudeReset - resetLocal.ToUniversalTime()).TotalMinutes) < 1, "Claude usage limit detected with reset time");
    await File.AppendAllTextAsync(claudeLog, System.Text.Json.JsonSerializer.Serialize(new {
        type = "assistant", sessionId = claudeId, message = new { content = new[] { new { type = "tool_use", name = "AskUserQuestion", id = "limited-question" } } }
    }) + "\n" + ClaudeLine("assistant", "try again in 1 hours", true, "rate_limit"));
    claude = (await new ClaudeCodeProvider(limitHome).DiscoverAsync(CancellationToken.None)).Single();
    Assert(claude.State == AgentState.WaitingForInput && claude.RateLimitResetAt > DateTime.UtcNow,
        "Claude pending question stays yellow despite usage limit");
    await File.AppendAllTextAsync(claudeLog, System.Text.Json.JsonSerializer.Serialize(new {
        type = "user", sessionId = claudeId, message = new { content = new[] { new { type = "tool_result", tool_use_id = "limited-question", content = "answer" } } }
    }) + "\n" + ClaudeLine("assistant", "try again in 1 hours", true, "rate_limit"));
    Assert((await new ClaudeCodeProvider(limitHome).DiscoverAsync(CancellationToken.None)).Single().State == AgentState.RateLimited,
        "Claude usage limit is visible once question is answered");
    await File.AppendAllTextAsync(claudeLog, ClaudeLine("user", "계속"));
    claude = (await new ClaudeCodeProvider(limitHome).DiscoverAsync(CancellationToken.None)).Single();
    Assert(claude.RateLimitResetAt is null && claude.State == AgentState.Idle, "new Claude message clears usage limit");
    await File.AppendAllTextAsync(claudeLog, ClaudeLine("assistant", "Credit balance is too low", true, "billing_error"));
    Assert((await new ClaudeCodeProvider(limitHome).DiscoverAsync(CancellationToken.None)).Single().RateLimitResetAt is null,
        "Claude billing error is not auto-resumable");

    // PATH에 codex가 없으면 VS Code 확장에 들어 있는 CLI를 찾음
    var fakeCodex = Path.Combine(limitHome, ".vscode", "extensions", "openai.chatgpt-1.0.0-win32-x64", "bin", "windows-x86_64", "codex.exe");
    Directory.CreateDirectory(Path.GetDirectoryName(fakeCodex)!);
    await File.WriteAllTextAsync(fakeCodex, "");
    var resumeClock = new TestTimeProvider();
    var launches = new List<(string Id, System.Diagnostics.ProcessStartInfo Info, string Prompt)>();
    var resumer = new AgentHud.AutoResumer(limitHome, limitHome, resumeClock, (session, info, prompt) => { launches.Add((session.Id, info, prompt)); return true; });
    var due = new AgentSession { Id = $"codex:{threadId}", AgentType = AgentType.Codex, ProjectPath = limitHome,
        RateLimitResetAt = resumeClock.Now.UtcDateTime.AddMinutes(-2) };
    resumer.Check([due]);
    Assert(launches.Count == 0, "auto resume is off by default");
    resumer.Enabled = true;
    resumer.Check([due with { RateLimitResetAt = resumeClock.Now.UtcDateTime.AddSeconds(-30) }]);
    Assert(launches.Count == 0, "auto resume waits after reset");
    resumer.Check([due, due with { Id = "codex:child", ParentSessionId = due.Id }, due with { Id = "codex:old", RateLimitResetAt = resumeClock.Now.UtcDateTime.AddHours(-2) }]);
    resumer.Check([due]);
    Assert(launches.Count == 1 && launches[0].Id == due.Id, "resume once per reset, skipping children and stale limits");
    Assert(launches[0].Info.ArgumentList.SkipWhile(x => x != "exec").SequenceEqual(new[] { "exec", "resume", "--skip-git-repo-check", "-c", "sandbox_mode=workspace-write", threadId, "-" })
        && launches[0].Info.WorkingDirectory == limitHome && launches[0].Prompt == AgentHud.AutoResumer.DefaultPrompt, "Codex resume command");
    resumer.Check([due with { RateLimitResetAt = resumeClock.Now.UtcDateTime.AddMinutes(-3) }]);
    Assert(launches.Count == 2, "a new limit on the same session resumes again");
    var notifier = new AgentHud.RateLimitNotifier(resumeClock);
    Assert(notifier.TakeDue([due with { RateLimitResetAt = resumeClock.Now.UtcDateTime.AddMinutes(1) }]).Count == 0, "no reset notification before reset");
    Assert(notifier.TakeDue([due, due with { Id = "codex:child", ParentSessionId = due.Id }, due with { Id = "codex:old", RateLimitResetAt = resumeClock.Now.UtcDateTime.AddHours(-2) }])
        .Select(x => x.Id).SequenceEqual([due.Id]), "reset notification for due top-level session only");
    Assert(notifier.TakeDue([due]).Count == 0, "reset notified once");
    notifier.Enabled = false;
    Assert(notifier.TakeDue([due with { RateLimitResetAt = resumeClock.Now.UtcDateTime.AddMinutes(-5) }]).Count == 0, "reset notification can be turned off");
    var claudeInfo = resumer.CreateStartInfo(new AgentSession { Id = $"claude:{claudeId}", AgentType = AgentType.ClaudeCode, ProjectPath = limitHome });
    if (claudeInfo is not null)
        Assert(claudeInfo.ArgumentList.SkipWhile(x => x != "--resume").SequenceEqual(new[] { "--resume", claudeId, "-p", "--permission-mode", "acceptEdits" }), "Claude resume command");
    Assert(resumer.CreateStartInfo(due with { Id = "codex:not-a-guid & calc" }) is null, "non-GUID session ids are never passed to a command line");
}
finally { Directory.Delete(limitHome, recursive: true); }
var locTable = "# comment\nkey\ten\tko\tja\nLanguage.Name\tEnglish\t한국어\t日本語\nA\tHello\t안녕\t\nB\tOnly English\t\t\nC\tLine\\nBreak\t\t\n";
var korean = new AgentHud.Loc(new System.Globalization.CultureInfo("ko-KR"), new StringReader(locTable));
Assert(korean["A"] == "안녕", "system language (ko-KR → ko) is used");
Assert(korean["B"] == "Only English" && korean["Missing"] == "Missing", "missing strings fall back to English, then the key");
Assert(korean["C"] == "Line\nBreak", "table cells unescape \\n");
var french = new AgentHud.Loc(new System.Globalization.CultureInfo("fr-FR"), new StringReader(locTable));
Assert(french["A"] == "Hello", "untranslated system language uses English");
french.Language = "ko";
Assert(french["A"] == "안녕" && french["B"] == "Only English", "chosen language is used, then English");
korean.Language = "en";
Assert(korean["A"] == "Hello", "chosen language overrides the system language");
korean.Language = "xx";
Assert(korean.Language == AgentHud.Loc.Auto && korean["A"] == "안녕", "unknown language resets to the system language");
Assert(french.Languages.Select(x => x.Name).SequenceEqual(["English", "한국어", "日本語"]), "languages come from table header");
Assert(AgentHud.Loc.Instance["Settings.Title"] != "Settings.Title" && AgentHud.Loc.Instance["Language.Name"] != "Language.Name", "embedded Strings.tsv loads");
var promptResumer = new AgentHud.AutoResumer(Path.GetTempPath(), Path.GetTempPath());
promptResumer.Prompt = "사용량 한도로 중단됐던 작업을 이어서 진행해 주세요.";
Assert(promptResumer.CustomPrompt is null && promptResumer.Prompt == AgentHud.AutoResumer.DefaultPrompt, "a saved default prompt in any language follows the current language");
promptResumer.Prompt = "keep going";
Assert(promptResumer.CustomPrompt == "keep going", "a custom resume prompt is kept");
// Remote Control: 매직패킷 판별, 대상 세션, 명령줄
{
    byte[] mac = [0x01, 0x23, 0x45, 0x67, 0x89, 0xAB];
    byte[] Packet(byte[] target, byte[]? tail = null, int prefix = 0) =>
        [.. new byte[prefix], .. Enumerable.Repeat((byte)0xFF, 6), .. Enumerable.Range(0, 16).SelectMany(_ => target), .. tail ?? []];
    Assert(AgentHud.MagicPacketListener.IsMagicPacket(Packet(mac), [mac]), "magic packet for this MAC is detected");
    Assert(AgentHud.MagicPacketListener.IsMagicPacket(Packet(mac, prefix: 14), [[9, 9, 9, 9, 9, 9], mac]), "magic packet may follow a header and match any local MAC");
    Assert(!AgentHud.MagicPacketListener.IsMagicPacket(Packet([1, 2, 3, 4, 5, 6]), [mac]) && !AgentHud.MagicPacketListener.IsMagicPacket(Packet(mac)[..^1], [mac]),
        "magic packet for another MAC or truncated is ignored");
    Assert(AgentHud.MagicPacketListener.TryParsePassword("aa-bb:cc dd", out var pw4) && pw4!.SequenceEqual(new byte[] { 0xAA, 0xBB, 0xCC, 0xDD })
        && AgentHud.MagicPacketListener.TryParsePassword(" ", out var noPw) && noPw is null
        && !AgentHud.MagicPacketListener.TryParsePassword("12-34-5", out _) && !AgentHud.MagicPacketListener.TryParsePassword("zz-zz-zz-zz", out _),
        "SecureOn password parses 4/6 hex bytes, empty means none");
    Assert(AgentHud.MagicPacketListener.IsMagicPacket(Packet(mac, pw4), [mac], pw4) && !AgentHud.MagicPacketListener.IsMagicPacket(Packet(mac), [mac], pw4)
        && !AgentHud.MagicPacketListener.IsMagicPacket(Packet(mac, [0xAA, 0xBB, 0xCC, 0x00]), [mac], pw4), "SecureOn password must match when set");

    var rcHome = Path.Combine(Path.GetTempPath(), "agenthud-rc-" + Guid.NewGuid());
    try
    {
        var fakeClaude = Path.Combine(rcHome, ".vscode", "extensions", "anthropic.claude-code-1.0.0", "resources", "native-binary", "claude.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(fakeClaude)!);
        await File.WriteAllTextAsync(fakeClaude, "");
        var rcClock = new TestTimeProvider();
        var rc = new AgentHud.RemoteControlLauncher(rcHome, rcHome, rcClock);
        var latestId = Guid.NewGuid();
        var latest = new AgentSession { Id = $"claude:{latestId}", AgentType = AgentType.ClaudeCode, ProjectPath = rcHome, LastActivityAt = DateTime.UtcNow };
        var picked = AgentHud.RemoteControlLauncher.PickTarget([
            latest with { Id = $"claude:{Guid.NewGuid()}", LastActivityAt = DateTime.UtcNow.AddHours(-1) }, latest,
            latest with { Id = $"codex:{Guid.NewGuid()}", AgentType = AgentType.Codex, LastActivityAt = DateTime.UtcNow.AddHours(1) },
            latest with { Id = $"claude:{Guid.NewGuid()}", ParentSessionId = latest.Id, LastActivityAt = DateTime.UtcNow.AddHours(1) },
            latest with { Id = $"claude:{Guid.NewGuid()}", ProjectPath = Path.Combine(rcHome, "missing"), LastActivityAt = DateTime.UtcNow.AddHours(1) }]);
        Assert(picked?.Id == latest.Id, "remote control targets the latest top-level Claude session in an existing folder");
        var continueInfo = rc.CreateStartInfo(latest, fork: false)!;
        var forkInfo = rc.CreateStartInfo(latest, fork: true)!;
        Assert(continueInfo.ArgumentList.SkipWhile(x => x != "remote-control").SequenceEqual(["remote-control", "-c"]) && continueInfo.WorkingDirectory == rcHome && !continueInfo.CreateNoWindow,
            "remote control first reattaches in the session folder with a visible console");
        Assert(forkInfo.ArgumentList.SkipWhile(x => x != "--resume").SequenceEqual(["--resume", latestId.ToString(), "--fork-session", "--remote-control"]),
            "remote control falls back to forking the latest conversation");
        Assert(!rc.TryBegin(), "remote control is off by default");
        rc.Enabled = true;
        Assert(rc.TryBegin() && !rc.TryBegin(), "remote control triggers once per cooldown (wake + packet, broadcast repeats)");
        rcClock.Now += AgentHud.RemoteControlLauncher.Cooldown;
        Assert(rc.TryBegin(), "remote control can trigger again after the cooldown");
    }
    finally { try { Directory.Delete(rcHome, true); } catch (IOException) { } }
}
// OpenCode discovery uses an isolated SQLite fixture, never the user's database.
var openHome = Path.Combine(Path.GetTempPath(), "agenthud-opencode-" + Guid.NewGuid());
try
{
    var openClock = new TestTimeProvider();
    var openProvider = new OpenCodeProvider(openHome, openClock);
    Assert((await openProvider.DiscoverAsync(CancellationToken.None)).Count == 0, "missing OpenCode database is empty");
    var openRoot = Path.Combine(openHome, ".local", "share", "opencode");
    Directory.CreateDirectory(openRoot);
    using (var db = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
        { DataSource = Path.Combine(openRoot, "opencode.db"), Pooling = false }.ToString()))
    {
        await db.OpenAsync();
        async Task Execute(string sql)
        {
            using var cmd = db.CreateCommand(); cmd.CommandText = sql;
            cmd.Parameters.AddWithValue("$now", openClock.Now.ToUnixTimeMilliseconds());
            await cmd.ExecuteNonQueryAsync();
        }
        await Execute("""
            PRAGMA journal_mode=WAL;
            CREATE TABLE session(id TEXT PRIMARY KEY, directory TEXT, title TEXT, time_created INTEGER, time_updated INTEGER, time_archived INTEGER);
            CREATE TABLE message(id TEXT PRIMARY KEY, session_id TEXT, time_created INTEGER, data TEXT);
            INSERT INTO session VALUES ('ses_live', '/project', 'Build feature', $now, $now, NULL),
                ('ses_old', '/project', 'Old', $now-7200000, $now-7200000, NULL),
                ('ses_archived', '/project', 'Archived', $now, $now, $now),
                ('ses_bad', '/project', 'Bad message', $now, $now, NULL),
                ('ses_empty', '', 'No project', $now, $now, NULL);
            INSERT INTO message VALUES ('msg_1', 'ses_live', $now, '{"role":"user"}'),
                ('msg_bad', 'ses_bad', $now, '{broken');
            """);
        var found = await openProvider.DiscoverAsync(CancellationToken.None);
        Assert(found.Count == 3, "OpenCode excludes stale and pathless sessions, reads WAL");
        var liveOpen = found.Single(x => x.Id == "opencode:ses_live");
        Assert(liveOpen.AgentType == AgentType.OpenCode && liveOpen.DisplayName == "OpenCode" && liveOpen.State == AgentState.Working
            && liveOpen.SessionTitle == "Build feature" && liveOpen.WorktreePath == "/project", "OpenCode maps identity, title, project and working state");
        Assert(found.Single(x => x.Id == "opencode:ses_archived") is { IsActive: false, State: AgentState.Completed }, "OpenCode archived session is completed");
        Assert(found.Single(x => x.Id == "opencode:ses_bad").State == AgentState.Idle, "malformed OpenCode message is isolated");
        await Execute("""INSERT INTO message VALUES ('msg_2', 'ses_live', $now+1, '{"role":"assistant","finish":"stop","time":{"completed":1}}');""");
        var completed = (await openProvider.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == liveOpen.Id);
        Assert(completed.State == AgentState.Completed, "OpenCode assistant final response completes turn");
        var openRegistry = new AgentSessionRegistry(openClock);
        openRegistry.Replace([liveOpen]); openRegistry.Replace([completed]);
        Assert(openRegistry.GetAllAgents().Single().HasUnreadCompletion, "OpenCode completion uses existing registry notification");
        await Execute("""UPDATE message SET data = '{"role":"assistant","finish":"tool-calls"}' WHERE id='msg_2';""");
        Assert((await openProvider.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == liveOpen.Id).State == AgentState.Working, "OpenCode tool call is not completion");
        await Execute("""
            CREATE TABLE part(id TEXT PRIMARY KEY, session_id TEXT, message_id TEXT, data TEXT);
            INSERT INTO part VALUES ('question', 'ses_live', 'msg_2', '{"type":"tool","tool":"question","state":{"status":"running"}}'),
                ('bad-part', 'ses_live', 'msg_2', '{broken');
            """);
        Assert((await openProvider.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == liveOpen.Id).State == AgentState.WaitingForInput,
            "OpenCode running question waits for input despite malformed sibling part");
        foreach (var status in new[] { "completed", "error", "pending" })
        {
            await Execute($"UPDATE part SET data = '{{\"type\":\"tool\",\"tool\":\"question\",\"state\":{{\"status\":\"{status}\"}}}}' WHERE id='question';");
            Assert((await openProvider.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == liveOpen.Id).State == AgentState.Working,
                "OpenCode answered, cancelled or queued question is not an input wait");
        }
        await Execute("""UPDATE part SET data = '{"type":"tool","tool":"bash","state":{"status":"running"}}' WHERE id='question';""");
        Assert((await openProvider.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == liveOpen.Id).State == AgentState.Working,
            "OpenCode running command does not imply permission wait");
        await Execute("""UPDATE part SET data = '{"type":"tool","tool":"question","state":{"status":"running"}}', message_id='msg_1' WHERE id='question';""");
        Assert((await openProvider.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == liveOpen.Id).State == AgentState.Working,
            "OpenCode question from older message does not revive input wait");
        await Execute("""UPDATE part SET message_id='msg_2' WHERE id='question';""");
        await Execute("""UPDATE message SET data = '{"error":{"name":"MessageAbortedError"}}' WHERE id='msg_2';""");
        Assert((await openProvider.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == liveOpen.Id).State == AgentState.Stopped, "OpenCode abort stops turn");
        await Execute("""UPDATE message SET data = '{"error":{"name":"APIError"}}' WHERE id='msg_2';""");
        Assert((await openProvider.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == liveOpen.Id).State == AgentState.Error, "OpenCode API error state");
        await Execute("""UPDATE message SET data = '{"role":"user"}' WHERE id='msg_2';""");
        openClock.Now = openClock.Now.AddMinutes(3);
        Assert((await openProvider.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == liveOpen.Id).State == AgentState.Idle, "OpenCode stale unfinished turn is not working forever");
        await Execute("""
            CREATE TABLE session_v2 AS SELECT * FROM session WHERE id='ses_live';
            UPDATE session_v2 SET title='V2 conversation';
            """);
        var v2 = (await openProvider.DiscoverAsync(CancellationToken.None)).Single();
        Assert(v2.SessionTitle == "V2 conversation" && v2.State == AgentState.Idle, "OpenCode prefers V2 and does not interpret legacy messages as V2 state");
        // OpenCode v2.0.30 keeps the turn in session_message; the session row alone cannot show progress.
        await Execute("""
            CREATE TABLE session_message(id TEXT PRIMARY KEY, session_id TEXT, type TEXT, seq INTEGER, time_created INTEGER, time_updated INTEGER, data TEXT);
            UPDATE session_v2 SET time_updated=$now;
            INSERT INTO session_message VALUES ('msg_v2', 'ses_live', 'assistant', 1, $now, $now,
                '{"content":[{"type":"tool","name":"shell","state":{"status":"running"}}]}');
            """);
        Assert((await openProvider.DiscoverAsync(CancellationToken.None)).Single().State == AgentState.Working,
            "OpenCode V2 running turn is working");
        await Execute("""
            UPDATE session_message SET data='{"content":[{"type":"tool","name":"question","state":{"status":"running"}}]}' WHERE id='msg_v2';
            """);
        Assert((await openProvider.DiscoverAsync(CancellationToken.None)).Single().State == AgentState.WaitingForInput,
            "OpenCode V2 running question waits for input");
        await Execute("""
            UPDATE session_message SET data='{"content":[{"type":"tool","name":"shell","state":{"status":"completed"}}],"finish":"stop"}' WHERE id='msg_v2';
            """);
        Assert((await openProvider.DiscoverAsync(CancellationToken.None)).Single().State == AgentState.Completed,
            "OpenCode V2 final response completes turn");
        await Execute("""
            UPDATE session_message SET data='{"content":[{"type":"tool","name":"shell","state":{"status":"completed"}}]}' WHERE id='msg_v2';
            INSERT INTO session_message VALUES ('msg_v2_idle', 'ses_live', 'idle', 2, $now, $now, '{"outcome":"succeeded"}');
            """);
        Assert((await openProvider.DiscoverAsync(CancellationToken.None)).Single().State == AgentState.Completed,
            "OpenCode V2 idle message completes turn");
        await Execute("""UPDATE session_message SET data='{"outcome":"interrupted"}' WHERE id='msg_v2_idle';""");
        Assert((await openProvider.DiscoverAsync(CancellationToken.None)).Single().State == AgentState.Stopped,
            "OpenCode V2 interrupted turn stops");
        await Execute("""UPDATE session_message SET data='{"outcome":"failed"}' WHERE id='msg_v2_idle';""");
        Assert((await openProvider.DiscoverAsync(CancellationToken.None)).Single().State == AgentState.Error,
            "OpenCode V2 failed turn is an error");
        await Execute("""UPDATE session_message SET data='{"error":{"name":"MessageAbortedError"}}', type='assistant' WHERE id='msg_v2_idle';""");
        Assert((await openProvider.DiscoverAsync(CancellationToken.None)).Single().State == AgentState.Stopped,
            "OpenCode V2 aborted assistant message stops turn");
        await Execute("""UPDATE session_message SET data='{broken' WHERE id='msg_v2_idle';""");
        Assert((await openProvider.DiscoverAsync(CancellationToken.None)).Single().State == AgentState.Working,
            "malformed OpenCode V2 message is isolated");
        // 실행 중인 도구가 있으면 오래 걸려도 작업 중이다. 그 밖의 미완료 턴은 멈춘 것으로 본다
        await Execute("""UPDATE session_message SET data='{"content":[{"type":"tool","name":"shell","state":{"status":"running"}}]}' WHERE id='msg_v2_idle';""");
        openClock.Now = openClock.Now.AddMinutes(10);
        Assert((await openProvider.DiscoverAsync(CancellationToken.None)).Single().State == AgentState.Working,
            "OpenCode V2 long running tool stays working");
        await Execute("""UPDATE session_message SET data='{"content":[{"type":"text","text":"hi"}]}' WHERE id='msg_v2_idle';""");
        Assert((await openProvider.DiscoverAsync(CancellationToken.None)).Single().State == AgentState.Idle,
            "OpenCode V2 stale unfinished turn is not working forever");
        Assert(new AgentHud.AutoResumer(openHome, openHome).CreateStartInfo(v2 with { Id = "opencode:" + Guid.NewGuid(), ProjectPath = openHome }) is null,
            "OpenCode never uses the Codex resume command");
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        try { await openProvider.DiscoverAsync(cancelled.Token); Assert(false, "OpenCode cancellation throws"); }
        catch (OperationCanceledException) { }
        openClock.Now = openClock.Now.AddHours(2);
        Assert((await openProvider.DiscoverAsync(CancellationToken.None)).Count == 0, "OpenCode sessions age out using injected clock");
    }
}
finally { if (Directory.Exists(openHome)) Directory.Delete(openHome, true); }

// OpenCode Go response fixtures contain no real account data.
var goFetched = new DateTime(2026, 10, 16, 0, 0, 0, DateTimeKind.Utc);
string GoMeter(string used, string limit = "100") => "{\"limitMicroCents\":\"" + limit + "\",\"usedMicroCents\":\"" + used + "\",\"resetsAt\":\"2026-10-17T09:00:00+09:00\"}";
string GoResponse(string five, string week, string month) => "{\"product\":\"go-plus\",\"access\":{\"meters\":{\"fiveHour\":" + five + ",\"week\":" + week + ",\"month\":" + month + "}}}";
var goJson = GoResponse(GoMeter("25"), GoMeter("50"), GoMeter("150"));
var goUsage = AgentHud.OpenCodeGoUsage.Parse(goJson, goFetched);
Assert(goUsage.FiveHour.UsedPercent == 25 && goUsage.Week.UsedPercent == 50 && goUsage.Month.UsedPercent == 100,
    "Go maps all three meters and clamps exhausted allowance");
Assert(goUsage.FiveHour.ResetsAt == new DateTime(2026, 10, 17, 0, 0, 0, DateTimeKind.Utc)
    && goUsage.FetchedAt == goFetched, "Go preserves fetched time and converts offset resets to UTC");
Assert(goUsage.FiveHour.PercentAt(goUsage.FiveHour.ResetsAt) == 0, "Go allowance resets at server time");
var previousCulture = System.Globalization.CultureInfo.CurrentCulture;
try
{
    System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("fr-FR");
    var fractional = AgentHud.OpenCodeGoUsage.Parse(GoResponse(GoMeter("1.5", "10"), GoMeter("0"), GoMeter("1")), goFetched);
    Assert(fractional.FiveHour.UsedPercent == 15 && fractional.Week.UsedPercent == 0, "Go currency amounts use invariant culture");
}
finally { System.Globalization.CultureInfo.CurrentCulture = previousCulture; }
foreach (var invalid in new[]
{
    goJson.Replace("go-plus", "zen"), "{}", "{broken",
    GoResponse(GoMeter("1", "0"), GoMeter("1"), GoMeter("1")),
    GoResponse(GoMeter("-1"), GoMeter("1"), GoMeter("1")),
    GoResponse(GoMeter("NaN"), GoMeter("1"), GoMeter("1")),
    goJson.Replace("2026-10-17T09:00:00+09:00", "not-a-date")
})
{
    var rejected = false;
    try { AgentHud.OpenCodeGoUsage.Parse(invalid, goFetched); }
    catch (Exception e) when (e is FormatException or System.Text.Json.JsonException or KeyNotFoundException or InvalidOperationException) { rejected = true; }
    Assert(rejected, "Go rejects invalid or unsupported response instead of showing a false allowance");
}

// Cursor discovery uses an isolated SQLite fixture, never the user's Cursor database.
var cursorAppData = Path.Combine(Path.GetTempPath(), "agenthud-cursor-" + Guid.NewGuid());
try
{
    var cursorClock = new TestTimeProvider();
    var cursorProvider = new CursorProvider(cursorAppData, cursorClock);
    Assert((await cursorProvider.DiscoverAsync(CancellationToken.None)).Count == 0, "missing Cursor database is empty");
    var cursorRoot = Path.Combine(cursorAppData, "Cursor", "User", "globalStorage");
    Directory.CreateDirectory(cursorRoot);
    using (var db = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
        { DataSource = Path.Combine(cursorRoot, "state.vscdb"), Pooling = false }.ToString()))
    {
        await db.OpenAsync();
        async Task Exec(string sql, params (string Name, object Value)[] args)
        {
            using var cmd = db.CreateCommand(); cmd.CommandText = sql;
            foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value);
            await cmd.ExecuteNonQueryAsync();
        }
        var now = cursorClock.Now.ToUnixTimeMilliseconds();
        var liveId = Guid.NewGuid().ToString();
        var doneId = Guid.NewGuid().ToString();
        var draftId = Guid.NewGuid().ToString();
        string Head(string id, string name, bool draft = false) =>
            $"{{\"composerId\":\"{id}\",\"name\":\"{name}\",\"isDraft\":{(draft ? "true" : "false")},\"workspaceIdentifier\":{{\"id\":\"ws\",\"uri\":{{\"fsPath\":\"C:\\\\repo\"}}}}}}";
        string Data(string status) => $"{{\"status\":\"{status}\",\"generatingBubbleIds\":[],\"isContinuationInProgress\":false}}";
        await Exec("PRAGMA journal_mode=WAL;");
        await Exec("""
            CREATE TABLE composerHeaders(composerId TEXT PRIMARY KEY, workspaceId TEXT, createdAt INTEGER, lastUpdatedAt INTEGER, isArchived INTEGER, isSubagent INTEGER, value TEXT);
            CREATE TABLE cursorDiskKV(key TEXT PRIMARY KEY, value TEXT);
            """);
        await Exec("INSERT INTO composerHeaders VALUES ($id,'ws',$now,$now,0,0,$value)", ("$id", liveId), ("$now", now), ("$value", Head(liveId, "Live chat")));
        await Exec("INSERT INTO composerHeaders VALUES ($id,'ws',$now,$now,0,0,$value)", ("$id", doneId), ("$now", now), ("$value", Head(doneId, "Done chat")));
        await Exec("INSERT INTO composerHeaders VALUES ($id,'ws',$now,$now,0,0,$value)", ("$id", draftId), ("$now", now), ("$value", Head(draftId, "Draft", true)));
        await Exec("INSERT INTO composerHeaders VALUES ('empty-state-draft','ws',$now,$now,0,0,'{}')", ("$now", now));
        await Exec("INSERT INTO composerHeaders VALUES ('old','ws',$t,$t,0,0,$value)", ("$t", now - 7_200_000), ("$value", Head("old", "Old")));
        await Exec("INSERT INTO cursorDiskKV VALUES ($key,$value)", ("$key", "composerData:" + liveId), ("$value", Data("generating")));
        await Exec("INSERT INTO cursorDiskKV VALUES ($key,$value)", ("$key", "composerData:" + doneId), ("$value", Data("completed")));
        var found = await cursorProvider.DiscoverAsync(CancellationToken.None);
        Assert(found.Count == 2, "Cursor excludes drafts, empty-state and stale composers");
        var live = found.Single(x => x.Id == "cursor:" + liveId);
        Assert(live.AgentType == AgentType.Cursor && live.DisplayName == "Cursor" && live.State == AgentState.Working
            && live.SessionTitle == "Live chat" && live.WorktreePath == @"C:\repo", "Cursor maps identity, title, project and generating state");
        Assert(found.Single(x => x.Id == "cursor:" + doneId).State == AgentState.Completed, "Cursor completed status maps");
        Assert(new AgentHud.AutoResumer(cursorAppData, cursorAppData).CreateStartInfo(live) is null, "Cursor never uses the Claude/Codex resume command");
        using var genDoc = System.Text.Json.JsonDocument.Parse("""{"status":"none","generatingBubbleIds":["b1"],"hasBlockingPendingActions":false}""");
        Assert(CursorProvider.MapState(genDoc.RootElement, cursorClock.Now.UtcDateTime) == AgentState.Working, "Cursor generatingBubbleIds is working");
        using var blockDoc = System.Text.Json.JsonDocument.Parse("""{"status":"none","hasBlockingPendingActions":true}""");
        Assert(CursorProvider.MapState(blockDoc.RootElement, cursorClock.Now.UtcDateTime) == AgentState.WaitingForApproval, "Cursor blocking actions wait for approval");
        using var unfinishedDoc = System.Text.Json.JsonDocument.Parse($"{{\"status\":\"aborted\",\"unfinishedRunAt\":{cursorClock.Now.ToUnixTimeMilliseconds()}}}");
        Assert(CursorProvider.MapState(unfinishedDoc.RootElement, cursorClock.Now.UtcDateTime) == AgentState.Working, "Cursor aborted+unfinishedRunAt stays working");
        cursorClock.Now = cursorClock.Now.AddHours(2);
        Assert((await cursorProvider.DiscoverAsync(CancellationToken.None)).Count == 0, "Cursor sessions age out using injected clock");
    }
}
finally { if (Directory.Exists(cursorAppData)) Directory.Delete(cursorAppData, true); }

// Cursor usage fixtures contain no real account data.
{
    var fetched = new DateTime(2026, 10, 16, 0, 0, 0, DateTimeKind.Utc);
    var json = """{"billingCycleEnd":"1785957659000","planUsage":{"autoPercentUsed":3.9,"apiPercentUsed":2.6,"totalPercentUsed":3.7,"includedSpend":1288,"totalSpend":1288,"limit":2000}}""";
    var usage = AgentHud.CursorUsage.Parse(json, fetched);
    Assert(usage.Auto!.UsedPercent == 3.9 && usage.Api!.UsedPercent == 2.6 && usage.Plan!.UsedPercent == 64.4, "Cursor Plan is includedSpend/limit, not totalPercentUsed");
    Assert(usage.Auto.ResetsAt == DateTimeOffset.FromUnixTimeMilliseconds(1785957659000).UtcDateTime && usage.FetchedAt == fetched, "Cursor reset is billingCycleEnd ms");
    var spendOnly = AgentHud.CursorUsage.Parse("""{"billingCycleEnd":1785957659000,"planUsage":{"totalSpend":500,"limit":1000}}""", fetched);
    Assert(spendOnly.Plan!.UsedPercent == 50 && spendOnly.Auto is null, "Cursor falls back to totalSpend/limit when includedSpend missing");
    var noSpend = AgentHud.CursorUsage.Parse("""{"billingCycleEnd":1785957659000,"planUsage":{"autoPercentUsed":10,"apiPercentUsed":1,"totalPercentUsed":9}}""", fetched);
    Assert(noSpend.Plan is null && noSpend.Auto!.UsedPercent == 10, "Cursor omits Plan when spend fields are absent");
    foreach (var invalid in new[] { "{}", "{broken", """{"planUsage":{}}""" })
    {
        var rejected = false;
        try { AgentHud.CursorUsage.Parse(invalid, fetched); }
        catch (Exception e) when (e is FormatException or System.Text.Json.JsonException or KeyNotFoundException) { rejected = true; }
        Assert(rejected, "Cursor rejects empty usage instead of inventing meters");
    }
}

// Antigravity discovery uses an isolated conversation_summaries.db fixture, never the user's ~/.gemini.
var agyHome = Path.Combine(Path.GetTempPath(), "agenthud-agy-" + Guid.NewGuid());
try
{
    var agyClock = new TestTimeProvider { Now = new DateTimeOffset(2026, 11, 30, 14, 0, 0, TimeSpan.Zero) };
    var agyAlive = true;
    var agyProvider = new AntigravityProvider(agyHome, agyClock, () => agyAlive);
    Assert((await agyProvider.DiscoverAsync(CancellationToken.None)).Count == 0, "missing Antigravity database is empty");
    var agyRoot = Path.Combine(agyHome, ".gemini", "antigravity-cli");
    Directory.CreateDirectory(agyRoot);
    using (var db = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
        { DataSource = Path.Combine(agyRoot, "conversation_summaries.db"), Pooling = false }.ToString()))
    {
        await db.OpenAsync();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE conversation_summaries (conversation_id text, title text NOT NULL DEFAULT "", preview text NOT NULL DEFAULT "", step_count integer NOT NULL DEFAULT 0,
              last_modified_time datetime NOT NULL, workspace_uris text NOT NULL, status text NOT NULL DEFAULT "", parent_conversation_id text NOT NULL DEFAULT "",
              not_fully_idle numeric NOT NULL DEFAULT false, killed numeric NOT NULL DEFAULT false, last_user_input_time datetime NOT NULL, agent_name text NOT NULL DEFAULT "", PRIMARY KEY (conversation_id));
            INSERT INTO conversation_summaries (conversation_id, title, preview, step_count, last_modified_time, workspace_uris, status, parent_conversation_id, not_fully_idle, killed, last_user_input_time) VALUES
              ('run', '', 'Make a texture' || char(10) || 'details', 6, '2026-11-30 13:59:00.1+00:00', '["file:///C:/work/%EB%AC%B8%EC%84%9C"]', 'CASCADE_RUN_STATUS_RUNNING', '', 0, 0, '2026-11-30 13:58:00+00:00'),
              ('sub', '', '', 3, '2026-11-30 13:59:30+00:00', '["file:///C:/work/a"]', 'CASCADE_RUN_STATUS_IDLE', 'done', 0, 0, '0001-01-01 00:00:00+00:00'),
              ('done', 'Apple icon', 'x', 4, '2026-11-30 13:50:00+00:00', '["file:///C:/work/a"]', 'CASCADE_RUN_STATUS_IDLE', '', 1, 0, '2026-11-30 13:49:00+00:00'),
              ('dead', '', 'k', 2, '2026-11-30 13:40:00+00:00', '["file:///C:/work/a"]', 'CASCADE_RUN_STATUS_IDLE', '', 0, 1, '2026-11-30 13:40:00+00:00'),
              ('old', 'Old', '', 2, '2026-11-30 10:00:00+00:00', '["file:///C:/work/a"]', 'CASCADE_RUN_STATUS_IDLE', '', 0, 0, '2026-11-30 10:00:00+00:00'),
              ('fresh', 'Just done', '', 2, '2026-11-30 13:59:10+00:00', '["file:///C:/work/a"]', 'CASCADE_RUN_STATUS_IDLE', '', 0, 0, '2026-11-30 13:59:00+00:00'),
              ('earlier', 'Done before', '', 2, '2026-11-30 13:30:00+00:00', '["file:///C:/work/a"]', 'CASCADE_RUN_STATUS_IDLE', '', 0, 0, '2026-11-30 13:29:00+00:00'),
              ('nowhere', 'No ws', '', 2, '2026-11-30 13:59:00+00:00', '[]', 'CASCADE_RUN_STATUS_IDLE', '', 0, 0, '2026-11-30 13:59:00+00:00');
            UPDATE conversation_summaries SET agent_name = 'image-generator' WHERE conversation_id = 'sub';
            """;
        await cmd.ExecuteNonQueryAsync();
    }
    var agySessions = (await agyProvider.DiscoverAsync(CancellationToken.None)).ToDictionary(x => x.Id[12..]);
    Assert(agySessions.Keys.Order().SequenceEqual(["dead", "done", "earlier", "fresh", "run"]), "Antigravity skips old, workspace-less and subagent conversations");
    var agyRun = agySessions["run"];
    Assert(agyRun.AgentType == AgentType.Antigravity && agyRun.State == AgentState.Working && agyRun.WorktreePath == @"C:\work\문서"
        && agyRun.SessionTitle == "Make a texture" && agyRun.StartedAt == new DateTime(2026, 11, 30, 13, 58, 0, DateTimeKind.Utc), "Antigravity maps running status, decoded workspace and preview title");
    Assert(agySessions["done"].State == AgentState.Monitoring && agySessions["done"].IsActive && agySessions["done"].SessionTitle == "Apple icon", "Antigravity not_fully_idle (subagent running) shows as Monitoring");
    Assert(agySessions["fresh"].State == AgentState.Completed && agySessions["earlier"].State == AgentState.Idle, "Antigravity marks only recently finished conversations completed");
    Assert(agySessions["dead"].State == AgentState.Stopped, "Antigravity killed conversation is stopped");
    // headless `agy -p`: 요약 행이 아직 없는 대화는 열린 대화 DB(-wal)로 찾는다
    var agyConversations = Path.Combine(agyRoot, "conversations");
    Directory.CreateDirectory(agyConversations);
    var workspaceUri = System.Text.Encoding.UTF8.GetBytes("file:///C:/work/headless");
    var gitUri = System.Text.Encoding.UTF8.GetBytes("file:///C:/work");
    byte[] inner = [0x0a, (byte)workspaceUri.Length, .. workspaceUri, 0x12, (byte)gitUri.Length, .. gitUri];
    byte[] metadata = [0x0a, (byte)inner.Length, .. inner, 0x12, 0x01, 0x00];
    Assert(AntigravityProvider.WorkspaceFromMetadata(metadata) == @"C:\work\headless" && AntigravityProvider.WorkspaceFromMetadata([0x0a, 0x05, 0x0a]) is null, "Antigravity reads workspace URI from trajectory metadata protobuf");
    using (var live = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
        { DataSource = Path.Combine(agyConversations, "live.db"), Pooling = false }.ToString()))
    {
        await live.OpenAsync();
        using var cmd = live.CreateCommand();
        cmd.CommandText = "CREATE TABLE trajectory_metadata_blob (id text DEFAULT 'main', data blob, PRIMARY KEY (id)); INSERT INTO trajectory_metadata_blob (data) VALUES ($data);";
        cmd.Parameters.AddWithValue("$data", metadata);
        await cmd.ExecuteNonQueryAsync();
    }
    var liveTranscript = Path.Combine(agyRoot, "brain", "live", ".system_generated", "logs");
    Directory.CreateDirectory(liveTranscript);
    File.WriteAllText(Path.Combine(liveTranscript, "transcript.jsonl"), """{"type":"USER_INPUT","content":"<USER_REQUEST>\nMake a ground texture\nmore\n</USER_REQUEST>"}""" + "\n");
    void Wal(string id, DateTime at, int size = 32) { var p = Path.Combine(agyConversations, id + ".db-wal"); File.WriteAllBytes(p, new byte[size]); File.SetLastWriteTimeUtc(p, at); }
    Wal("live", agyClock.Now.UtcDateTime.AddSeconds(-5));
    // 실행 중인 서브에이전트: 요약 행은 없지만 부모 brain에 subagents/<id>.json이 있다
    var subagents = Path.Combine(agyRoot, "brain", "live", ".system_generated", "subagents");
    Directory.CreateDirectory(subagents);
    File.WriteAllText(Path.Combine(subagents, "livesub.json"), "{}");
    Wal("livesub", agyClock.Now.UtcDateTime.AddSeconds(-5));
    Wal("run",agyClock.Now.UtcDateTime.AddSeconds(-5), size: 0); // 빈 -wal은 읽기 전용 연결이 남긴 흔적
    Wal("crashed", agyClock.Now.UtcDateTime.AddHours(-2));
    Wal("dead", agyClock.Now.UtcDateTime.AddSeconds(-5)); // killed 행: 요약 뒤에 쓰였어도 중지 유지
    var withLive = (await agyProvider.DiscoverAsync(CancellationToken.None)).ToDictionary(x => x.Id[12..]);
    Assert(withLive.TryGetValue("live", out var liveSession) && liveSession.State == AgentState.Working && liveSession.IsActive
        && liveSession.WorktreePath == @"C:\work\headless" && liveSession.SessionTitle == "Make a ground texture", "Antigravity shows running headless conversation before its summary row exists");
    Assert(!withLive.ContainsKey("livesub"), "Antigravity hides a running subagent before its summary row exists");
    Assert(!withLive.ContainsKey("crashed") && withLive["dead"].State == AgentState.Stopped, "Antigravity ignores leftover WAL and keeps killed stopped");
    Assert(withLive["run"].LastActivityAt == new DateTime(2026, 11, 30, 13, 59, 0, 100, DateTimeKind.Utc), "Antigravity ignores empty WAL files");
    agyAlive = false;
    var noAgy = await agyProvider.DiscoverAsync(CancellationToken.None);
    Assert(noAgy.Single(x => x.Id == "antigravity:run").State == AgentState.Completed && noAgy.All(x => x.Id != "antigravity:live"), "Antigravity RUNNING or open WAL without an agy process is not working");
    // VS Code 확장(google.google-antigravity 1.13.0): ~/.gemini/antigravity, %3A 인코딩 드라이브 URI, presence/<id>.lock, 대화 URI, 양쪽 DB 중복 병합
    agyAlive = true;
    var vscRoot = Path.Combine(agyHome, ".gemini", "antigravity");
    Directory.CreateDirectory(vscRoot);
    using (var vdb = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
        { DataSource = Path.Combine(vscRoot, "conversation_summaries.db"), Pooling = false }.ToString()))
    {
        await vdb.OpenAsync();
        using var cmd = vdb.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE conversation_summaries (conversation_id text, title text NOT NULL DEFAULT "", preview text NOT NULL DEFAULT "", step_count integer NOT NULL DEFAULT 0,
              last_modified_time datetime NOT NULL, workspace_uris text NOT NULL, status text NOT NULL DEFAULT "", parent_conversation_id text NOT NULL DEFAULT "",
              not_fully_idle numeric NOT NULL DEFAULT false, killed numeric NOT NULL DEFAULT false, last_user_input_time datetime NOT NULL, agent_name text NOT NULL DEFAULT "", PRIMARY KEY (conversation_id));
            INSERT INTO conversation_summaries (conversation_id, title, preview, step_count, last_modified_time, workspace_uris, status, parent_conversation_id, not_fully_idle, killed, last_user_input_time) VALUES
              ('vsc', 'VS Code Chat', '', 4, '2026-11-30 13:45:00+00:00', '["file:///z%3A/Work/my%20doc%20%231"]', 'CASCADE_RUN_STATUS_IDLE', '', 0, 0, '2026-11-30 13:40:00+00:00'),
              ('earlier', 'Done before', '', 2, '2026-11-30 13:30:00+00:00', '["file:///C:/work/a"]', 'CASCADE_RUN_STATUS_IDLE', '', 0, 0, '2026-11-30 13:29:00+00:00'),
              ('run', 'Stale migrated copy', '', 1, '2026-11-30 13:30:00+00:00', '["file:///C:/work/a"]', 'CASCADE_RUN_STATUS_IDLE', '', 0, 0, '2026-11-30 13:29:00+00:00');
            """;
        await cmd.ExecuteNonQueryAsync();
    }
    var presenceDir = Path.Combine(vscRoot, "presence");
    Directory.CreateDirectory(presenceDir);
    var vscLockPath = Path.Combine(presenceDir, "vsc.lock");
    using (var heldLock = new FileStream(vscLockPath, FileMode.Create, FileAccess.ReadWrite, FileShare.ReadWrite))
    {
        var merged = (await agyProvider.DiscoverAsync(CancellationToken.None)).ToDictionary(x => x.Id[12..]);
        var vsc = merged["vsc"];
        Assert(vsc.WorktreePath == @"Z:\Work\my doc #1" && vsc.State == AgentState.Idle && vsc.IsActive, "Antigravity VS Code decodes %3A drive URI and marks presence-locked idle chat active");
        Assert(vsc.ConversationUri == "vscode://google.google-antigravity/open-conversation?cascadeId=vsc" && vsc.OpenHint == Loc.T("Session.OpenVsCodeConversation"), "Antigravity VS Code session supports conversation deep link");
        Assert(merged["fresh"].ConversationUri is null && merged["fresh"].OpenHint == Loc.T("Session.OpenVsCodeProject"), "Antigravity CLI-only session opens project folder only");
        Assert(merged["earlier"].ConversationUri == "vscode://google.google-antigravity/open-conversation?cascadeId=earlier", "Duplicate conversation prefers VS Code root on tie");
        Assert(merged["run"].State == AgentState.Working && merged["run"].SessionTitle == "Make a texture", "Duplicate conversation prefers active/working copy over stale migrated copy");
        // ask_question 대기(에스크 모드): 요약이 RUNNING/IDLE이어도 미완료 ask_question이면 WaitingForInput(노란색)
        var runTranscriptDir = Path.Combine(agyRoot, "brain", "run", ".system_generated", "logs");
        Directory.CreateDirectory(runTranscriptDir);
        var runTranscript = Path.Combine(runTranscriptDir, "transcript.jsonl");
        File.WriteAllText(runTranscript,
            """{"step_index":10,"type":"PLANNER_RESPONSE","status":"DONE","tool_calls":[{"name":"update_focus","args":{}},{"name":"ask_question","args":{"questions":"[]"}}]}""" + "\n"
            + """{"step_index":11,"type":"GENERIC","status":"DONE","content":"OK"}""" + "\n");
        var askRunning = (await agyProvider.DiscoverAsync(CancellationToken.None)).ToDictionary(x => x.Id[12..]);
        Assert(askRunning["run"].State == AgentState.WaitingForInput, "Antigravity pending ask_question overrides RUNNING as WaitingForInput");
        // 답변이 도착하면(step_index 12 GENERIC DONE) 다시 Working; 이후 GENERIC 본문에 "ask_question" 문자열이 나와도 오탐 없음
        File.AppendAllText(runTranscript,
            """{"step_index":12,"type":"GENERIC","status":"DONE","content":"A1: option1"}""" + "\n"
            + """{"step_index":13,"type":"GENERIC","status":"DONE","content":"read_file containing \"ask_question\""}""" + "\n");
        var askAnswered = (await agyProvider.DiscoverAsync(CancellationToken.None)).ToDictionary(x => x.Id[12..]);
        Assert(askAnswered["run"].State == AgentState.Working, "Antigravity answered ask_question restores Working and ignores quoted ask_question text");
        // 요약이 IDLE이어도 presence lock으로 열려 있고 미완료 ask_question이 있으면 WaitingForInput
        var vscTranscriptDir = Path.Combine(vscRoot, "brain", "vsc", ".system_generated", "logs");
        Directory.CreateDirectory(vscTranscriptDir);
        File.WriteAllText(Path.Combine(vscTranscriptDir, "transcript.jsonl"),
            """{"step_index":4,"type":"PLANNER_RESPONSE","status":"DONE","tool_calls":[{"name":"ask_question","args":{}}]}""" + "\n");
        Assert((await agyProvider.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == "antigravity:vsc").State == AgentState.WaitingForInput,
            "Antigravity presence-locked session with pending ask_question shows WaitingForInput");
        // 요약 행이 아직 없는 -wal 실행 중에도 ask_question 대기 감지
        File.AppendAllText(Path.Combine(liveTranscript, "transcript.jsonl"),
            """{"step_index":1,"type":"PLANNER_RESPONSE","status":"DONE","tool_calls":[{"name":"ask_question","args":{}}]}""" + "\n");
        Assert((await agyProvider.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == "antigravity:live").State == AgentState.WaitingForInput,
            "Antigravity live WAL session with pending ask_question shows WaitingForInput");
        agyAlive = false;
        var lockedNoAgy = (await agyProvider.DiscoverAsync(CancellationToken.None)).ToDictionary(x => x.Id[12..]);
        Assert(!lockedNoAgy["vsc"].IsActive && lockedNoAgy["vsc"].State == AgentState.Idle, "Antigravity presence lock and pending ask_question without an agy process are not active");
        agyAlive = true;
    }
    using (var vdb = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
        { DataSource = Path.Combine(vscRoot, "conversation_summaries.db"), Pooling = false }.ToString()))
    {
        await vdb.OpenAsync();
        using var cmd = vdb.CreateCommand();
        cmd.CommandText = """
            INSERT INTO conversation_summaries (conversation_id, title, preview, step_count, last_modified_time, workspace_uris, status, parent_conversation_id, not_fully_idle, killed, last_user_input_time) VALUES
              ('wait-user', 'Ask status', '', 2, '2026-11-30 13:59:00+00:00', '["file:///C:/work/a"]', 'CASCADE_RUN_STATUS_WAITING_FOR_USER', '', 0, 0, '2026-11-30 13:58:00+00:00'),
              ('wait-approve', 'Approval status', '', 2, '2026-11-30 13:59:00+00:00', '["file:///C:/work/a"]', 'CASCADE_RUN_STATUS_WAITING_FOR_APPROVAL', '', 0, 0, '2026-11-30 13:58:00+00:00');
            """;
        await cmd.ExecuteNonQueryAsync();
    }
    var unlocked = (await agyProvider.DiscoverAsync(CancellationToken.None)).ToDictionary(x => x.Id[12..]);
    Assert(!unlocked["vsc"].IsActive, "Antigravity VS Code session becomes inactive once presence lock is released");
    Assert(unlocked["wait-user"].State == AgentState.WaitingForInput && unlocked["wait-user"].IsActive, "Antigravity WAITING_FOR_USER status maps to WaitingForInput");
    Assert(unlocked["wait-approve"].State == AgentState.WaitingForApproval && unlocked["wait-approve"].IsActive, "Antigravity WAITING_FOR_APPROVAL status maps to WaitingForApproval");
    Assert(agyProvider.WatchRoots.Contains(vscRoot) && agyProvider.WatchRoots.Contains(agyRoot), "Antigravity watches both VS Code and CLI data roots");
}
finally { if (Directory.Exists(agyHome)) Directory.Delete(agyHome, true); }

// Antigravity `agy -p /usage --output-format json` fixture (shape verified 2026-11-30), no real account data.
{
    var fetched = new DateTime(2026, 11, 30, 14, 0, 0, DateTimeKind.Utc);
    var json = """{"status":"SUCCESS","command":{"name":"usage","data":{"groups":[{"name":"Gemini Models","buckets":[{"id":"gemini-weekly","window":"weekly","remaining_fraction":0.75,"reset_time":"2026-12-07T13:39:16Z"},{"id":"gemini-5h","window":"5h","remaining_fraction":0.5,"reset_time":"2026-11-30T18:39:16Z"}]},{"name":"Claude and GPT models","buckets":[{"window":"weekly","remaining_fraction":1,"reset_time":"1970-01-01T00:00:00Z"},{"window":"5h","remaining_fraction":1,"reset_time":"1970-01-01T00:00:00Z"}]}]}}}""";
    var agy = AgentHud.AntigravityUsage.Parse(json, fetched);
    var gemini = agy.Groups[0];
    Assert(agy.Groups.Count == 2 && gemini.Name == "Gemini Models" && gemini.FiveHour!.UsedPercent == 50 && gemini.Week!.UsedPercent == 25, "Antigravity used = 1 - remaining_fraction");
    Assert(gemini.FiveHour!.ResetsAt == new DateTime(2026, 11, 30, 18, 39, 16, DateTimeKind.Utc) && gemini.InUse, "Antigravity reset_time parses as UTC");
    Assert(!agy.Groups[1].InUse && agy.Groups[1].Week!.ResetsAt == DateTime.MaxValue && agy.Groups[1].Week!.UsedPercent == 0, "Antigravity epoch reset means unused group");
    foreach (var invalid in new[] { "{}", """{"command":{"data":{"groups":[]}}}""", """{"command":{"name":"usage","data":{"groups":[{"name":"x","buckets":[{"window":"5h"}]}]}}}""" })
    {
        var rejected = false;
        try { AgentHud.AntigravityUsage.Parse(invalid, fetched); }
        catch (Exception e) when (e is FormatException or System.Text.Json.JsonException) { rejected = true; }
        Assert(rejected, "Antigravity rejects output without usage buckets");
    }
    var usageStart = AgentHud.AntigravityUsage.CreateStartInfo(@"C:\bin\agy.exe", @"C:\work", @"C:\work\agy-usage.log");
    Assert(!usageStart.UseShellExecute && usageStart.CreateNoWindow && usageStart.RedirectStandardOutput && usageStart.RedirectStandardError, "Antigravity usage runs headless with redirected output");
    Assert(usageStart.Environment["AGY_CLI_DISABLE_AUTO_UPDATE"] == "true", "Antigravity usage disables agy background auto-updater so it never pops up a console window");
    Assert(usageStart.ArgumentList.SequenceEqual(["-p", "/usage", "--output-format", "json", "--print-timeout", "30s", "--log-file", @"C:\work\agy-usage.log"]), "Antigravity usage passes expected CLI arguments");
}

// Antigravity image quota from brain transcript generate_image calls (format verified 2026-11-30 / 2026-12-01).
{
    const string CallImg = """{"type":"PLANNER_RESPONSE","tool_calls":[{"name":"generate_image","args":{}}]}""";
    const string CallSearch = """{"type":"PLANNER_RESPONSE","tool_calls":[{"name":"search_web","args":{}},{"name":"read_file","args":{}}]}""";
    string Ok(string completedIso) => $$"""{"type":"GENERIC","status":"DONE","created_at":"{{completedIso}}","content":"Created At: {{completedIso}}\nCompleted At: {{completedIso}}\nGenerated image is saved at C:\\tmp\\img.png"}""";
    const string SearchResult = """{"type":"GENERIC","status":"DONE","created_at":"2026-11-30T22:45:00Z","content":"Created At: 2026-11-30T22:45:00Z\nCompleted At: 2026-11-30T22:45:04Z\nThe search for quota returned..."}""";
    const string ReadFileMentioningSaved = """{"type":"GENERIC","status":"DONE","created_at":"2026-11-30T22:46:00Z","content":"Showing lines 1-2\n1: Generated image is saved at C:\\tmp\\fake.png"}""";
    const string Full = """{"type":"GENERIC","status":"ERROR","created_at":"2026-11-30T22:59:59Z","error":"image generation quota exceeded, try again later: transport error (ResourceExhausted, HTTP 429): You have exhausted your capacity on this model. Your quota will reset after 4h43m7s.: RESOURCE_EXHAUSTED (code 429)","content":"Created At: 2026-11-30T22:59:59Z\nCompleted At: 2026-11-30T23:00:00Z\nEncountered error"}""";
    var lines = new[] { CallImg, Ok("2026-11-30T22:43:18Z"), CallSearch, SearchResult, ReadFileMentioningSaved, CallImg, Ok("2026-11-30T22:52:44Z"), CallImg, Ok("2026-11-30T22:59:49Z"), CallImg, Full };
    var events = AgentHud.AntigravityImageQuota.ParseTranscript(lines).ToList();
    var reset = new DateTime(2026, 11, 30, 23, 0, 0, DateTimeKind.Utc) + new TimeSpan(4, 43, 7);
    Assert(events.Count == 4 && events[3].ExhaustedUntilUtc == reset, "Antigravity image transcript counts only generate_image successes and 429 reset-after (ignores search_web/read_file)");
    var full = AgentHud.AntigravityImageQuota.FromEvents(events, new DateTime(2026, 11, 30, 23, 5, 0, DateTimeKind.Utc));
    Assert(full is { Exhausted: true, Cap: 3, Used: 3 } && full.ResetsAt == reset, "Antigravity image cap is learned from successes before the 429");
    Assert(AgentHud.AntigravityImageQuota.FromEvents(events, reset.AddMinutes(1)) is null, "Antigravity image quota hides after reset with no new images");
    var next = events.Append(new(reset.AddMinutes(10), null)).ToList();
    var fresh = AgentHud.AntigravityImageQuota.FromEvents(next, reset.AddMinutes(20));
    Assert(fresh is { Exhausted: false, Cap: 3, Used: 1 } && fresh.ResetsAt == reset.AddMinutes(10) + TimeSpan.FromHours(5), "Antigravity image window restarts at first image after reset and keeps the learned cap");
    var noCap = AgentHud.AntigravityImageQuota.FromEvents(events.Take(2), new DateTime(2026, 11, 30, 23, 0, 0, DateTimeKind.Utc));
    Assert(noCap is { Cap: null, Used: 2, Exhausted: false }, "Antigravity image count without a learned cap");
    // 여러 brain 디렉터리(VS Code + CLI) 합산 스캔 + 동일 대화 ID 중복 제외
    var brain1 = Path.Combine(Path.GetTempPath(), "agenthud-brain1-" + Guid.NewGuid());
    var brain2 = Path.Combine(Path.GetTempPath(), "agenthud-brain2-" + Guid.NewGuid());
    try
    {
        var nowIso = DateTime.UtcNow.AddMinutes(-5).ToString("yyyy-MM-ddTHH:mm:ssZ");
        void WriteTr(string root, string cid, string body)
        {
            var dir = Path.Combine(root, cid, ".system_generated", "logs");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "transcript.jsonl"), body);
        }
        WriteTr(brain1, "c1", CallImg + "\n" + Ok(nowIso) + "\n");
        WriteTr(brain2, "c1", CallImg + "\n" + Ok(nowIso) + "\n"); // 중복 대화 ID는 한 번만 집계
        WriteTr(brain2, "c2", CallImg + "\n" + Ok(nowIso) + "\n");
        WriteTr(brain1, "c3", CallSearch + "\n" + SearchResult + "\n"); // search_web은 이미지로 집계하지 않음
        var combined = AgentHud.AntigravityImageQuota.Scan([brain1, brain2], DateTime.UtcNow);
        Assert(combined is { Used: 2, Exhausted: false }, "Antigravity image quota scans both VS Code and CLI brain transcripts and deduplicates conversations");
    }
    finally
    {
        if (Directory.Exists(brain1)) Directory.Delete(brain1, true);
        if (Directory.Exists(brain2)) Directory.Delete(brain2, true);
    }
}

// Claude limit fixtures contain no real account data.
{
    var now = new DateTime(2026, 10, 18, 12, 0, 0, DateTimeKind.Utc);
    string StatusJson(double five, DateTime fiveReset, double seven, DateTime sevenReset) =>
        $"{{\"rate_limits\":{{\"five_hour\":{{\"used_percentage\":{five},\"resets_at\":{new DateTimeOffset(fiveReset).ToUnixTimeSeconds()}}}," +
        $"\"seven_day\":{{\"used_percentage\":{seven},\"resets_at\":{new DateTimeOffset(sevenReset).ToUnixTimeSeconds()}}}}}}}";
    AgentHud.ClaudeLimitSnapshot StatusLineAt(DateTime age, double five = 40, double seven = 20, DateTime? fiveReset = null, DateTime? sevenReset = null) =>
        AgentHud.ClaudeLimitSnapshot.ParseStatusLine(StatusJson(five, fiveReset ?? now.AddHours(2), seven, sevenReset ?? now.AddDays(3)), age);
    AgentHud.ClaudeLimitSnapshot ApiAt(DateTime age, double five = 40, double seven = 20) =>
        new(AgentHud.ClaudeLimitSource.UsageApi, new LimitWindow(five, now.AddHours(2)), new LimitWindow(seven, now.AddDays(3)), age);

    var parsed = AgentHud.ClaudeLimitSnapshot.ParseStatusLine(StatusJson(40, now.AddHours(2), 20, now.AddDays(3)), now);
    Assert(parsed.FiveHour is { UsedPercent: 40 } && parsed.FiveHour.ResetsAt == now.AddHours(2).ToUniversalTime()
        && parsed.SevenDay is { UsedPercent: 20 }, "ParseStatusLine maps both windows in UTC");

    Assert(AgentHud.ClaudeLimitSnapshot.ParseStatusLine("{broken", now) == AgentHud.ClaudeLimitSnapshot.None, "ParseStatusLine rejects malformed JSON");
    Assert(AgentHud.ClaudeLimitSnapshot.ParseStatusLine("{}", now) == AgentHud.ClaudeLimitSnapshot.None, "ParseStatusLine rejects JSON without rate_limits");
    var missingReset = AgentHud.ClaudeLimitSnapshot.ParseStatusLine("{\"rate_limits\":{\"five_hour\":{\"used_percentage\":40},\"seven_day\":{\"used_percentage\":20,\"resets_at\":" + new DateTimeOffset(now.AddDays(3)).ToUnixTimeSeconds() + "}}}", now);
    Assert(missingReset.FiveHour is null && missingReset.SevenDay is not null, "ParseStatusLine never reports a false 0% for a window missing resets_at");

    var fresh = ClaudeLimitPolicy.Pick(StatusLineAt(now), AgentHud.ClaudeLimitSnapshot.None, now, null);
    Assert(fresh.Source == AgentHud.ClaudeLimitSource.StatusLine && !fresh.FiveHourStale && !fresh.SevenDayStale, "Fresh statusLine with no API picks StatusLine without stale flags");

    var apiFresher = ClaudeLimitPolicy.Pick(StatusLineAt(now.AddHours(-3)), ApiAt(now.AddMinutes(-10)), now, null);
    Assert(apiFresher.Source == AgentHud.ClaudeLimitSource.UsageApi, "Fresher non-stale API beats an older statusLine");

    var statusLineFresher = ClaudeLimitPolicy.Pick(StatusLineAt(now.AddMinutes(-10)), ApiAt(now.AddHours(-3)), now, null);
    Assert(statusLineFresher.Source == AgentHud.ClaudeLimitSource.StatusLine, "A stale API falls back to the fresher statusLine");

    var tie = ClaudeLimitPolicy.Pick(StatusLineAt(now), ApiAt(now), now, null);
    Assert(tie.Source == AgentHud.ClaudeLimitSource.StatusLine, "Equal UpdatedAt ties in favor of the official statusLine");

    var apiEmpty = ClaudeLimitPolicy.Pick(StatusLineAt(now), AgentHud.ClaudeLimitSnapshot.None, now, null);
    Assert(apiEmpty.Source == AgentHud.ClaudeLimitSource.StatusLine && apiEmpty.FiveHour is not null && apiEmpty.SevenDay is not null,
        "An empty/failed API does not hide the Claude rows when statusLine has data");

    var oldNoActivity = ClaudeLimitPolicy.Pick(StatusLineAt(now.AddHours(-13)), AgentHud.ClaudeLimitSnapshot.None, now, null);
    Assert(oldNoActivity.FiveHourStale && oldNoActivity.SevenDayStale && oldNoActivity.FiveHour is not null && oldNoActivity.SevenDay is not null,
        "A statusLine over 12h old is stale but still shows the last known numbers");

    var vsCodeCase = ClaudeLimitPolicy.Pick(StatusLineAt(now.AddDays(-2)), AgentHud.ClaudeLimitSnapshot.None, now, now.AddMinutes(-1));
    Assert(vsCodeCase.FiveHourStale, "Claude activity newer than the statusLine snapshot marks it stale (VS Code extension case)");

    var normalTerminalUse = ClaudeLimitPolicy.Pick(StatusLineAt(now.AddMinutes(-5)), AgentHud.ClaudeLimitSnapshot.None, now, now.AddMinutes(-3));
    Assert(!normalTerminalUse.FiveHourStale, "Activity within the grace window of a fresh statusLine snapshot is not stale");

    var perWindow = ClaudeLimitPolicy.Pick(StatusLineAt(now, fiveReset: now.AddMinutes(-1), sevenReset: now.AddDays(4)), AgentHud.ClaudeLimitSnapshot.None, now, null);
    Assert(perWindow.FiveHourStale && !perWindow.SevenDayStale, "A window whose resets_at has passed is stale independently of the other window");

    var apiOld = ClaudeLimitPolicy.Pick(AgentHud.ClaudeLimitSnapshot.None, ApiAt(now.AddMinutes(-45)), now, now.AddMinutes(-1));
    Assert(apiOld.FiveHourStale, "API values older than 30 minutes are stale");

    var apiFreshWithActivity = ClaudeLimitPolicy.Pick(AgentHud.ClaudeLimitSnapshot.None, ApiAt(now.AddMinutes(-5)), now, now.AddSeconds(-1));
    Assert(!apiFreshWithActivity.FiveHourStale, "The activity rule only applies to statusLine, not the API source");

    var apiJson = "{\"five_hour\":{\"utilization\":12,\"resets_at\":\"2026-10-18T14:00:00+00:00\"},\"seven_day\":{\"utilization\":30,\"resets_at\":\"2026-10-21T12:00:00+00:00\"}," +
        "\"seven_day_opus\":null,\"seven_day_fable\":{\"utilization\":55,\"resets_at\":\"2026-10-21T12:00:00+00:00\"}}";
    var apiParsed = AgentHud.ClaudeLimitSnapshot.ParseUsageApi(apiJson, now);
    Assert(apiParsed.Source == AgentHud.ClaudeLimitSource.UsageApi && apiParsed.FiveHour is { UsedPercent: 12 } && apiParsed.SevenDay is { UsedPercent: 30 }
        && apiParsed.Fable is { UsedPercent: 55 } && apiParsed.Fable.ResetsAt == new DateTime(2026, 10, 21, 12, 0, 0, DateTimeKind.Utc), "ParseUsageApi reads five_hour, seven_day and seven_day_fable");
    var apiNoFable = AgentHud.ClaudeLimitSnapshot.ParseUsageApi("{\"five_hour\":{\"utilization\":12,\"resets_at\":null},\"seven_day\":null,\"seven_day_fable\":null}", now);
    var includedFable = AgentHud.ClaudeLimitSnapshot.ParseUsageApi(apiJson.Replace("seven_day_fable", "seven_day_overage_included"), now);
    Assert(includedFable.Fable is { UsedPercent: 55 } && includedFable.Fable.ResetsAt == apiParsed.Fable!.ResetsAt,
        "Fable recognizes the seven_day_overage_included bucket");
    var versionedFable = AgentHud.ClaudeLimitSnapshot.ParseUsageApi(apiJson.Replace("\"seven_day_fable\":", "\"seven_day_fable\":null,\"seven_day_fable_5\":"), now);
    Assert(versionedFable.Fable is { UsedPercent: 55 }, "A null legacy Fable bucket does not hide a populated versioned bucket");
    var scopedFable = AgentHud.ClaudeLimitSnapshot.ParseUsageApi("""
        {"five_hour":{"utilization":12},"seven_day_fable":null,"limits":[
          null,{"kind":1},{"kind":"weekly_scoped","percent":99,"scope":{"model":{"display_name":"Opus"}}},
          {"kind":"weekly_scoped","percent":65,"resets_at":"2026-10-21T12:00:00Z","scope":{"model":{"display_name":"Fable 5"}}}]}
        """, now);
    Assert(scopedFable.Fable is { UsedPercent: 65 } && scopedFable.Fable.ResetsAt == apiParsed.Fable!.ResetsAt,
        "Fable reads scoped weekly limits and skips unrelated or malformed entries");
    Assert(apiNoFable.FiveHour is { UsedPercent: 12 } && apiNoFable.FiveHour.ResetsAt == DateTime.MaxValue && apiNoFable.Fable is null, "ParseUsageApi leaves Fable null when the window is absent or null");
    Assert(AgentHud.ClaudeLimitSnapshot.ParseUsageApi("{\"seven_day_fable_5\":{\"utilization\":7,\"resets_at\":null},\"seven_day\":{\"utilization\":1,\"resets_at\":null}}", now).Fable is { UsedPercent: 7 },
        "ParseUsageApi matches a versioned seven_day_*fable* key");
    Assert(AgentHud.ClaudeLimitSnapshot.ParseUsageApi("{\"seven_day_fable\":{\"utilization\":7}}", now) == AgentHud.ClaudeLimitSnapshot.None, "ParseUsageApi needs the account-wide windows");
    var fableFromApi = ClaudeLimitPolicy.Pick(StatusLineAt(now), apiParsed with { UpdatedAt = now.AddMinutes(-5) }, now, null);
    Assert(fableFromApi.Source == AgentHud.ClaudeLimitSource.StatusLine && fableFromApi.Fable is { UsedPercent: 55 } && !fableFromApi.FableStale,
        "Fable window comes from a fresh API snapshot even when the statusLine wins the main windows");
    var fableApiStale = ClaudeLimitPolicy.Pick(StatusLineAt(now), apiParsed with { UpdatedAt = now.AddHours(-1) }, now, null);
    Assert(fableApiStale.Fable is null, "A stale API snapshot does not supply the Fable window next to a fresh statusLine");
    Assert(ClaudeLimitPolicy.Pick(StatusLineAt(now), AgentHud.ClaudeLimitSnapshot.None, now, null).Fable is null, "No Fable row without a Fable window");

    var neither = ClaudeLimitPolicy.Pick(AgentHud.ClaudeLimitSnapshot.None, AgentHud.ClaudeLimitSnapshot.None, now, null);
    Assert(neither.Source == AgentHud.ClaudeLimitSource.None && neither.FiveHour is null && neither.SevenDay is null,
        "No data from either source falls back to None so the caller can use the token-budget estimate");
}

// Claude Code account identity + CLAUDE_CONFIG_DIR roots (no real credentials).
{
    var accountHome = Path.Combine(Path.GetTempPath(), "AgentHud-account-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(accountHome);
    try
    {
        var orgA = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa";
        var orgB = "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb";
        await File.WriteAllTextAsync(Path.Combine(accountHome, ".claude.json"),
            $"{{\"oauthAccount\":{{\"organizationUuid\":\"{orgA}\",\"emailAddress\":\"a@example.com\",\"displayName\":\"Alice\"}}}}");
        var identity = ClaudeAccountIdentity.Read(Path.Combine(accountHome, ".claude.json"));
        Assert(identity.OrganizationUuid == orgA && identity.Email == "a@example.com" && identity.Label == "a@example.com",
            "oauthAccount identity reads org + email without credentials");
        Assert(ClaudeAccountIdentity.Read(Path.Combine(accountHome, "missing.json")) == ClaudeAccountIdentity.None,
            "missing .claude.json is None");
        Assert(ClaudeAccountIdentity.Read(Path.Combine(accountHome, ".claude.json")) is { HasOrg: true },
            "HasOrg is true when organizationUuid parses");

        var work = Path.Combine(accountHome, ".claude-work");
        Directory.CreateDirectory(Path.Combine(work, "sessions"));
        await File.WriteAllTextAsync(Path.Combine(work, ".claude.json"),
            $"{{\"oauthAccount\":{{\"organizationUuid\":\"{orgB}\",\"emailAddress\":\"b@example.com\"}}}}");
        var roots = ClaudeConfigRoot.Discover(accountHome);
        Assert(roots.Any(x => x.IsDefault) && roots.Any(x => !x.IsDefault && x.ConfigDir.Equals(Path.GetFullPath(work), StringComparison.OrdinalIgnoreCase)),
            "Discover finds default ~/.claude and sibling .claude-work with sessions");
        Assert(roots.Single(x => !x.IsDefault).Identity.OrganizationUuid == orgB, "non-default root reads nested .claude.json");

        Directory.CreateDirectory(Path.Combine(accountHome, ".claude", "sessions"));
        var sessionId = Guid.NewGuid().ToString();
        await File.WriteAllTextAsync(Path.Combine(accountHome, ".claude", "sessions", "a.json"),
            System.Text.Json.JsonSerializer.Serialize(new { pid = Environment.ProcessId, sessionId, status = "busy" }));
        var workSession = Guid.NewGuid().ToString();
        await File.WriteAllTextAsync(Path.Combine(work, "sessions", "b.json"),
            System.Text.Json.JsonSerializer.Serialize(new { pid = Environment.ProcessId, sessionId = workSession, status = "busy" }));
        var found = await new ClaudeCodeProvider(accountHome).DiscoverAsync(CancellationToken.None);
        Assert(found.Count == 2, "sessions from default and CLAUDE_CONFIG_DIR-style roots are both discovered");
        Assert(found.Single(x => x.Id == "claude:" + sessionId).AccountOrgId == orgA
            && found.Single(x => x.Id == "claude:" + workSession).AccountOrgId == orgB,
            "each session is tagged with its config root organizationUuid");
        Assert(found.Single(x => x.Id == "claude:" + workSession).ClaudeConfigDir?.Equals(Path.GetFullPath(work), StringComparison.OrdinalIgnoreCase) == true,
            "each session carries its config root dir");

        // statusLine 연동: 루트마다 settings.json에 등록하고 출력 폴더를 분리
        var appData = Path.Combine(accountHome, "appdata");
        await File.WriteAllTextAsync(Path.Combine(work, "settings.json"), "{\"statusLine\":{\"type\":\"command\",\"command\":\"echo work\"}}");
        var links = new ClaudeLimitLinks(accountHome, appData);
        links.Link();
        Assert(links.IsLinked && links.Links.Count == 2 && links.Links.All(x => x.IsLinked), "Link registers statusLine in every config root");
        var workDir = ClaudeLimitLink.DataDirectoryFor(roots.Single(x => !x.IsDefault), appData);
        Assert(workDir != appData && File.ReadAllText(Path.Combine(workDir, "claude-statusline-inner.txt")) == "echo work",
            "non-default root gets its own output dir and chains its existing status line");
        var reset = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds();
        await File.WriteAllTextAsync(Path.Combine(workDir, "claude-limits.json"), $"{{\"rate_limits\":{{\"five_hour\":{{\"used_percentage\":42,\"resets_at\":{reset}}}}}}}");
        Assert(links.ReadSnapshot(work).FiveHour?.UsedPercent == 42 && !links.ReadSnapshot(null).HasData,
            "snapshot is read per config root, not mixed with the default account");
        Assert(!links.ReadSnapshot(Path.Combine(accountHome, ".claude-unknown")).HasData, "unknown root returns no snapshot");
        links.Unlink();
        Assert(!links.Links.Any(x => x.IsLinked) && File.ReadAllText(Path.Combine(work, "settings.json")).Contains("echo work"),
            "Unlink restores each root's previous status line");

        var linkTime = new TestTimeProvider();
        var lazy = new ClaudeLimitLinks(accountHome, appData, linkTime);
        lazy.Link();
        var late = Path.Combine(accountHome, ".claude-late");
        Directory.CreateDirectory(Path.Combine(late, "sessions"));
        lazy.Sync(true);
        Assert(lazy.Links.Count == 2, "Sync waits for its interval before rediscovering roots");
        linkTime.Now += TimeSpan.FromMinutes(2);
        lazy.Sync(true);
        Assert(lazy.Links.Count == 3 && lazy.Links.All(x => x.IsLinked), "Sync links a newly discovered root when linking is on");
        lazy.Unlink();
    }
    finally { try { Directory.Delete(accountHome, true); } catch (IOException) { } }
}
Console.WriteLine("All registry and discovery checks passed.");

if (args.Contains("--discover"))
{
    var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    var liveRegistry = new AgentSessionRegistry();
    foreach (var provider in new IAgentProvider[] { new ClaudeCodeProvider(home), new CodexProvider(home) })
    {
        var found = await provider.DiscoverAsync(CancellationToken.None);
        Console.WriteLine($"{provider.AgentType}: {found.Count} detected, {found.Count(x => x.IsActive)} active");
    }
    await using var discovery = new AgentDiscoveryService([new ClaudeCodeProvider(home), new CodexProvider(home)], liveRegistry);
    await discovery.RefreshAsync(CancellationToken.None);
    Console.WriteLine($"HUD registry: {liveRegistry.GetAllAgents().Count} sessions, {liveRegistry.GetActiveAgents().Count} active");
}
var releaseJson = """
{"tag_name":"v0.15.0","prerelease":false,"draft":false,"html_url":"https://github.com/garunnir/AgentHUD/releases/tag/v0.15.0","assets":[
 {"name":"AgentHud-v0.15.0-win-x64-self-contained.zip","browser_download_url":"https://example/sc.zip","digest":"sha256:ABC"},
 {"name":"AgentHud-v0.15.0-win-x64.zip","browser_download_url":"https://example/fd.zip","digest":"sha256:DEF"}]}
""";
var fdUpdate = UpdateChecker.Pick(releaseJson, new Version(0, 14, 1, 0), "-win-x64.zip");
Assert(fdUpdate is { AssetUrl: "https://example/fd.zip", Sha256: "def", Tag: "v0.15.0" }, "update picks framework-dependent zip, not self-contained");
Assert(UpdateChecker.Pick(releaseJson, new Version(0, 14, 1), "-win-x64-self-contained.zip")?.AssetUrl == "https://example/sc.zip", "update picks self-contained zip");
Assert(UpdateChecker.Pick(releaseJson, new Version(0, 15, 0, 0), "-win-x64.zip") is null, "same version (0.15.0 vs 0.15.0.0) is not an update");
Assert(UpdateChecker.Pick(releaseJson, new Version(0, 16, 0), "-win-x64.zip") is null, "older release is not an update");
Assert(UpdateChecker.Pick(releaseJson.Replace("\"prerelease\":false", "\"prerelease\":true"), new Version(0, 14, 1), "-win-x64.zip") is null, "prerelease is skipped");
Assert(UpdateChecker.Pick(releaseJson, new Version(0, 14, 1), "-macos-arm64.zip") is null, "missing asset is not an update");
Assert(UpdateChecker.ParseTag("v1.2.0-beta") is null && UpdateChecker.ParseTag("v0.10.0") > UpdateChecker.ParseTag("v0.9.3"), "tag parsing compares numerically and skips pre-release tags");
Assert(DiscordNotifier.IsValidWebhookUrl("https://discord.com/api/webhooks/123456789/abc-DEF_123") && DiscordNotifier.IsValidWebhookUrl("https://ptb.discord.com/api/webhooks/1/a")
    && !DiscordNotifier.IsValidWebhookUrl("http://discord.com/api/webhooks/1/a") && !DiscordNotifier.IsValidWebhookUrl("https://evil.example/api/webhooks/1/a")
    && !DiscordNotifier.IsValidWebhookUrl("https://discord.com.evil.example/api/webhooks/1/a") && !DiscordNotifier.IsValidWebhookUrl(null), "discord webhook url validation");
var discordSession = new AgentSession { Id = "claude:d", AgentType = AgentType.ClaudeCode, ProjectPath = Path.Combine(Path.GetTempPath(), "my_proj*") };
var discord = new DiscordNotifier { NotifyAsk = false };
Assert(discord.BuildLine(discordSession, AgentState.WaitingForInput) is null && discord.BuildLine(discordSession, AgentState.Working) is null, "discord skips disabled and non-notifying states");
Assert(discord.BuildLine(discordSession, AgentState.Completed) is { } doneLine && doneLine.Contains(@"my\_proj\*") && !doneLine.Contains(Path.GetTempPath()), "discord line has escaped project name only");
var discordHandler = new CaptureHandler();
var sender = new DiscordNotifier(new HttpClient(discordHandler)) { Enabled = true, WebhookUrl = "https://discord.com/api/webhooks/1/token" };
Assert(await sender.NotifyAsync([(discordSession, AgentState.Completed, null), (discordSession with { Id = "claude:e" }, AgentState.WaitingForApproval, null)]) && discordHandler.Bodies.Count == 1, "discord batches events into one request");
Assert(discordHandler.Bodies[0].Contains("allowed_mentions") && discordHandler.Bodies[0].Contains("\"parse\":[]"), "discord payload disables mentions");
sender.Enabled = false;
Assert(!await sender.NotifyAsync([(discordSession, AgentState.Completed, null)]) && discordHandler.Bodies.Count == 1, "discord sends nothing when disabled");
var discordLogDir = Path.Combine(Path.GetTempPath(), "agenthud-discord-" + Guid.NewGuid().ToString("N"));
discordHandler.Status = System.Net.HttpStatusCode.TooManyRequests; sender.Enabled = true; sender.LogDirectory = discordLogDir;
Assert(!await sender.SendAsync("x"), "discord rate limit reports failure without throwing");
Assert(File.ReadAllText(Path.Combine(discordLogDir, "discord.log")).Contains("FAILED 429"), "discord logs failed sends with status code");
Directory.Delete(discordLogDir, true);
Assert(discord.BuildLine(discordSession, AgentState.Completed, TimeSpan.FromSeconds(754)) is { } elapsedLine && elapsedLine.Contains(DiscordNotifier.FormatDuration(TimeSpan.FromSeconds(754)))
    && discord.BuildLine(discordSession, AgentState.Completed) == discord.BuildLine(discordSession, AgentState.Completed, null), "discord completion line carries elapsed time when known");
Assert(DiscordNotifier.FormatDuration(TimeSpan.FromSeconds(754)) == Loc.F("Duration.MinutesSeconds", 12, 34) && DiscordNotifier.FormatDuration(TimeSpan.FromMinutes(125)) == Loc.F("Usage.ResetHoursMinutes", 2, 5)
    && DiscordNotifier.FormatDuration(TimeSpan.FromSeconds(9)) == Loc.F("Duration.Seconds", 9), "duration formats seconds, minutes and hours");
var turnClock = new TestTimeProvider();
var turns = new TurnTimer(turnClock);
Assert(turns.Observe("a", AgentState.Working) is null, "turn start has no elapsed");
turnClock.Now += TimeSpan.FromMinutes(3); turns.Observe("a", AgentState.WaitingForApproval);
turnClock.Now += TimeSpan.FromMinutes(2); turns.Observe("a", AgentState.Working);
Assert(turns.Observe("a", AgentState.Completed) == TimeSpan.FromMinutes(5) && turns.Observe("a", AgentState.Completed) is null, "turn timer spans approval waits and reports once on completion");
turns.Observe("b", AgentState.Working, record: false);
Assert(turns.Observe("b", AgentState.Completed) is null, "turn already running at startup has no elapsed");
turns.Observe("c", AgentState.Working); turns.Observe("c", AgentState.RateLimited); turns.Observe("c", AgentState.Working);
turnClock.Now += TimeSpan.FromMinutes(1);
Assert(turns.Observe("c", AgentState.Completed) == TimeSpan.FromMinutes(1), "rest state restarts the turn timer");
turns.Observe("d", AgentState.Working);
turnClock.Now += TimeSpan.FromMinutes(2); turns.Observe("d", AgentState.Monitoring);
turnClock.Now += TimeSpan.FromMinutes(4); turns.Observe("d", AgentState.Working);
turnClock.Now += TimeSpan.FromMinutes(1);
Assert(turns.Observe("d", AgentState.Completed) == TimeSpan.FromMinutes(7), "turn timer spans Monitoring waits");

// Codex 헤드리스: `codex exec`는 session_meta.originator "codex_exec" / source "exec" (Codex 0.163.0)
{
    var execHome = Directory.CreateTempSubdirectory("agenthud-codex-exec-").FullName;
    var execRoot = Path.Combine(execHome, ".codex", "sessions");
    Directory.CreateDirectory(execRoot);
    var stamp = DateTime.UtcNow.ToString("O");
    await File.WriteAllTextAsync(Path.Combine(execRoot, "rollout-exec.jsonl"), System.Text.Json.JsonSerializer.Serialize(new { timestamp = stamp, type = "session_meta", payload = new { id = "exec1", timestamp = stamp, originator = "codex_exec", source = "exec", cwd = @"C:\p" } }) + Environment.NewLine);
    await File.WriteAllTextAsync(Path.Combine(execRoot, "rollout-ide.jsonl"), System.Text.Json.JsonSerializer.Serialize(new { timestamp = stamp, type = "session_meta", payload = new { id = "ide1", timestamp = stamp, originator = "codex_vscode", source = "vscode", cwd = @"C:\p" } }) + Environment.NewLine);
    var execFound = await new CodexProvider(execHome).DiscoverAsync(CancellationToken.None);
    Assert(execFound.FirstOrDefault(x => x.Id == "codex:exec1") is { IsHeadless: true }, "codex exec rollouts are headless");
    Assert(execFound.FirstOrDefault(x => x.Id == "codex:ide1") is { IsHeadless: false }, "VS Code Codex conversations are not headless");
    Directory.Delete(execHome, true);
}

// Paseo: 에이전트 스냅샷(AgentSnapshotPayload, 데몬 0.18.2) → HUD 세션
{
    var now = new DateTime(2026, 12, 3, 9, 0, 0, DateTimeKind.Utc);
    System.Text.Json.JsonElement Agent(object extra)
    {
        var baseFields = new Dictionary<string, object?> { ["id"] = "a1", ["provider"] = "claude", ["cwd"] = @"Z:\repo\proj", ["title"] = "Fix bug", ["status"] = "idle",
            ["createdAt"] = "2026-12-03T08:00:00.000Z", ["updatedAt"] = "2026-12-03T08:59:00.000Z", ["pendingPermissions"] = Array.Empty<object>(), ["requiresAttention"] = false };
        foreach (var prop in System.Text.Json.JsonSerializer.SerializeToElement(extra).EnumerateObject()) baseFields[prop.Name] = prop.Value;
        return System.Text.Json.JsonSerializer.SerializeToElement(baseFields);
    }
    var running = PaseoMapper.ToSession(Agent(new { status = "running" }), now)!;
    Assert(running is { Id: "paseo:a1", PaseoAgentId: "a1", AgentType: AgentType.ClaudeCode, State: AgentState.Working, IsActive: true, ProjectPath: @"Z:\repo\proj", SessionTitle: "Fix bug" }, "Paseo running agent maps to a working Claude session");
    Assert(running.ConversationUri is null && running.OpenHint == Loc.T("Session.OpenPaseo"), "Paseo sessions open in Paseo, not a VS Code conversation URI");
    Assert(running.LastActivityAt == new DateTime(2026, 12, 3, 8, 59, 0, DateTimeKind.Utc), "Paseo updatedAt becomes last activity");
    Assert(PaseoMapper.ToSession(Agent(new { status = "running", pendingPermissions = new[] { new { id = "p", provider = "claude", name = "AskUserQuestion", kind = "question" } } }), now)!.State == AgentState.WaitingForInput, "Paseo question request = waiting for input");
    Assert(PaseoMapper.ToSession(Agent(new { status = "running", pendingPermissions = new[] { new { id = "p", provider = "claude", name = "Bash", kind = "tool" } } }), now)!.State == AgentState.WaitingForApproval, "Paseo tool permission = waiting for approval");
    Assert(PaseoMapper.ToSession(Agent(new { status = "running", pendingPermissions = new[] { new { id = "p", provider = "claude", name = "Bash", kind = "tool" }, new { id = "q", provider = "claude", name = "Ask", kind = "question" } } }), now)!.State == AgentState.WaitingForInput, "a pending question wins over a pending tool permission");
    Assert(PaseoMapper.ToSession(Agent(new { requiresAttention = true, attentionReason = "finished", attentionTimestamp = "2026-12-03T08:58:00.000Z" }), now)!.State == AgentState.Completed, "recent unread Paseo finish shows as completed");
    Assert(PaseoMapper.ToSession(Agent(new { requiresAttention = true, attentionReason = "finished", attentionTimestamp = "2026-12-03T07:00:00.000Z" }), now)!.State == AgentState.Idle, "old unread Paseo finish is not re-announced as completed");
    var idle = PaseoMapper.ToSession(Agent(new { }), now)!;
    Assert(idle is { State: AgentState.Idle, IsActive: false }, "idle Paseo agent is inactive");
    Assert(PaseoMapper.ToSession(Agent(new { backgroundWork = new { count = 1, runningCount = 1 } }), now) is { State: AgentState.Monitoring, IsActive: true, HasBackgroundTasks: true }, "idle with running background work = monitoring, not completed");
    Assert(PaseoMapper.ToSession(Agent(new { status = "error" }), now)!.State == AgentState.Error && PaseoMapper.ToSession(Agent(new { status = "closed" }), now)!.State == AgentState.Stopped, "Paseo error/closed map to error/stopped");
    var limited = PaseoMapper.ToSession(Agent(new { status = "error", lastError = "Claude AI usage limit reached|1796295600" }), now)!;
    Assert(limited.State == AgentState.RateLimited, "Paseo usage-limit error maps to rate limited");
    Assert(PaseoMapper.ToSession(Agent(new { provider = "codex" }), now)!.AgentType == AgentType.Codex && PaseoMapper.ToSession(Agent(new { provider = "antigravity" }), now)!.AgentType == AgentType.Antigravity, "Paseo provider ids map to agent types");
    Assert(PaseoMapper.ToSession(Agent(new { provider = "goose" }), now) is null, "providers the HUD has no type for are skipped");
    System.Text.Json.JsonElement Project(string workspaceName) => System.Text.Json.JsonSerializer.SerializeToElement(new { projectKey = "prj", projectName = "proj", workspaceName, checkout = new { cwd = @"Z:epo\proj", currentBranch = "main" } });
    Assert(PaseoMapper.ToSession(Agent(new { title = "첫 메시지 그대로" }), now, Project("Design Paseo integration mode"))!.SessionTitle == "Design Paseo integration mode", "Paseo's generated workspace title replaces the first-message agent title");
    Assert(PaseoMapper.ToSession(Agent(new { title = "첫 메시지 그대로" }), now, Project("main"))!.SessionTitle == "첫 메시지 그대로" && PaseoMapper.ToSession(Agent(new { title = "첫 메시지 그대로" }), now, Project("proj"))!.SessionTitle == "첫 메시지 그대로", "a workspace named after the branch or project is not used as a title");
    Assert(PaseoMapper.ToSession(Agent(new { @internal = true }), now) is null && PaseoMapper.ToSession(Agent(new { archivedAt = "2026-12-03T08:00:00.000Z" }), now) is null, "internal and archived Paseo agents are hidden");
    Assert(PaseoMapper.ToSession(Agent(new { status = "running", background = true }), now) is { IsBackground: true, State: AgentState.Working, IsActive: true }, "background Paseo agents are kept and flagged as background");
    Assert(PaseoMapper.NativeSessionIds(Agent(new { persistence = new { sessionId = "s-claude", nativeHandle = "s-claude" }, runtimeInfo = new { sessionId = (string?)null } })).SequenceEqual(["s-claude"]), "Claude native session id comes from persistence even while runtimeInfo.sessionId is null");
    Assert(PaseoMapper.NativeSessionIds(Agent(new { provider = "codex", persistence = new { metadata = new { threadId = "t-codex" } } })).SequenceEqual(["t-codex"]), "Codex native session id falls back to persistence.metadata.threadId");
    Assert(PaseoMapper.NativeSessionIds(Agent(new { provider = "antigravity", runtimeInfo = new { sessionId = "plugin:{\"version\":1,\"data\":{\"sessionId\":\"ag-1\"}}" } })).SequenceEqual(["ag-1"]), "Antigravity plugin sessionId wrapper is unwrapped");

    // usage.list_reports.update의 report (실제 응답에서 계정 정보만 뺀 형태)
    System.Text.Json.JsonElement Report(string source, object windows) => System.Text.Json.JsonSerializer.SerializeToElement(new { id = source + ":x", sourceId = source, report = new { status = "available", windows } });
    var claudeLimits = PaseoMapper.ParseUsageReport(Report("claude", new object[] {
        new { id = "five_hour", label = "Session", shortLabel = "5h", usedPct = 68.0, resetsAt = "2026-12-03T09:50:00.000Z", durationSeconds = 18000 },
        new { id = "weekly", label = "Weekly", shortLabel = "wk", usedPct = 91.0, resetsAt = "2026-12-06T05:00:00.000Z", durationSeconds = 604800 },
        new { id = "weekly_model_fable", label = "Weekly · Fable", shortLabel = "wk Fable", usedPct = 2.0, resetsAt = "2026-12-06T05:00:00.121371+00:00", durationSeconds = 604800 } }))!;
    Assert(claudeLimits.Select(x => x.Label).SequenceEqual(["5h", "week", "Fable"]) && claudeLimits.All(x => x.Agent == AgentType.ClaudeCode && x.Group is null), "Claude usage windows map to 5h / week / Fable rows");
    Assert(claudeLimits[0].Window == new LimitWindow(68, new DateTime(2026, 12, 3, 9, 50, 0, DateTimeKind.Utc)) && claudeLimits[0].Length == TimeSpan.FromHours(5), "Paseo usedPct/resetsAt become the limit window");
    var codexLimits = PaseoMapper.ParseUsageReport(Report("codex", new object[] { new { id = "2592000s", label = "30-day", shortLabel = "30d", usedPct = 0.0, resetsAt = "2027-01-02T08:30:19.000Z", durationSeconds = 2592000 } }))!;
    Assert(codexLimits is [{ Label: "month", Agent: AgentType.Codex }], "Codex 30-day window maps to a month row");
    var agyLimits = PaseoMapper.ParseUsageReport(Report("antigravity", new object[] {
        new { id = "gemini-5h", label = "Gemini · 5h", shortLabel = "Gemini 5h", usedPct = 27.5, resetsAt = "2026-12-03T08:34:36.000Z" },
        new { id = "gemini-weekly", label = "Gemini · Weekly", shortLabel = "Gemini wk", usedPct = 93.1, resetsAt = "2026-12-08T06:02:24.000Z" },
        new { id = "3p-5h", label = "Claude & GPT · 5h", shortLabel = "3P 5h", usedPct = 0.0, resetsAt = (string?)null } }))!;
    Assert(agyLimits.Select(x => (x.Label, x.Group)).SequenceEqual([("5h", "Gemini"), ("week", "Gemini"), ("5h", "Claude & GPT")]), "Antigravity windows keep their Gemini / Claude & GPT groups");
    Assert(agyLimits[2].Window.ResetsAt == DateTime.MaxValue && agyLimits[2].Window.PercentAt(now) == 0, "a window without reset time is kept as-is (unused group)");
    Assert(PaseoMapper.ParseUsageReport(System.Text.Json.JsonSerializer.SerializeToElement(new { id = "claude:x", sourceId = "claude", report = new { status = "error" } })) is null, "unavailable usage reports are ignored");
    Assert(PaseoHome.AgentDeepLink("srv_-GSzuBae3srq", "a1") == "paseo://h/srv_-GSzuBae3srq/agent/a1", "Paseo agent deep link format");

    // Paseo 홈: paseo.pid의 listen 주소와 server-id
    var paseoHome = Directory.CreateTempSubdirectory("agenthud-paseo-home-").FullName;
    Assert(PaseoHome.Discover(paseoHome) is null, "no ~/.paseo means no Paseo endpoint");
    Directory.CreateDirectory(Path.Combine(paseoHome, ".paseo"));
    await File.WriteAllTextAsync(Path.Combine(paseoHome, ".paseo", "paseo.pid"), "{\"pid\":1,\"listen\":\"127.0.0.1:7777\",\"serverId\":\"srv_a\"}");
    await File.WriteAllTextAsync(Path.Combine(paseoHome, ".paseo", "server-id"), "srv_a\n");
    Assert(PaseoHome.Discover(paseoHome) is { Endpoint.AbsoluteUri: "ws://127.0.0.1:7777/ws", ServerId: "srv_a" }, "Paseo endpoint and server id come from ~/.paseo");
    Directory.Delete(paseoHome, true);
}

// Paseo 연결: 가짜 데몬과 WebSocket으로 hello → 목록 구독 → 업데이트·사용량
{
    await using var daemon = new FakePaseoDaemon();
    daemon.Agents.Add(new { id = "a1", provider = "claude", cwd = @"Z:\p", title = "t", status = "running", createdAt = "2026-12-03T08:00:00Z", updatedAt = "2026-12-03T08:00:00Z", pendingPermissions = Array.Empty<object>() });
    daemon.Agents.Add(new { id = "g1", provider = "antigravity", cwd = @"Z:\p", title = "t", status = "running", createdAt = "2026-12-03T08:00:00Z", updatedAt = "2026-12-03T08:00:00Z", pendingPermissions = Array.Empty<object>() });
    daemon.Agents.Add(new { id = "bg1", provider = "claude", cwd = @"Z:\p", title = "bg", status = "running", background = true, createdAt = "2026-12-03T08:00:00Z", updatedAt = "2026-12-03T08:00:00Z", pendingPermissions = Array.Empty<object>() });
    daemon.Start();
    var client = new PaseoClient(daemon.Endpoint, usageInterval: TimeSpan.FromMinutes(5), pingInterval: TimeSpan.FromMilliseconds(200), republishInterval: TimeSpan.FromMilliseconds(100));
    var publishes = 0;
    client.SessionsChanged += _ => Interlocked.Increment(ref publishes);
    IReadOnlyList<AgentSession> lastSessions = [];
    IReadOnlyList<PaseoLimit> lastLimits = [];
    client.SessionsChanged += s => lastSessions = s;
    client.UsageChanged += l => lastLimits = l;
    using var cts = new CancellationTokenSource();
    var run = client.RunAsync(cts.Token);
    Assert(await Eventually(() => lastSessions.Count == 3 && lastSessions.Any(x => x is { Id: "paseo:a1", State: AgentState.Working })), "Paseo client publishes the subscribed agent list");
    Assert(lastSessions.Any(x => x is { Id: "paseo:g1", AgentType: AgentType.Antigravity }), "client declares all_providers so plugin providers like Antigravity are listed");
    Assert(lastSessions.Any(x => x is { Id: "paseo:bg1", IsBackground: true }), "client declares background_agents and includeBackground so background agents are listed");
    Assert(daemon.Received.FirstOrDefault() == "hello" && daemon.Received.Contains("fetch_agents_request"), "client says hello before subscribing");
    var before = Volatile.Read(ref publishes);
    await Task.Delay(600);
    Assert(Volatile.Read(ref publishes) - before >= 3, "the agent list is republished without updates so time-based rules (30 s rows, 5 min checks) re-evaluate");
    await daemon.SendAsync(new { type = "session", message = new { type = "agent_update", payload = new { kind = "upsert", agent = new { id = "a1", provider = "claude", cwd = @"Z:\p", title = "t", status = "running", createdAt = "2026-12-03T08:00:00Z", updatedAt = "2026-12-03T08:01:00Z", pendingPermissions = new[] { new { id = "p", provider = "claude", name = "Ask", kind = "question" } } } } } });
    Assert(await Eventually(() => lastSessions.Any(x => x is { Id: "paseo:a1", State: AgentState.WaitingForInput })), "agent_update upsert changes state live");
    Assert(lastSessions.First(x => x.Id == "paseo:a1").SessionTitle == "Generated title", "an agent_update without project keeps the workspace title from the list");
    Assert(await Eventually(() => lastLimits.Any(x => x.Agent == AgentType.ClaudeCode && x.Label == "5h")), "client requests and publishes usage reports");
    Assert(await Eventually(() => daemon.Received.Contains("ping")), "client keeps the socket alive with pings");
    await daemon.SendAsync(new { type = "session", message = new { type = "agent_update", payload = new { kind = "remove", agentId = "a1" } } });
    Assert(await Eventually(() => lastSessions.Count == 2 && lastSessions.All(x => x.Id != "paseo:a1")), "agent_update remove drops the session");
    await daemon.DropAsync();
    Assert(await Eventually(() => run.IsCompleted) && run.IsCompletedSuccessfully, "client returns normally when the daemon drops the connection");
}

// 출처 전환: Auto에서 데몬이 뜨면 로컬 스캔을 멈추고 Paseo로, 데몬이 사라지면 유예 후 로컬로 복귀
{
    var nativeRoot = Directory.CreateTempSubdirectory("agenthud-native-").FullName;
    var nativeProvider = new FixedProvider(nativeRoot, new AgentSession { Id = "codex:native", AgentType = AgentType.Codex, State = AgentState.Working, IsActive = true, StartedAt = DateTime.UtcNow, LastActivityAt = DateTime.UtcNow });
    var sourceRegistry = new AgentSessionRegistry();
    await using var daemon = new FakePaseoDaemon();
    daemon.Agents.Add(new { id = "a1", provider = "codex", cwd = @"Z:\p", title = "t", status = "running", createdAt = "2026-12-03T08:00:00Z", updatedAt = "2026-12-03T08:00:00Z", pendingPermissions = Array.Empty<object>(), persistence = new { sessionId = "codex-paseo" } });
    daemon.Agents.Add(new { id = "c1", provider = "claude", cwd = @"Z:\p", title = "t", status = "running", createdAt = "2026-12-03T08:00:00Z", updatedAt = "2026-12-03T08:00:00Z", pendingPermissions = Array.Empty<object>(), persistence = new { sessionId = "paseo-run" } });
    daemon.Agents.Add(new { id = "g1", provider = "antigravity", cwd = @"Z:\p", title = "t", status = "running", createdAt = "2026-12-03T08:00:00Z", updatedAt = "2026-12-03T08:00:00Z", pendingPermissions = Array.Empty<object>(), runtimeInfo = new { sessionId = "plugin:{\"version\":1,\"data\":{\"sessionId\":\"ag-paseo\"}}" } });
    var options = new SessionSourceController.Options(TimeSpan.FromMilliseconds(150), TimeSpan.FromMilliseconds(400), TimeSpan.FromMilliseconds(100), PingInterval: TimeSpan.FromMilliseconds(200), HeadlessInterval: TimeSpan.FromMilliseconds(100));
    // Paseo가 모르는 헤드리스(`claude -p`), Paseo가 이미 아는 일반 Claude(claude:paseo-run),
    // Paseo 목록에서 빠진 활성 Claude(claude:missing), 처음부터 비활성인 과거 Claude(claude:old), Paseo Codex의 자식 스레드,
    // Paseo가 아는 Antigravity(ag-paseo)와 외부 agy CLI 세션(ag-cli)
    var claudeSide = new MutableProvider(nativeRoot, AgentType.ClaudeCode);
    var codexSide = new MutableProvider(nativeRoot, AgentType.Codex);
    var antigravitySide = new MutableProvider(nativeRoot, AgentType.Antigravity);
    claudeSide.Sessions = [
        new AgentSession { Id = "claude:h", AgentType = AgentType.ClaudeCode, State = AgentState.Working, IsActive = true, IsHeadless = true, StartedAt = DateTime.UtcNow, LastActivityAt = DateTime.UtcNow },
        new AgentSession { Id = "claude:paseo-run", AgentType = AgentType.ClaudeCode, State = AgentState.Working, IsActive = true, StartedAt = DateTime.UtcNow, LastActivityAt = DateTime.UtcNow },
        new AgentSession { Id = "claude:missing", AgentType = AgentType.ClaudeCode, State = AgentState.Working, IsActive = true, StartedAt = DateTime.UtcNow, LastActivityAt = DateTime.UtcNow },
        new AgentSession { Id = "claude:old", AgentType = AgentType.ClaudeCode, State = AgentState.Idle, IsActive = false, StartedAt = DateTime.UtcNow, LastActivityAt = DateTime.UtcNow }];
    codexSide.Sessions = [
        new AgentSession { Id = "codex:codex-paseo", AgentType = AgentType.Codex, State = AgentState.Working, IsActive = true, StartedAt = DateTime.UtcNow, LastActivityAt = DateTime.UtcNow },
        new AgentSession { Id = "codex:codex-child", AgentType = AgentType.Codex, ParentSessionId = "codex:codex-paseo", State = AgentState.Working, IsActive = true, StartedAt = DateTime.UtcNow, LastActivityAt = DateTime.UtcNow }];
    antigravitySide.Sessions = [
        new AgentSession { Id = "antigravity:ag-paseo", AgentType = AgentType.Antigravity, State = AgentState.Working, IsActive = true, StartedAt = DateTime.UtcNow, LastActivityAt = DateTime.UtcNow },
        new AgentSession { Id = "antigravity:ag-cli", AgentType = AgentType.Antigravity, State = AgentState.Working, IsActive = true, StartedAt = DateTime.UtcNow, LastActivityAt = DateTime.UtcNow }];
    await using var sources = new SessionSourceController(() => new AgentDiscoveryService([nativeProvider], sourceRegistry), sourceRegistry, () => daemon.Endpoint, PaseoMode.Auto, options, headless: [claudeSide, codexSide, antigravitySide]);
    var switches = new List<SessionSource>();
    sources.StateChanged += () => { lock (switches) if (switches.Count == 0 || switches[^1] != sources.Source) switches.Add(sources.Source); };
    sources.Start();
    Assert(await Eventually(() => sourceRegistry.FindSession("codex:native") is not null) && sources.Source == SessionSource.Native, "Auto uses local session files while Paseo is not running");
    daemon.Start();
    Assert(await Eventually(() => sources.IsPaseoActive && sourceRegistry.FindSession("paseo:a1") is not null), "Auto switches to Paseo once the daemon answers");
    var callsAtSwitch = nativeProvider.Calls;
    await Task.Delay(500);
    Assert(nativeProvider.Calls == callsAtSwitch, "local scanning stops completely while Paseo is used");
    Assert(sourceRegistry.FindSession("codex:native") is null, "local sessions are not mixed into the Paseo list");
    Assert(await Eventually(() => sourceRegistry.FindSession("claude:h") is { IsHeadless: true }), "headless claude -p runs Paseo does not know are shown next to Paseo agents");
    Assert(sourceRegistry.FindSession("claude:paseo-run") is null && sourceRegistry.FindSession("paseo:c1") is not null, "Claude sessions already listed by Paseo are not duplicated");
    Assert(sourceRegistry.FindSession("codex:codex-paseo") is null && sourceRegistry.FindSession("codex:codex-child") is null, "Codex sessions and child threads already listed by Paseo are not duplicated");
    Assert(sourceRegistry.FindSession("claude:missing") is { IsHeadless: false, State: AgentState.Working }, "active Claude sessions missing from Paseo are shown as local fallback");
    Assert(sourceRegistry.FindSession("antigravity:ag-paseo") is null && sourceRegistry.FindSession("paseo:g1") is not null, "Antigravity sessions already listed by Paseo are not duplicated");
    Assert(sourceRegistry.FindSession("antigravity:ag-cli") is { IsHeadless: false, State: AgentState.Working }, "active external Antigravity CLI sessions missing from Paseo are shown as local fallback");
    Assert(sourceRegistry.FindSession("claude:old") is null, "inactive local sessions are not pulled into Paseo mode");
    // Paseo에 뒤늦게 persistence.sessionId가 채워지면 로컬 보완 행은 즉시 중복 제거
    claudeSide.Sessions = [.. claudeSide.Sessions, new AgentSession { Id = "claude:late", AgentType = AgentType.ClaudeCode, State = AgentState.Working, IsActive = true, StartedAt = DateTime.UtcNow, LastActivityAt = DateTime.UtcNow }];
    Assert(await Eventually(() => sourceRegistry.FindSession("claude:late") is not null), "a newly started session not yet in Paseo appears via local fallback");
    await daemon.SendAsync(new { type = "session", message = new { type = "agent_update", payload = new { kind = "upsert", agent = new { id = "c2", provider = "claude", cwd = @"Z:\p", title = "t", status = "running", createdAt = "2026-12-03T08:00:00Z", updatedAt = "2026-12-03T08:01:00Z", pendingPermissions = Array.Empty<object>(), persistence = new { sessionId = "late" } } } } });
    Assert(await Eventually(() => sourceRegistry.FindSession("paseo:c2") is not null && sourceRegistry.FindSession("claude:late") is null), "once Paseo reports the native session id, the local duplicate drops immediately");
    // Paseo에서 아카이브(remove)된 Codex 세션은 로컬 Idle rollout으로 되살아나지 않음(외부에서 다시 Working이 되면 표시)
    codexSide.Sessions = [new AgentSession { Id = "codex:codex-paseo", AgentType = AgentType.Codex, State = AgentState.Idle, IsActive = true, StartedAt = DateTime.UtcNow, LastActivityAt = DateTime.UtcNow }];
    await daemon.SendAsync(new { type = "session", message = new { type = "agent_update", payload = new { kind = "remove", agentId = "a1" } } });
    Assert(await Eventually(() => sourceRegistry.FindSession("paseo:a1") is null), "archived Paseo agent is removed");
    await Task.Delay(250);
    Assert(sourceRegistry.FindSession("codex:codex-paseo") is null, "a recently archived Paseo Codex session does not resurrect as idle fallback");
    codexSide.Sessions = [new AgentSession { Id = "codex:codex-paseo", AgentType = AgentType.Codex, State = AgentState.Working, IsActive = true, StartedAt = DateTime.UtcNow, LastActivityAt = DateTime.UtcNow }];
    Assert(await Eventually(() => sourceRegistry.FindSession("codex:codex-paseo") is { State: AgentState.Working }), "if an archived conversation actively resumes outside Paseo, it shows up again");
    // 프로세스가 끝나면 IsHeadless/IsActive는 false가 되지만, 완료 전환을 잡도록 계속 표시
    claudeSide.Sessions = [
        new AgentSession { Id = "claude:h", AgentType = AgentType.ClaudeCode, State = AgentState.Idle, IsActive = false, StartedAt = DateTime.UtcNow, LastActivityAt = DateTime.UtcNow },
        new AgentSession { Id = "claude:missing", AgentType = AgentType.ClaudeCode, State = AgentState.Idle, IsActive = false, StartedAt = DateTime.UtcNow, LastActivityAt = DateTime.UtcNow }];
    Assert(await Eventually(() => sourceRegistry.FindSession("claude:h") is { HasUnreadCompletion: true } && sourceRegistry.FindSession("claude:missing") is { HasUnreadCompletion: true }), "finished headless and fallback runs stay listed and show the completion check");
    claudeSide.Sessions = [];
    Assert(await Eventually(() => sourceRegistry.FindSession("claude:h") is null || sourceRegistry.FindSession("claude:h")!.HasUnreadCompletion), "a headless run the provider no longer reports drops out (unless its check is still unread)");
    await daemon.StopAsync();
    // Windows는 닫힌 루프백 포트 연결 거부에 주소당 약 2초가 걸려(localhost = ::1 + 127.0.0.1) 복귀까지 수 초
    Assert(await Eventually(() => sources.Source == SessionSource.Native && sourceRegistry.FindSession("codex:native") is not null, 15000), "Auto falls back to local files after the reconnect grace");
    Assert(sourceRegistry.FindSession("paseo:a1") is null, "Paseo sessions are cleared after falling back");
    sources.Mode = PaseoMode.Paseo;
    Assert(await Eventually(() => sources.Source == SessionSource.None && sourceRegistry.GetAllAgents().Count == 0), "Paseo-only mode stops local scanning even while the daemon is down");
    lock (switches) Assert(switches.SequenceEqual([SessionSource.Native, SessionSource.Paseo, SessionSource.Native, SessionSource.None]), $"source switches are announced in order ({string.Join(",", switches)})");
    Directory.Delete(nativeRoot, true);
}
Console.WriteLine("All checks passed.");
static async Task<bool> Eventually(Func<bool> condition, int timeoutMs = 3000)
{
    var sw = System.Diagnostics.Stopwatch.StartNew();
    while (sw.ElapsedMilliseconds < timeoutMs) { if (condition()) return true; await Task.Delay(20); }
    return condition();
}
static void Assert(bool condition, string name) { if (!condition) throw new Exception($"Assertion failed: {name}"); }

sealed class CaptureHandler : HttpMessageHandler
{
    public List<string> Bodies { get; } = [];
    public System.Net.HttpStatusCode Status { get; set; } = System.Net.HttpStatusCode.NoContent;
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
        return new HttpResponseMessage(Status);
    }
}

sealed class MutableProvider(string root, AgentType type) : IAgentProvider
{
    public volatile IReadOnlyList<AgentSession> Sessions = [];
    public AgentType AgentType => type;
    public IEnumerable<string> WatchRoots => [root];
    public Task<IReadOnlyList<AgentSession>> DiscoverAsync(CancellationToken cancellationToken) => Task.FromResult(Sessions);
}

sealed class FixedProvider(string root, AgentSession session) : IAgentProvider
{
    private int _calls;
    public int Calls => Volatile.Read(ref _calls);
    public AgentType AgentType => session.AgentType;
    public IEnumerable<string> WatchRoots => [root];
    public Task<IReadOnlyList<AgentSession>> DiscoverAsync(CancellationToken cancellationToken) { Interlocked.Increment(ref _calls); return Task.FromResult<IReadOnlyList<AgentSession>>([session]); }
}

// 로컬 Paseo 데몬 흉내: HttpListener WebSocket. hello/fetch_agents/usage/ping에 응답하고 받은 메시지 종류를 기록
sealed class FakePaseoDaemon : IAsyncDisposable
{
    private readonly int _port;
    private System.Net.HttpListener? _listener;
    private System.Net.WebSockets.WebSocket? _socket;
    private readonly SemaphoreSlim _send = new(1, 1);
    public List<object> Agents { get; } = [];
    // 실제 데몬처럼 all_providers·background_agents + includeBackground가 있어야 해당 에이전트를 보여 줌
    private bool _allProviders, _backgroundAgents;
    private bool VisibleToClient(object agent, bool includeBackground)
    {
        var el = System.Text.Json.JsonSerializer.SerializeToElement(agent);
        if (!_allProviders && el.GetProperty("provider").GetString() is not ("claude" or "codex" or "opencode")) return false;
        if (el.TryGetProperty("background", out var bg) && bg.ValueKind == System.Text.Json.JsonValueKind.True && !(_backgroundAgents && includeBackground)) return false;
        return true;
    }
    public System.Collections.Concurrent.ConcurrentQueue<string> Received { get; } = new();
    public Uri Endpoint => new($"ws://localhost:{_port}/ws");
    public FakePaseoDaemon()
    {
        var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        probe.Start(); _port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port; probe.Stop();
    }
    public void Start()
    {
        _listener = new System.Net.HttpListener();
        _listener.Prefixes.Add($"http://localhost:{_port}/");
        _listener.Start();
        _ = AcceptLoopAsync(_listener);
    }
    private async Task AcceptLoopAsync(System.Net.HttpListener listener)
    {
        try
        {
            while (listener.IsListening)
            {
                var context = await listener.GetContextAsync();
                if (!context.Request.IsWebSocketRequest) { context.Response.StatusCode = 400; context.Response.Close(); continue; }
                var ws = (await context.AcceptWebSocketAsync(null)).WebSocket;
                _socket = ws;
                _ = ServeAsync(ws);
            }
        }
        catch (Exception e) when (e is System.Net.HttpListenerException or ObjectDisposedException or InvalidOperationException) { }
    }
    private async Task ServeAsync(System.Net.WebSockets.WebSocket ws)
    {
        var buffer = new byte[65536];
        try
        {
            while (ws.State == System.Net.WebSockets.WebSocketState.Open)
            {
                var result = await ws.ReceiveAsync(buffer, CancellationToken.None);
                if (result.MessageType == System.Net.WebSockets.WebSocketMessageType.Close) return;
                using var doc = System.Text.Json.JsonDocument.Parse(buffer.AsMemory(0, result.Count));
                var msg = doc.RootElement.TryGetProperty("message", out var inner) ? inner : doc.RootElement;
                var type = msg.GetProperty("type").GetString()!;
                Received.Enqueue(type);
                if (type == "hello")
                {
                    _allProviders = msg.TryGetProperty("capabilities", out var caps) && caps.TryGetProperty("all_providers", out var all) && all.ValueKind == System.Text.Json.JsonValueKind.True;
                    _backgroundAgents = msg.TryGetProperty("capabilities", out var caps2) && caps2.TryGetProperty("background_agents", out var bgCap) && bgCap.ValueKind == System.Text.Json.JsonValueKind.True;
                }
                switch (type)
                {
                    case "ping": await SendAsync(new { type = "pong" }); break;
                    case "fetch_agents_request":
                        var includeBg = msg.TryGetProperty("includeBackground", out var inc) && inc.ValueKind == System.Text.Json.JsonValueKind.True;
                        await SendAsync(new { type = "session", message = new { type = "fetch_agents_response", payload = new { requestId = "agents", subscriptionId = "s1", entries = Agents.Where(a => VisibleToClient(a, includeBg)).Select(a => new { agent = a, project = (object?)new { projectKey = "prj", projectName = "p", workspaceName = "Generated title", checkout = new { currentBranch = "main" } } }).ToArray(), pageInfo = new { hasMore = false } } } });
                        break;
                    case "usage.list_reports.request":
                        var requestId = msg.GetProperty("requestId").GetString();
                        await SendAsync(new { type = "session", message = new { type = "usage.list_reports.update", payload = new { requestId, report = new { id = "claude:x", sourceId = "claude", report = new { status = "available", windows = new[] { new { id = "five_hour", label = "Session", shortLabel = "5h", usedPct = 10.0, resetsAt = "2026-12-03T09:50:00.000Z", durationSeconds = 18000 } } } } } } });
                        await SendAsync(new { type = "session", message = new { type = "usage.list_reports.response", payload = new { requestId, error = (string?)null } } });
                        break;
                }
            }
        }
        catch (Exception e) when (e is System.Net.WebSockets.WebSocketException or ObjectDisposedException or OperationCanceledException) { }
    }
    public async Task SendAsync(object message)
    {
        var ws = _socket ?? throw new InvalidOperationException("no client");
        var bytes = System.Text.Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(message));
        await _send.WaitAsync();
        try { await ws.SendAsync(bytes, System.Net.WebSockets.WebSocketMessageType.Text, true, CancellationToken.None); }
        finally { _send.Release(); }
    }
    // 연결만 끊기(데몬 재시작 흉내)
    public async Task DropAsync()
    {
        if (_socket is { State: System.Net.WebSockets.WebSocketState.Open } ws)
            try { using var timeout = new CancellationTokenSource(3000); await ws.CloseOutputAsync(System.Net.WebSockets.WebSocketCloseStatus.NormalClosure, "bye", timeout.Token); }
            catch (Exception e) when (e is System.Net.WebSockets.WebSocketException or OperationCanceledException) { }
    }
    // 데몬 종료(포트 닫힘)
    public async Task StopAsync()
    {
        _socket?.Abort();
        _listener?.Stop(); _listener?.Close(); _listener = null;
        await Task.CompletedTask;
    }
    public async ValueTask DisposeAsync() => await StopAsync();
}

sealed class CountingProvider(string root) : IAgentProvider
{
    private int _calls;
    public int Calls => Volatile.Read(ref _calls);
    public AgentType AgentType => AgentType.Codex;
    public IEnumerable<string> WatchRoots => [root];
    public Task<IReadOnlyList<AgentSession>> DiscoverAsync(CancellationToken cancellationToken) { Interlocked.Increment(ref _calls); return Task.FromResult<IReadOnlyList<AgentSession>>([]); }
}

sealed class TestTimeProvider : TimeProvider
{
    public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
    public override DateTimeOffset GetUtcNow() => Now;
}
