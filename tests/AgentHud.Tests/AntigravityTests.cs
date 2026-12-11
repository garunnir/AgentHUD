using System.Text;
using AgentHud.Discovery;
using AgentHud.Models;
using Microsoft.Data.Sqlite;

namespace AgentHud.Tests;

public sealed class AntigravityTests
{
    [Fact]
    public async Task DiscoveryCliAndVsCodeWithWalPresenceAndQuestions()
    {
        using var agyHome = new TempDir("agy");
        var agyClock = new TestTimeProvider { Now = new DateTimeOffset(2026, 11, 30, 14, 0, 0, TimeSpan.Zero) };
        var agyAlive = true;
        var agyProvider = new AntigravityProvider(agyHome, agyClock, () => agyAlive);
        Assert.Empty(await agyProvider.DiscoverAsync(CancellationToken.None));

        var agyRoot = Path.Combine(agyHome, ".gemini", "antigravity-cli");
        Directory.CreateDirectory(agyRoot);
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(agyRoot, "conversation_summaries.db"), Pooling = false }.ToString()))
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
        Assert.Equal(["dead", "done", "earlier", "fresh", "run"], agySessions.Keys.Order());
        var agyRun = agySessions["run"];
        Assert.Equal(AgentType.Antigravity, agyRun.AgentType);
        Assert.Equal(AgentState.Working, agyRun.State);
        Assert.Equal(@"C:\work\문서", agyRun.WorktreePath);
        Assert.Equal("Make a texture", agyRun.SessionTitle);
        Assert.Equal(new DateTime(2026, 11, 30, 13, 58, 0, DateTimeKind.Utc), agyRun.StartedAt);
        Assert.Equal(AgentState.Monitoring, agySessions["done"].State);
        Assert.True(agySessions["done"].IsActive);
        Assert.Equal("Apple icon", agySessions["done"].SessionTitle);
        Assert.Equal(AgentState.Completed, agySessions["fresh"].State);
        Assert.Equal(AgentState.Idle, agySessions["earlier"].State);
        Assert.Equal(AgentState.Stopped, agySessions["dead"].State);

        var agyConversations = Path.Combine(agyRoot, "conversations");
        Directory.CreateDirectory(agyConversations);
        var workspaceUri = Encoding.UTF8.GetBytes("file:///C:/work/headless");
        var gitUri = Encoding.UTF8.GetBytes("file:///C:/work");
        byte[] inner = [0x0a, (byte)workspaceUri.Length, .. workspaceUri, 0x12, (byte)gitUri.Length, .. gitUri];
        byte[] metadata = [0x0a, (byte)inner.Length, .. inner, 0x12, 0x01, 0x00];
        Assert.Equal(@"C:\work\headless", AntigravityProvider.WorkspaceFromMetadata(metadata));
        Assert.Null(AntigravityProvider.WorkspaceFromMetadata([0x0a, 0x05, 0x0a]));

        using (var live = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(agyConversations, "live.db"), Pooling = false }.ToString()))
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
        var subagents = Path.Combine(agyRoot, "brain", "live", ".system_generated", "subagents");
        Directory.CreateDirectory(subagents);
        File.WriteAllText(Path.Combine(subagents, "livesub.json"), "{}");
        Wal("livesub", agyClock.Now.UtcDateTime.AddSeconds(-5));
        Wal("run", agyClock.Now.UtcDateTime.AddSeconds(-5), size: 0);
        Wal("crashed", agyClock.Now.UtcDateTime.AddHours(-2));
        Wal("dead", agyClock.Now.UtcDateTime.AddSeconds(-5));

        var withLive = (await agyProvider.DiscoverAsync(CancellationToken.None)).ToDictionary(x => x.Id[12..]);
        Assert.True(withLive.TryGetValue("live", out var liveSession));
        Assert.Equal(AgentState.Working, liveSession.State);
        Assert.True(liveSession.IsActive);
        Assert.Equal(@"C:\work\headless", liveSession.WorktreePath);
        Assert.Equal("Make a ground texture", liveSession.SessionTitle);
        Assert.DoesNotContain("livesub", withLive.Keys);
        Assert.DoesNotContain("crashed", withLive.Keys);
        Assert.Equal(AgentState.Stopped, withLive["dead"].State);
        Assert.Equal(new DateTime(2026, 11, 30, 13, 59, 0, 100, DateTimeKind.Utc), withLive["run"].LastActivityAt);

        agyAlive = false;
        var noAgy = await agyProvider.DiscoverAsync(CancellationToken.None);
        Assert.Equal(AgentState.Completed, noAgy.Single(x => x.Id == "antigravity:run").State);
        Assert.DoesNotContain(noAgy, x => x.Id == "antigravity:live");

        agyAlive = true;
        var vscRoot = Path.Combine(agyHome, ".gemini", "antigravity");
        Directory.CreateDirectory(vscRoot);
        using (var vdb = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(vscRoot, "conversation_summaries.db"), Pooling = false }.ToString()))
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
            Assert.Equal(@"Z:\Work\my doc #1", vsc.WorktreePath);
            Assert.Equal(AgentState.Idle, vsc.State);
            Assert.True(vsc.IsActive);
            Assert.Equal("vscode://google.google-antigravity/open-conversation?cascadeId=vsc", vsc.ConversationUri);
            Assert.IsType<OpenTarget.VsCodeConversation>(vsc.ResolveOpenTarget());
            Assert.Null(merged["fresh"].ConversationUri);
            Assert.IsType<OpenTarget.VsCodeProject>(merged["fresh"].ResolveOpenTarget());
            Assert.Equal("vscode://google.google-antigravity/open-conversation?cascadeId=earlier", merged["earlier"].ConversationUri);
            Assert.Equal(AgentState.Working, merged["run"].State);
            Assert.Equal("Make a texture", merged["run"].SessionTitle);

            var runTranscriptDir = Path.Combine(agyRoot, "brain", "run", ".system_generated", "logs");
            Directory.CreateDirectory(runTranscriptDir);
            var runTranscript = Path.Combine(runTranscriptDir, "transcript.jsonl");
            File.WriteAllText(runTranscript,
                """{"step_index":10,"type":"PLANNER_RESPONSE","status":"DONE","tool_calls":[{"name":"update_focus","args":{}},{"name":"ask_question","args":{"questions":"[]"}}]}""" + "\n"
                + """{"step_index":11,"type":"GENERIC","status":"DONE","content":"OK"}""" + "\n");
            Assert.Equal(AgentState.WaitingForInput, (await agyProvider.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == "antigravity:run").State);

            File.AppendAllText(runTranscript,
                """{"step_index":12,"type":"GENERIC","status":"DONE","content":"A1: option1"}""" + "\n"
                + """{"step_index":13,"type":"GENERIC","status":"DONE","content":"read_file containing \"ask_question\""}""" + "\n");
            Assert.Equal(AgentState.Working, (await agyProvider.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == "antigravity:run").State);

            var vscTranscriptDir = Path.Combine(vscRoot, "brain", "vsc", ".system_generated", "logs");
            Directory.CreateDirectory(vscTranscriptDir);
            File.WriteAllText(Path.Combine(vscTranscriptDir, "transcript.jsonl"),
                """{"step_index":4,"type":"PLANNER_RESPONSE","status":"DONE","tool_calls":[{"name":"ask_question","args":{}}]}""" + "\n");
            Assert.Equal(AgentState.WaitingForInput, (await agyProvider.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == "antigravity:vsc").State);

            File.AppendAllText(Path.Combine(liveTranscript, "transcript.jsonl"),
                """{"step_index":1,"type":"PLANNER_RESPONSE","status":"DONE","tool_calls":[{"name":"ask_question","args":{}}]}""" + "\n");
            Assert.Equal(AgentState.WaitingForInput, (await agyProvider.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == "antigravity:live").State);

            agyAlive = false;
            var lockedNoAgy = (await agyProvider.DiscoverAsync(CancellationToken.None)).ToDictionary(x => x.Id[12..]);
            Assert.False(lockedNoAgy["vsc"].IsActive);
            Assert.Equal(AgentState.Idle, lockedNoAgy["vsc"].State);
            agyAlive = true;
        }

        using (var vdb = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(vscRoot, "conversation_summaries.db"), Pooling = false }.ToString()))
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
        Assert.False(unlocked["vsc"].IsActive);
        Assert.Equal(AgentState.WaitingForInput, unlocked["wait-user"].State);
        Assert.True(unlocked["wait-user"].IsActive);
        Assert.Equal(AgentState.WaitingForApproval, unlocked["wait-approve"].State);
        Assert.True(unlocked["wait-approve"].IsActive);
        Assert.Contains(vscRoot, agyProvider.WatchRoots);
        Assert.Contains(agyRoot, agyProvider.WatchRoots);
    }

    [Fact]
    public async Task StaleWalDoesNotReviveFinishedOrOldSummarySessions()
    {
        using var home = new TempDir("agy-stale-wal");
        var clock = new TestTimeProvider { Now = new DateTimeOffset(2026, 12, 11, 2, 0, 0, TimeSpan.Zero) };
        var provider = new AntigravityProvider(home, clock, () => true);

        var root = Path.Combine(home, ".gemini", "antigravity-cli");
        var conversations = Path.Combine(root, "conversations");
        Directory.CreateDirectory(conversations);
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(root, "conversation_summaries.db"), Pooling = false }.ToString()))
        {
            await db.OpenAsync();
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE conversation_summaries (conversation_id text, title text NOT NULL DEFAULT "", preview text NOT NULL DEFAULT "", step_count integer NOT NULL DEFAULT 0,
                  last_modified_time datetime NOT NULL, workspace_uris text NOT NULL, status text NOT NULL DEFAULT "", parent_conversation_id text NOT NULL DEFAULT "",
                  not_fully_idle numeric NOT NULL DEFAULT false, killed numeric NOT NULL DEFAULT false, last_user_input_time datetime NOT NULL, agent_name text NOT NULL DEFAULT "", PRIMARY KEY (conversation_id));
                INSERT INTO conversation_summaries (conversation_id, title, preview, step_count, last_modified_time, workspace_uris, status, parent_conversation_id, not_fully_idle, killed, last_user_input_time) VALUES
                  ('old-crashed', 'Old crashed', '', 4, '2026-12-10 16:00:00+00:00', '["file:///C:/work/a"]', 'CASCADE_RUN_STATUS_RUNNING', '', 1, 0, '2026-12-10 15:50:00+00:00'),
                  ('old-idle', 'Old idle', '', 4, '2026-12-10 16:00:00+00:00', '["file:///C:/work/a"]', 'CASCADE_RUN_STATUS_IDLE', '', 0, 0, '2026-12-10 15:50:00+00:00'),
                  ('recent-idle', 'Recent idle', '', 4, '2026-12-11 01:30:00+00:00', '["file:///C:/work/a"]', 'CASCADE_RUN_STATUS_IDLE', '', 0, 0, '2026-12-11 01:20:00+00:00'),
                  ('resumed', 'Resumed old', '', 4, '2026-12-10 16:00:00+00:00', '["file:///C:/work/a"]', 'CASCADE_RUN_STATUS_IDLE', '', 0, 0, '2026-12-10 15:50:00+00:00');
                """;
            await cmd.ExecuteNonQueryAsync();
        }

        void Wal(string id, DateTime at)
        {
            var path = Path.Combine(conversations, id + ".db-wal");
            File.WriteAllBytes(path, new byte[32]);
            File.SetLastWriteTimeUtc(path, at);
        }

        // 오래된 -wal이 요약보다 몇 초 뒤에 남아 있어도 ActiveWindow/Idle을 깨지 않아야 함
        Wal("old-crashed", new DateTime(2026, 12, 10, 16, 0, 5, DateTimeKind.Utc));
        Wal("old-idle", new DateTime(2026, 12, 10, 16, 0, 5, DateTimeKind.Utc));
        Wal("recent-idle", new DateTime(2026, 12, 11, 1, 30, 5, DateTimeKind.Utc));
        // 최근(LiveWalWindow 이내)에 쓰인 -wal은 오래된 요약 행을 재개된 실행 중 대화로 인식해야 함
        var resumedWalAt = clock.Now.UtcDateTime.AddSeconds(-5);
        Wal("resumed", resumedWalAt);

        var sessions = (await provider.DiscoverAsync(CancellationToken.None)).ToDictionary(x => x.Id[12..]);
        Assert.DoesNotContain("old-crashed", sessions.Keys);
        Assert.DoesNotContain("old-idle", sessions.Keys);

        Assert.True(sessions.TryGetValue("recent-idle", out var recentIdle));
        Assert.Equal(AgentState.Idle, recentIdle.State);
        Assert.False(recentIdle.IsActive);

        Assert.True(sessions.TryGetValue("resumed", out var resumed));
        Assert.Equal(AgentState.Working, resumed.State);
        Assert.True(resumed.IsActive);
        Assert.Equal(resumedWalAt, resumed.LastActivityAt);
    }

    [Fact]
    public void UsageParsingAndStartInfo()
    {
        var fetched = new DateTime(2026, 11, 30, 14, 0, 0, DateTimeKind.Utc);
        var json = """{"status":"SUCCESS","command":{"name":"usage","data":{"groups":[{"name":"Gemini Models","buckets":[{"id":"gemini-weekly","window":"weekly","remaining_fraction":0.75,"reset_time":"2026-12-07T13:39:16Z"},{"id":"gemini-5h","window":"5h","remaining_fraction":0.5,"reset_time":"2026-11-30T18:39:16Z"}]},{"name":"Claude and GPT models","buckets":[{"window":"weekly","remaining_fraction":1,"reset_time":"1970-01-01T00:00:00Z"},{"window":"5h","remaining_fraction":1,"reset_time":"1970-01-01T00:00:00Z"}]}]}}}""";
        var agy = AntigravityUsage.Parse(json, fetched);
        var gemini = agy.Groups[0];
        Assert.Equal(2, agy.Groups.Count);
        Assert.Equal("Gemini Models", gemini.Name);
        Assert.Equal(50, gemini.FiveHour!.UsedPercent);
        Assert.Equal(25, gemini.Week!.UsedPercent);
        Assert.Equal(new DateTime(2026, 11, 30, 18, 39, 16, DateTimeKind.Utc), gemini.FiveHour!.ResetsAt);
        Assert.True(gemini.InUse);
        Assert.False(agy.Groups[1].InUse);
        Assert.Equal(DateTime.MaxValue, agy.Groups[1].Week!.ResetsAt);
        Assert.Equal(0, agy.Groups[1].Week!.UsedPercent);

        foreach (var invalid in new[] { "{}", """{"command":{"data":{"groups":[]}}}""", """{"command":{"name":"usage","data":{"groups":[{"name":"x","buckets":[{"window":"5h"}]}]}}}""" })
            Assert.ThrowsAny<Exception>(() => AntigravityUsage.Parse(invalid, fetched));

        var usageStart = AntigravityUsage.CreateStartInfo(@"C:\bin\agy.exe", @"C:\work", @"C:\work\agy-usage.log");
        Assert.False(usageStart.UseShellExecute);
        Assert.True(usageStart.CreateNoWindow);
        Assert.True(usageStart.RedirectStandardOutput);
        Assert.True(usageStart.RedirectStandardError);
        Assert.Equal("true", usageStart.Environment["AGY_CLI_DISABLE_AUTO_UPDATE"]);
        Assert.Equal(["-p", "/usage", "--output-format", "json", "--print-timeout", "30s", "--log-file", @"C:\work\agy-usage.log"], usageStart.ArgumentList);
    }

    [Fact]
    public void ImageQuotaTranscriptAndMultiBrainScan()
    {
        const string CallImg = """{"type":"PLANNER_RESPONSE","tool_calls":[{"name":"generate_image","args":{}}]}""";
        const string CallSearch = """{"type":"PLANNER_RESPONSE","tool_calls":[{"name":"search_web","args":{}},{"name":"read_file","args":{}}]}""";
        string Ok(string completedIso) => $$"""{"type":"GENERIC","status":"DONE","created_at":"{{completedIso}}","content":"Created At: {{completedIso}}\nCompleted At: {{completedIso}}\nGenerated image is saved at C:\\tmp\\img.png"}""";
        const string SearchResult = """{"type":"GENERIC","status":"DONE","created_at":"2026-11-30T22:45:00Z","content":"Created At: 2026-11-30T22:45:00Z\nCompleted At: 2026-11-30T22:45:04Z\nThe search for quota returned..."}""";
        const string ReadFileMentioningSaved = """{"type":"GENERIC","status":"DONE","created_at":"2026-11-30T22:46:00Z","content":"Showing lines 1-2\n1: Generated image is saved at C:\\tmp\\fake.png"}""";
        const string Full = """{"type":"GENERIC","status":"ERROR","created_at":"2026-11-30T22:59:59Z","error":"image generation quota exceeded, try again later: transport error (ResourceExhausted, HTTP 429): You have exhausted your capacity on this model. Your quota will reset after 4h43m7s.: RESOURCE_EXHAUSTED (code 429)","content":"Created At: 2026-11-30T22:59:59Z\nCompleted At: 2026-11-30T23:00:00Z\nEncountered error"}""";

        var lines = new[] { CallImg, Ok("2026-11-30T22:43:18Z"), CallSearch, SearchResult, ReadFileMentioningSaved, CallImg, Ok("2026-11-30T22:52:44Z"), CallImg, Ok("2026-11-30T22:59:49Z"), CallImg, Full };
        var events = AntigravityImageQuota.ParseTranscript(lines).ToList();
        var reset = new DateTime(2026, 11, 30, 23, 0, 0, DateTimeKind.Utc) + new TimeSpan(4, 43, 7);
        Assert.Equal(4, events.Count);
        Assert.Equal(reset, events[3].ExhaustedUntilUtc);

        var full = AntigravityImageQuota.FromEvents(events, new DateTime(2026, 11, 30, 23, 5, 0, DateTimeKind.Utc));
        Assert.NotNull(full);
        Assert.True(full.Exhausted);
        Assert.Equal(3, full.Cap);
        Assert.Equal(3, full.Used);
        Assert.Equal(reset, full.ResetsAt);
        Assert.Null(AntigravityImageQuota.FromEvents(events, reset.AddMinutes(1)));

        var next = events.Append(new(reset.AddMinutes(10), null)).ToList();
        var fresh = AntigravityImageQuota.FromEvents(next, reset.AddMinutes(20));
        Assert.NotNull(fresh);
        Assert.False(fresh.Exhausted);
        Assert.Equal(3, fresh.Cap);
        Assert.Equal(1, fresh.Used);
        Assert.Equal(reset.AddMinutes(10) + TimeSpan.FromHours(5), fresh.ResetsAt);

        var noCap = AntigravityImageQuota.FromEvents(events.Take(2), new DateTime(2026, 11, 30, 23, 0, 0, DateTimeKind.Utc));
        Assert.NotNull(noCap);
        Assert.Null(noCap.Cap);
        Assert.Equal(2, noCap.Used);
        Assert.False(noCap.Exhausted);

        using var brain1 = new TempDir("brain1");
        using var brain2 = new TempDir("brain2");
        var nowIso = DateTime.UtcNow.AddMinutes(-5).ToString("yyyy-MM-ddTHH:mm:ssZ");
        void WriteTr(string root, string cid, string body)
        {
            var dir = Path.Combine(root, cid, ".system_generated", "logs");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "transcript.jsonl"), body);
        }
        WriteTr(brain1, "c1", CallImg + "\n" + Ok(nowIso) + "\n");
        WriteTr(brain2, "c1", CallImg + "\n" + Ok(nowIso) + "\n");
        WriteTr(brain2, "c2", CallImg + "\n" + Ok(nowIso) + "\n");
        WriteTr(brain1, "c3", CallSearch + "\n" + SearchResult + "\n");

        var combined = AntigravityImageQuota.Scan([brain1, brain2], DateTime.UtcNow);
        Assert.NotNull(combined);
        Assert.Equal(2, combined.Used);
        Assert.False(combined.Exhausted);
    }
}
