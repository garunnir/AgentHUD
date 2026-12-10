using System.Globalization;
using System.Text.Json;
using AgentHud.Discovery;
using AgentHud.Models;
using AgentHud.Sessions;
using Microsoft.Data.Sqlite;

namespace AgentHud.Tests;

public sealed class OpenCodeTests
{
    [Fact]
    public async Task DiscoveryV1AndV2()
    {
        using var openHome = new TempDir("opencode");
        var openClock = new TestTimeProvider();
        var openProvider = new OpenCodeProvider(openHome, openClock);
        Assert.Empty(await openProvider.DiscoverAsync(CancellationToken.None));

        var openRoot = Path.Combine(openHome, ".local", "share", "opencode");
        Directory.CreateDirectory(openRoot);
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(openRoot, "opencode.db"), Pooling = false }.ToString());
        await db.OpenAsync();
        async Task Execute(string sql)
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = sql;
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
        Assert.Equal(3, found.Count);
        var liveOpen = found.Single(x => x.Id == "opencode:ses_live");
        Assert.Equal(AgentType.OpenCode, liveOpen.AgentType);
        Assert.Equal("OpenCode", liveOpen.DisplayName);
        Assert.Equal(AgentState.Working, liveOpen.State);
        Assert.Equal("Build feature", liveOpen.SessionTitle);
        Assert.Equal("/project", liveOpen.WorktreePath);
        Assert.Equal(AgentState.Completed, found.Single(x => x.Id == "opencode:ses_archived").State);
        Assert.False(found.Single(x => x.Id == "opencode:ses_archived").IsActive);
        Assert.Equal(AgentState.Idle, found.Single(x => x.Id == "opencode:ses_bad").State);

        await Execute("""INSERT INTO message VALUES ('msg_2', 'ses_live', $now+1, '{"role":"assistant","finish":"stop","time":{"completed":1}}');""");
        var completed = (await openProvider.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == liveOpen.Id);
        Assert.Equal(AgentState.Completed, completed.State);

        var openRegistry = new SessionStore(openClock);
        openRegistry.Replace([liveOpen]);
        openRegistry.Replace([completed]);
        Assert.True(openRegistry.GetAllAgents().Single().HasUnreadCompletion);

        await Execute("""UPDATE message SET data = '{"role":"assistant","finish":"tool-calls"}' WHERE id='msg_2';""");
        Assert.Equal(AgentState.Working, (await openProvider.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == liveOpen.Id).State);

        await Execute("""
            CREATE TABLE part(id TEXT PRIMARY KEY, session_id TEXT, message_id TEXT, data TEXT);
            INSERT INTO part VALUES ('question', 'ses_live', 'msg_2', '{"type":"tool","tool":"question","state":{"status":"running"}}'),
                ('bad-part', 'ses_live', 'msg_2', '{broken');
            """);
        Assert.Equal(AgentState.WaitingForInput, (await openProvider.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == liveOpen.Id).State);

        foreach (var status in new[] { "completed", "error", "pending" })
        {
            await Execute($"UPDATE part SET data = '{{\"type\":\"tool\",\"tool\":\"question\",\"state\":{{\"status\":\"{status}\"}}}}' WHERE id='question';");
            Assert.Equal(AgentState.Working, (await openProvider.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == liveOpen.Id).State);
        }

        await Execute("""UPDATE part SET data = '{"type":"tool","tool":"bash","state":{"status":"running"}}' WHERE id='question';""");
        Assert.Equal(AgentState.Working, (await openProvider.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == liveOpen.Id).State);

        await Execute("""UPDATE part SET data = '{"type":"tool","tool":"question","state":{"status":"running"}}', message_id='msg_1' WHERE id='question';""");
        Assert.Equal(AgentState.Working, (await openProvider.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == liveOpen.Id).State);

        await Execute("""UPDATE part SET message_id='msg_2' WHERE id='question';""");
        await Execute("""UPDATE message SET data = '{"error":{"name":"MessageAbortedError"}}' WHERE id='msg_2';""");
        Assert.Equal(AgentState.Stopped, (await openProvider.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == liveOpen.Id).State);

        await Execute("""UPDATE message SET data = '{"error":{"name":"APIError"}}' WHERE id='msg_2';""");
        Assert.Equal(AgentState.Error, (await openProvider.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == liveOpen.Id).State);

        await Execute("""UPDATE message SET data = '{"role":"user"}' WHERE id='msg_2';""");
        openClock.Now = openClock.Now.AddMinutes(3);
        Assert.Equal(AgentState.Idle, (await openProvider.DiscoverAsync(CancellationToken.None)).Single(x => x.Id == liveOpen.Id).State);

        await Execute("""
            CREATE TABLE session_v2 AS SELECT * FROM session WHERE id='ses_live';
            UPDATE session_v2 SET title='V2 conversation';
            """);
        var v2 = (await openProvider.DiscoverAsync(CancellationToken.None)).Single();
        Assert.Equal("V2 conversation", v2.SessionTitle);
        Assert.Equal(AgentState.Idle, v2.State);

        await Execute("""
            CREATE TABLE session_message(id TEXT PRIMARY KEY, session_id TEXT, type TEXT, seq INTEGER, time_created INTEGER, time_updated INTEGER, data TEXT);
            UPDATE session_v2 SET time_updated=$now;
            INSERT INTO session_message VALUES ('msg_v2', 'ses_live', 'assistant', 1, $now, $now,
                '{"content":[{"type":"tool","name":"shell","state":{"status":"running"}}]}');
            """);
        Assert.Equal(AgentState.Working, (await openProvider.DiscoverAsync(CancellationToken.None)).Single().State);

        await Execute("""UPDATE session_message SET data='{"content":[{"type":"tool","name":"question","state":{"status":"running"}}]}' WHERE id='msg_v2';""");
        Assert.Equal(AgentState.WaitingForInput, (await openProvider.DiscoverAsync(CancellationToken.None)).Single().State);

        await Execute("""UPDATE session_message SET data='{"content":[{"type":"tool","name":"shell","state":{"status":"completed"}}],"finish":"stop"}' WHERE id='msg_v2';""");
        Assert.Equal(AgentState.Completed, (await openProvider.DiscoverAsync(CancellationToken.None)).Single().State);

        await Execute("""
            UPDATE session_message SET data='{"content":[{"type":"tool","name":"shell","state":{"status":"completed"}}]}' WHERE id='msg_v2';
            INSERT INTO session_message VALUES ('msg_v2_idle', 'ses_live', 'idle', 2, $now, $now, '{"outcome":"succeeded"}');
            """);
        Assert.Equal(AgentState.Completed, (await openProvider.DiscoverAsync(CancellationToken.None)).Single().State);

        await Execute("""UPDATE session_message SET data='{"outcome":"interrupted"}' WHERE id='msg_v2_idle';""");
        Assert.Equal(AgentState.Stopped, (await openProvider.DiscoverAsync(CancellationToken.None)).Single().State);

        await Execute("""UPDATE session_message SET data='{"outcome":"failed"}' WHERE id='msg_v2_idle';""");
        Assert.Equal(AgentState.Error, (await openProvider.DiscoverAsync(CancellationToken.None)).Single().State);

        await Execute("""UPDATE session_message SET data='{"error":{"name":"MessageAbortedError"}}', type='assistant' WHERE id='msg_v2_idle';""");
        Assert.Equal(AgentState.Stopped, (await openProvider.DiscoverAsync(CancellationToken.None)).Single().State);

        await Execute("""UPDATE session_message SET data='{broken' WHERE id='msg_v2_idle';""");
        Assert.Equal(AgentState.Working, (await openProvider.DiscoverAsync(CancellationToken.None)).Single().State);

        await Execute("""UPDATE session_message SET data='{"content":[{"type":"tool","name":"shell","state":{"status":"running"}}]}' WHERE id='msg_v2_idle';""");
        openClock.Now = openClock.Now.AddMinutes(10);
        Assert.Equal(AgentState.Working, (await openProvider.DiscoverAsync(CancellationToken.None)).Single().State);

        await Execute("""UPDATE session_message SET data='{"content":[{"type":"text","text":"hi"}]}' WHERE id='msg_v2_idle';""");
        Assert.Equal(AgentState.Idle, (await openProvider.DiscoverAsync(CancellationToken.None)).Single().State);

        Assert.Null(new AutoResumer(openHome, openHome).CreateStartInfo(v2 with { Id = "opencode:" + Guid.NewGuid(), ProjectPath = openHome }));

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => openProvider.DiscoverAsync(cancelled.Token));

        openClock.Now = openClock.Now.AddHours(2);
        Assert.Empty(await openProvider.DiscoverAsync(CancellationToken.None));
    }

    [Fact]
    public void GoUsageParsing()
    {
        var goFetched = new DateTime(2026, 10, 16, 0, 0, 0, DateTimeKind.Utc);
        string GoMeter(string used, string limit = "100") => "{\"limitMicroCents\":\"" + limit + "\",\"usedMicroCents\":\"" + used + "\",\"resetsAt\":\"2026-10-17T09:00:00+09:00\"}";
        string GoResponse(string five, string week, string month) => "{\"product\":\"go-plus\",\"access\":{\"meters\":{\"fiveHour\":" + five + ",\"week\":" + week + ",\"month\":" + month + "}}}";

        var goJson = GoResponse(GoMeter("25"), GoMeter("50"), GoMeter("150"));
        var goUsage = OpenCodeGoUsage.Parse(goJson, goFetched);
        Assert.Equal(25, goUsage.FiveHour.UsedPercent);
        Assert.Equal(50, goUsage.Week.UsedPercent);
        Assert.Equal(100, goUsage.Month.UsedPercent);
        Assert.Equal(new DateTime(2026, 10, 17, 0, 0, 0, DateTimeKind.Utc), goUsage.FiveHour.ResetsAt);
        Assert.Equal(goFetched, goUsage.FetchedAt);
        Assert.Equal(0, goUsage.FiveHour.PercentAt(goUsage.FiveHour.ResetsAt));

        var previousCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
            var fractional = OpenCodeGoUsage.Parse(GoResponse(GoMeter("1.5", "10"), GoMeter("0"), GoMeter("1")), goFetched);
            Assert.Equal(15, fractional.FiveHour.UsedPercent);
            Assert.Equal(0, fractional.Week.UsedPercent);
        }
        finally { CultureInfo.CurrentCulture = previousCulture; }

        foreach (var invalid in new[]
        {
            goJson.Replace("go-plus", "zen"), "{}", "{broken",
            GoResponse(GoMeter("1", "0"), GoMeter("1"), GoMeter("1")),
            GoResponse(GoMeter("-1"), GoMeter("1"), GoMeter("1")),
            GoResponse(GoMeter("NaN"), GoMeter("1"), GoMeter("1")),
            goJson.Replace("2026-10-17T09:00:00+09:00", "not-a-date")
        })
        {
            Assert.ThrowsAny<Exception>(() => OpenCodeGoUsage.Parse(invalid, goFetched));
        }
    }
}
