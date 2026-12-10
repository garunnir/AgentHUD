using System.Text.Json;
using AgentHud.Discovery;
using AgentHud.Models;
using Microsoft.Data.Sqlite;

namespace AgentHud.Tests;

public sealed class CursorTests
{
    [Fact]
    public async Task DiscoveryAndStateMapping()
    {
        using var cursorAppData = new TempDir("cursor");
        var cursorClock = new TestTimeProvider();
        var cursorProvider = new CursorProvider(cursorAppData, cursorClock);
        Assert.Empty(await cursorProvider.DiscoverAsync(CancellationToken.None));

        var cursorRoot = Path.Combine(cursorAppData, "Cursor", "User", "globalStorage");
        Directory.CreateDirectory(cursorRoot);
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(cursorRoot, "state.vscdb"), Pooling = false }.ToString());
        await db.OpenAsync();

        async Task Exec(string sql, params (string Name, object Value)[] args)
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = sql;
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
        Assert.Equal(2, found.Count);
        var live = found.Single(x => x.Id == "cursor:" + liveId);
        Assert.Equal(AgentType.Cursor, live.AgentType);
        Assert.Equal("Cursor", live.DisplayName);
        Assert.Equal(AgentState.Working, live.State);
        Assert.Equal("Live chat", live.SessionTitle);
        Assert.Equal(@"C:\repo", live.WorktreePath);
        Assert.Equal(AgentState.Completed, found.Single(x => x.Id == "cursor:" + doneId).State);
        Assert.Null(new AutoResumer(cursorAppData, cursorAppData).CreateStartInfo(live));

        using var genDoc = JsonDocument.Parse("""{"status":"none","generatingBubbleIds":["b1"],"hasBlockingPendingActions":false}""");
        Assert.Equal(AgentState.Working, CursorProvider.MapState(genDoc.RootElement, cursorClock.Now.UtcDateTime));
        using var blockDoc = JsonDocument.Parse("""{"status":"none","hasBlockingPendingActions":true}""");
        Assert.Equal(AgentState.WaitingForApproval, CursorProvider.MapState(blockDoc.RootElement, cursorClock.Now.UtcDateTime));
        using var unfinishedDoc = JsonDocument.Parse($"{{\"status\":\"aborted\",\"unfinishedRunAt\":{cursorClock.Now.ToUnixTimeMilliseconds()}}}");
        Assert.Equal(AgentState.Working, CursorProvider.MapState(unfinishedDoc.RootElement, cursorClock.Now.UtcDateTime));

        cursorClock.Now = cursorClock.Now.AddHours(2);
        Assert.Empty(await cursorProvider.DiscoverAsync(CancellationToken.None));
    }

    [Fact]
    public void UsageParsing()
    {
        var fetched = new DateTime(2026, 10, 16, 0, 0, 0, DateTimeKind.Utc);
        var json = """{"billingCycleEnd":"1785957659000","planUsage":{"autoPercentUsed":3.9,"apiPercentUsed":2.6,"totalPercentUsed":3.7,"includedSpend":1288,"totalSpend":1288,"limit":2000}}""";
        var usage = CursorUsage.Parse(json, fetched);
        Assert.Equal(3.9, usage.Auto!.UsedPercent);
        Assert.Equal(2.6, usage.Api!.UsedPercent);
        Assert.Equal(64.4, usage.Plan!.UsedPercent);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1785957659000).UtcDateTime, usage.Auto.ResetsAt);
        Assert.Equal(fetched, usage.FetchedAt);

        var spendOnly = CursorUsage.Parse("""{"billingCycleEnd":1785957659000,"planUsage":{"totalSpend":500,"limit":1000}}""", fetched);
        Assert.Equal(50, spendOnly.Plan!.UsedPercent);
        Assert.Null(spendOnly.Auto);

        var noSpend = CursorUsage.Parse("""{"billingCycleEnd":1785957659000,"planUsage":{"autoPercentUsed":10,"apiPercentUsed":1,"totalPercentUsed":9}}""", fetched);
        Assert.Null(noSpend.Plan);
        Assert.Equal(10, noSpend.Auto!.UsedPercent);

        foreach (var invalid in new[] { "{}", "{broken", """{"planUsage":{}}""" })
            Assert.ThrowsAny<Exception>(() => CursorUsage.Parse(invalid, fetched));
    }
}
