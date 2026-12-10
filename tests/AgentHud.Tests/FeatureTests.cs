using System.Diagnostics;
using System.Globalization;
using System.Net;
using AgentHud.Discovery;
using AgentHud.Models;

namespace AgentHud.Tests;

public sealed class FeatureTests
{
    [Fact]
    public void MemoStorePersistsAndNormalizesPaths()
    {
        using var dir = new TempDir("memos");
        var memoPath = Path.Combine(dir, "memos.json");
        var memos = new MemoStore(memoPath);
        var changes = 0;
        memos.Changed += (_, _) => changes++;
        memos.SetGlobal("todo");
        memos.SetProject(@"C:\Repo\", "project note");
        Assert.True(memos.HasProject(@"c:\repo"));
        Assert.Equal("project note", memos.GetProject(@"C:\Repo"));
        Assert.False(memos.HasProject(@"C:\other"));
        Assert.False(memos.HasProject(null));

        memos.SetGlobal("todo");
        Assert.Equal(2, changes);

        var reloaded = new MemoStore(memoPath);
        Assert.Equal("todo", reloaded.Global);
        Assert.Equal("project note", reloaded.GetProject(@"c:\REPO"));

        reloaded.SetProject(@"C:\Repo", "  ");
        Assert.False(new MemoStore(memoPath).HasProject(@"C:\Repo"));
    }

    [Fact]
    public void RateLimitParserHandlesAllFormats()
    {
        var seoul = TimeZoneInfo.FindSystemTimeZoneById("Asia/Seoul");
        var limitEvent = new DateTime(2026, 9, 29, 5, 29, 3, DateTimeKind.Utc); // 14:29 KST
        Assert.Equal(new DateTime(2026, 9, 29, 7, 34, 0, DateTimeKind.Utc), RateLimitParser.ParseReset("You've hit your usage limit. ... or try again at 4:34 PM.", limitEvent, seoul));
        Assert.Equal(new DateTime(2026, 9, 30, 4, 5, 0, DateTimeKind.Utc), RateLimitParser.ParseReset("try again at 1:05 PM.", limitEvent, seoul));
        Assert.Equal(new DateTime(2026, 9, 29, 6, 0, 0, DateTimeKind.Utc), RateLimitParser.ParseReset("You've hit your limit · resets 3pm (Asia/Seoul)", limitEvent));
        Assert.Equal(new DateTime(2026, 10, 3, 7, 30, 0, DateTimeKind.Utc), RateLimitParser.ParseReset("Weekly limit reached ∙ resets Oct 3, 4:30pm", limitEvent, seoul));
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1790686347).UtcDateTime, RateLimitParser.ParseReset("Claude AI usage limit reached|1790686347", limitEvent));
        Assert.Equal(limitEvent.AddMinutes(135), RateLimitParser.ParseReset("try again in 2 hours 15 minutes", limitEvent));
        Assert.Null(RateLimitParser.ParseReset("Credit balance is too low", limitEvent));
        Assert.False(RateLimitParser.LooksLikeUsageLimit("Credit balance is too low"));
    }

    [Fact]
    public async Task AutoResumerAndRateLimitNotifier()
    {
        using var limitHome = new TempDir("resume");
        var threadId = Guid.NewGuid().ToString();
        var claudeId = Guid.NewGuid().ToString();
        var fakeCodex = Path.Combine(limitHome, ".vscode", "extensions", "openai.chatgpt-1.0.0-win32-x64", "bin", "windows-x86_64", "codex.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(fakeCodex)!);
        await File.WriteAllTextAsync(fakeCodex, "");

        var resumeClock = new TestTimeProvider();
        var launches = new List<(string Id, ProcessStartInfo Info, string Prompt)>();
        var resumer = new AutoResumer(limitHome, limitHome, resumeClock, (session, info, prompt) => { launches.Add((session.Id, info, prompt)); return true; });
        var due = new AgentSession { Id = $"codex:{threadId}", AgentType = AgentType.Codex, ProjectPath = limitHome, RateLimitResetAt = resumeClock.Now.UtcDateTime.AddMinutes(-2) };

        resumer.Check([due]);
        Assert.Empty(launches);

        resumer.Enabled = true;
        resumer.Check([due with { RateLimitResetAt = resumeClock.Now.UtcDateTime.AddSeconds(-30) }]);
        Assert.Empty(launches);

        resumer.Check([due, due with { Id = "codex:child", ParentSessionId = due.Id }, due with { Id = "codex:old", RateLimitResetAt = resumeClock.Now.UtcDateTime.AddHours(-2) }]);
        resumer.Check([due]);
        Assert.Single(launches);
        Assert.Equal(due.Id, launches[0].Id);
        Assert.Equal(["exec", "resume", "--skip-git-repo-check", "-c", "sandbox_mode=workspace-write", threadId, "-"], launches[0].Info.ArgumentList.SkipWhile(x => x != "exec"));
        Assert.Equal(limitHome.Path, launches[0].Info.WorkingDirectory);
        Assert.Equal(AutoResumer.DefaultPrompt, launches[0].Prompt);

        resumer.Check([due with { RateLimitResetAt = resumeClock.Now.UtcDateTime.AddMinutes(-3) }]);
        Assert.Equal(2, launches.Count);

        var notifier = new RateLimitNotifier(resumeClock);
        Assert.Empty(notifier.TakeDue([due with { RateLimitResetAt = resumeClock.Now.UtcDateTime.AddMinutes(1) }]));
        Assert.Equal([due.Id], notifier.TakeDue([due, due with { Id = "codex:child", ParentSessionId = due.Id }, due with { Id = "codex:old", RateLimitResetAt = resumeClock.Now.UtcDateTime.AddHours(-2) }]).Select(x => x.Id));
        Assert.Empty(notifier.TakeDue([due]));
        notifier.Enabled = false;
        Assert.Empty(notifier.TakeDue([due with { RateLimitResetAt = resumeClock.Now.UtcDateTime.AddMinutes(-5) }]));

        var claudeInfo = resumer.CreateStartInfo(new AgentSession { Id = $"claude:{claudeId}", AgentType = AgentType.ClaudeCode, ProjectPath = limitHome });
        if (claudeInfo is not null)
            Assert.Equal(["--resume", claudeId, "-p", "--permission-mode", "acceptEdits"], claudeInfo.ArgumentList.SkipWhile(x => x != "--resume"));
        Assert.Null(resumer.CreateStartInfo(due with { Id = "codex:not-a-guid & calc" }));

        var promptResumer = new AutoResumer(Path.GetTempPath(), Path.GetTempPath());
        promptResumer.Prompt = "사용량 한도로 중단됐던 작업을 이어서 진행해 주세요.";
        Assert.Null(promptResumer.CustomPrompt);
        Assert.Equal(AutoResumer.DefaultPrompt, promptResumer.Prompt);
        promptResumer.Prompt = "keep going";
        Assert.Equal("keep going", promptResumer.CustomPrompt);
    }

    [Fact]
    public void LocalizationTableFallbackAndSelection()
    {
        var locTable = "# comment\nkey\ten\tko\tja\nLanguage.Name\tEnglish\t한국어\t日本語\nA\tHello\t안녕\t\nB\tOnly English\t\t\nC\tLine\\nBreak\t\t\n";
        var korean = new Loc(new CultureInfo("ko-KR"), new StringReader(locTable));
        Assert.Equal("안녕", korean["A"]);
        Assert.Equal("Only English", korean["B"]);
        Assert.Equal("Missing", korean["Missing"]);
        Assert.Equal("Line\nBreak", korean["C"]);

        var french = new Loc(new CultureInfo("fr-FR"), new StringReader(locTable));
        Assert.Equal("Hello", french["A"]);
        french.Language = "ko";
        Assert.Equal("안녕", french["A"]);
        Assert.Equal("Only English", french["B"]);

        korean.Language = "en";
        Assert.Equal("Hello", korean["A"]);
        korean.Language = "xx";
        Assert.Equal(Loc.Auto, korean.Language);
        Assert.Equal("안녕", korean["A"]);
        Assert.Equal(["English", "한국어", "日本語"], french.Languages.Select(x => x.Name));
        Assert.NotEqual("Settings.Title", Loc.Instance["Settings.Title"]);
        Assert.NotEqual("Language.Name", Loc.Instance["Language.Name"]);
    }

    [Fact]
    public async Task MagicPacketAndRemoteControlLauncher()
    {
        byte[] mac = [0x01, 0x23, 0x45, 0x67, 0x89, 0xAB];
        byte[] Packet(byte[] target, byte[]? tail = null, int prefix = 0) =>
            [.. new byte[prefix], .. Enumerable.Repeat((byte)0xFF, 6), .. Enumerable.Range(0, 16).SelectMany(_ => target), .. tail ?? []];

        Assert.True(MagicPacketListener.IsMagicPacket(Packet(mac), [mac]));
        Assert.True(MagicPacketListener.IsMagicPacket(Packet(mac, prefix: 14), [[9, 9, 9, 9, 9, 9], mac]));
        Assert.False(MagicPacketListener.IsMagicPacket(Packet([1, 2, 3, 4, 5, 6]), [mac]));
        Assert.False(MagicPacketListener.IsMagicPacket(Packet(mac)[..^1], [mac]));

        Assert.True(MagicPacketListener.TryParsePassword("aa-bb:cc dd", out var pw4));
        Assert.Equal(new byte[] { 0xAA, 0xBB, 0xCC, 0xDD }, pw4);
        Assert.True(MagicPacketListener.TryParsePassword(" ", out var noPw));
        Assert.Null(noPw);
        Assert.False(MagicPacketListener.TryParsePassword("12-34-5", out _));
        Assert.False(MagicPacketListener.TryParsePassword("zz-zz-zz-zz", out _));

        Assert.True(MagicPacketListener.IsMagicPacket(Packet(mac, pw4), [mac], pw4));
        Assert.False(MagicPacketListener.IsMagicPacket(Packet(mac), [mac], pw4));
        Assert.False(MagicPacketListener.IsMagicPacket(Packet(mac, [0xAA, 0xBB, 0xCC, 0x00]), [mac], pw4));

        using var rcHome = new TempDir("rc");
        var fakeClaude = Path.Combine(rcHome, ".vscode", "extensions", "anthropic.claude-code-1.0.0", "resources", "native-binary", "claude.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(fakeClaude)!);
        await File.WriteAllTextAsync(fakeClaude, "");

        var rcClock = new TestTimeProvider();
        var rc = new RemoteControlLauncher(rcHome, rcHome, rcClock);
        var latestId = Guid.NewGuid();
        var latest = new AgentSession { Id = $"claude:{latestId}", AgentType = AgentType.ClaudeCode, ProjectPath = rcHome, LastActivityAt = DateTime.UtcNow };
        var picked = RemoteControlLauncher.PickTarget([
            latest with { Id = $"claude:{Guid.NewGuid()}", LastActivityAt = DateTime.UtcNow.AddHours(-1) }, latest,
            latest with { Id = $"codex:{Guid.NewGuid()}", AgentType = AgentType.Codex, LastActivityAt = DateTime.UtcNow.AddHours(1) },
            latest with { Id = $"claude:{Guid.NewGuid()}", ParentSessionId = latest.Id, LastActivityAt = DateTime.UtcNow.AddHours(1) },
            latest with { Id = $"claude:{Guid.NewGuid()}", ProjectPath = Path.Combine(rcHome, "missing"), LastActivityAt = DateTime.UtcNow.AddHours(1) }]);
        Assert.Equal(latest.Id, picked?.Id);

        var continueInfo = rc.CreateStartInfo(latest, fork: false)!;
        var forkInfo = rc.CreateStartInfo(latest, fork: true)!;
        Assert.Equal(["remote-control", "-c"], continueInfo.ArgumentList.SkipWhile(x => x != "remote-control"));
        Assert.Equal(rcHome.Path, continueInfo.WorkingDirectory);
        Assert.False(continueInfo.CreateNoWindow);
        Assert.Equal(["--resume", latestId.ToString(), "--fork-session", "--remote-control"], forkInfo.ArgumentList.SkipWhile(x => x != "--resume"));

        Assert.False(rc.TryBegin());
        rc.Enabled = true;
        Assert.True(rc.TryBegin());
        Assert.False(rc.TryBegin());
        rcClock.Now += RemoteControlLauncher.Cooldown;
        Assert.True(rc.TryBegin());
    }

    [Fact]
    public void UpdateCheckerSelection()
    {
        var releaseJson = """
        {"tag_name":"v0.15.0","prerelease":false,"draft":false,"html_url":"https://github.com/garunnir/AgentHUD/releases/tag/v0.15.0","assets":[
         {"name":"AgentHud-v0.15.0-win-x64-self-contained.zip","browser_download_url":"https://example/sc.zip","digest":"sha256:ABC"},
         {"name":"AgentHud-v0.15.0-win-x64.zip","browser_download_url":"https://example/fd.zip","digest":"sha256:DEF"}]}
        """;
        var fdUpdate = UpdateChecker.Pick(releaseJson, new Version(0, 14, 1, 0), "-win-x64.zip");
        Assert.NotNull(fdUpdate);
        Assert.Equal("https://example/fd.zip", fdUpdate.AssetUrl);
        Assert.Equal("def", fdUpdate.Sha256);
        Assert.Equal("v0.15.0", fdUpdate.Tag);

        Assert.Equal("https://example/sc.zip", UpdateChecker.Pick(releaseJson, new Version(0, 14, 1), "-win-x64-self-contained.zip")?.AssetUrl);
        Assert.Null(UpdateChecker.Pick(releaseJson, new Version(0, 15, 0, 0), "-win-x64.zip"));
        Assert.Null(UpdateChecker.Pick(releaseJson, new Version(0, 16, 0), "-win-x64.zip"));
        Assert.Null(UpdateChecker.Pick(releaseJson.Replace("\"prerelease\":false", "\"prerelease\":true"), new Version(0, 14, 1), "-win-x64.zip"));
        Assert.Null(UpdateChecker.Pick(releaseJson, new Version(0, 14, 1), "-macos-arm64.zip"));
        Assert.Null(UpdateChecker.ParseTag("v1.2.0-beta"));
        Assert.True(UpdateChecker.ParseTag("v0.10.0") > UpdateChecker.ParseTag("v0.9.3"));
    }

    [Fact]
    public async Task DiscordNotifierAndTurnTimer()
    {
        Assert.True(DiscordNotifier.IsValidWebhookUrl("https://discord.com/api/webhooks/123456789/abc-DEF_123"));
        Assert.True(DiscordNotifier.IsValidWebhookUrl("https://ptb.discord.com/api/webhooks/1/a"));
        Assert.False(DiscordNotifier.IsValidWebhookUrl("http://discord.com/api/webhooks/1/a"));
        Assert.False(DiscordNotifier.IsValidWebhookUrl("https://evil.example/api/webhooks/1/a"));
        Assert.False(DiscordNotifier.IsValidWebhookUrl("https://discord.com.evil.example/api/webhooks/1/a"));
        Assert.False(DiscordNotifier.IsValidWebhookUrl(null));

        var discordSession = new AgentSession { Id = "claude:d", AgentType = AgentType.ClaudeCode, ProjectPath = Path.Combine(Path.GetTempPath(), "my_proj*") };
        var discord = new DiscordNotifier { NotifyAsk = false };
        Assert.Null(discord.BuildLine(discordSession, AgentState.WaitingForInput));
        Assert.Null(discord.BuildLine(discordSession, AgentState.Working));
        var doneLine = discord.BuildLine(discordSession, AgentState.Completed);
        Assert.NotNull(doneLine);
        Assert.Contains(@"my\_proj\*", doneLine);
        Assert.DoesNotContain(Path.GetTempPath(), doneLine);

        var discordHandler = new CaptureHandler();
        var sender = new DiscordNotifier(new HttpClient(discordHandler)) { Enabled = true, WebhookUrl = "https://discord.com/api/webhooks/1/token" };
        Assert.True(await sender.NotifyAsync([(discordSession, AgentState.Completed, null), (discordSession with { Id = "claude:e" }, AgentState.WaitingForApproval, null)]));
        Assert.Single(discordHandler.Bodies);
        Assert.Contains("allowed_mentions", discordHandler.Bodies[0]);
        Assert.Contains("\"parse\":[]", discordHandler.Bodies[0]);

        sender.Enabled = false;
        Assert.False(await sender.NotifyAsync([(discordSession, AgentState.Completed, null)]));
        Assert.Single(discordHandler.Bodies);

        using var discordLogDir = new TempDir("discord");
        discordHandler.Status = HttpStatusCode.TooManyRequests;
        sender.Enabled = true;
        sender.LogDirectory = discordLogDir;
        Assert.False(await sender.SendAsync("x"));
        Assert.Contains("FAILED 429", File.ReadAllText(Path.Combine(discordLogDir, "discord.log")));

        var elapsedLine = discord.BuildLine(discordSession, AgentState.Completed, TimeSpan.FromSeconds(754));
        Assert.NotNull(elapsedLine);
        Assert.Contains(DiscordNotifier.FormatDuration(TimeSpan.FromSeconds(754)), elapsedLine);
        Assert.Equal(discord.BuildLine(discordSession, AgentState.Completed), discord.BuildLine(discordSession, AgentState.Completed, null));
        Assert.Equal(Loc.F("Duration.MinutesSeconds", 12, 34), DiscordNotifier.FormatDuration(TimeSpan.FromSeconds(754)));
        Assert.Equal(Loc.F("Usage.ResetHoursMinutes", 2, 5), DiscordNotifier.FormatDuration(TimeSpan.FromMinutes(125)));
        Assert.Equal(Loc.F("Duration.Seconds", 9), DiscordNotifier.FormatDuration(TimeSpan.FromSeconds(9)));

        var turnClock = new TestTimeProvider();
        var turns = new TurnTimer(turnClock);
        Assert.Null(turns.Observe("a", AgentState.Working));
        turnClock.Now += TimeSpan.FromMinutes(3);
        turns.Observe("a", AgentState.WaitingForApproval);
        turnClock.Now += TimeSpan.FromMinutes(2);
        turns.Observe("a", AgentState.Working);
        Assert.Equal(TimeSpan.FromMinutes(5), turns.Observe("a", AgentState.Completed));
        Assert.Null(turns.Observe("a", AgentState.Completed));

        turns.Observe("b", AgentState.Working, record: false);
        Assert.Null(turns.Observe("b", AgentState.Completed));

        turns.Observe("c", AgentState.Working);
        turns.Observe("c", AgentState.RateLimited);
        turns.Observe("c", AgentState.Working);
        turnClock.Now += TimeSpan.FromMinutes(1);
        Assert.Equal(TimeSpan.FromMinutes(1), turns.Observe("c", AgentState.Completed));

        turns.Observe("d", AgentState.Working);
        turnClock.Now += TimeSpan.FromMinutes(2);
        turns.Observe("d", AgentState.Monitoring);
        turnClock.Now += TimeSpan.FromMinutes(4);
        turns.Observe("d", AgentState.Working);
        turnClock.Now += TimeSpan.FromMinutes(1);
        Assert.Equal(TimeSpan.FromMinutes(7), turns.Observe("d", AgentState.Completed));
    }
}
