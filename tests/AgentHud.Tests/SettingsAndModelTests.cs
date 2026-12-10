using System.Text.Json;
using AgentHud.Discovery;
using AgentHud.Models;
using AgentHud.Settings;

namespace AgentHud.Tests;

public sealed class SettingsAndModelTests
{
    [Fact]
    public void PlacementJsonRoundTripsLegacySchema()
    {
        var legacyJson = """
        {
          "Left": 120.5, "Top": 40, "Width": 340, "Height": 260,
          "ShowWaitingSymbols": true, "CodexActiveMinutes": 15,
          "AutoResume": true, "ResumePrompt": "continue pls",
          "NotifyLimitReset": false, "NotifyVisibleOnly": false,
          "ClaudeBudget5h": 12.5, "ClaudeBudgetWeek": 80,
          "ClaudeOrgId": "org-1",
          "CompleteSound": "Off", "CompleteSoundFile": "a.wav",
          "AskSound": "File", "AskSoundFile": "b.wav",
          "CompleteSoundEnabled": true, "AskSoundEnabled": true,
          "Language": "ko", "OpenCodeWorkspaceId": "ws-1",
          "ClaudeLinkEnabled": false, "ClaudeApiEnabled": true,
          "AutoUpdateCheck": false, "ShowPaceMarker": false,
          "DiscordEnabled": true, "DiscordNotifyAsk": false, "DiscordNotifyComplete": true,
          "NotificationsEnabled": false,
          "RemoteControlOnWake": true, "RemoteControlPort": 9999, "RemoteControlPassword": "AA:BB:CC:DD",
          "PaseoMode": "Paseo", "PillOnlyWhenPaseoMinimized": true
        }
        """;

        var loaded = PlacementJsonStore.Deserialize(legacyJson)!;
        Assert.Equal(120.5, loaded.Window.Left);
        Assert.Equal(40, loaded.Window.Top);
        Assert.Equal(340, loaded.Window.Width);
        Assert.Equal(260, loaded.Window.Height);
        Assert.Equal("ko", loaded.Display.Language);
        Assert.True(loaded.Display.ShowWaitingSymbols);
        Assert.False(loaded.Display.ShowPaceMarker);
        Assert.Equal(15, loaded.Display.CodexActiveMinutes);
        // Legacy "Off" migrates to disabled + default sound key
        Assert.False(loaded.Sounds.Complete.Enabled);
        Assert.Equal("Asterisk", loaded.Sounds.Complete.Key);
        Assert.Equal("a.wav", loaded.Sounds.Complete.FilePath);
        Assert.True(loaded.Sounds.Ask.Enabled);
        Assert.Equal("File", loaded.Sounds.Ask.Key);
        Assert.Equal("b.wav", loaded.Sounds.Ask.FilePath);
        Assert.False(loaded.Notifications.Enabled);
        Assert.False(loaded.Notifications.NotifyLimitReset);
        Assert.False(loaded.Notifications.NotifyVisibleOnly);
        Assert.True(loaded.Notifications.DiscordEnabled);
        Assert.False(loaded.Notifications.DiscordNotifyAsk);
        Assert.True(loaded.Notifications.DiscordNotifyComplete);
        Assert.True(loaded.Automation.AutoResume);
        Assert.Equal("continue pls", loaded.Automation.CustomResumePrompt);
        Assert.True(loaded.Automation.RemoteControlOnWake);
        Assert.Equal(9999, loaded.Automation.RemoteControlPort);
        Assert.Equal("AA:BB:CC:DD", loaded.Automation.RemoteControlPassword);
        Assert.False(loaded.Automation.AutoUpdateCheck);
        Assert.Equal(12.5, loaded.Usage.ClaudeBudget5h);
        Assert.Equal(80, loaded.Usage.ClaudeBudgetWeek);
        Assert.Equal("org-1", loaded.Usage.ClaudeOrgId);
        Assert.False(loaded.Usage.ClaudeLinkEnabled);
        Assert.True(loaded.Usage.ClaudeApiEnabled);
        Assert.Equal("ws-1", loaded.Usage.OpenCodeWorkspaceId);
        Assert.Equal(PaseoMode.Paseo, loaded.Paseo.Mode);
        Assert.True(loaded.Paseo.PillOnlyWhenPaseoMinimized);

        var reserialized = PlacementJsonStore.Serialize(loaded);
        using var doc = JsonDocument.Parse(reserialized);
        Assert.Equal("Paseo", doc.RootElement.GetProperty("PaseoMode").GetString());
        Assert.Equal(120.5, doc.RootElement.GetProperty("Left").GetDouble());

        var roundTripped = PlacementJsonStore.Deserialize(reserialized);
        Assert.Equal(loaded, roundTripped);
    }

    [Fact]
    public void OpenTargetResolvesConsistentlyPerAgent()
    {
        var claude = new AgentSession { Id = "claude:abc", AgentType = AgentType.ClaudeCode, ProjectPath = @"C:\repo" };
        Assert.Equal(new OpenTarget.VsCodeConversation(@"C:\repo", "vscode://anthropic.claude-code/open?session=abc"), claude.ResolveOpenTarget());

        var cursor = new AgentSession { Id = "cursor:c1", AgentType = AgentType.Cursor, WorktreePath = @"C:\wt", ProjectPath = @"C:\repo" };
        Assert.Equal(new OpenTarget.CursorProject(@"C:\wt"), cursor.ResolveOpenTarget());

        var paseo = new AgentSession { Id = "paseo:p1", PaseoAgentId = "p1", AgentType = AgentType.ClaudeCode, ProjectPath = @"C:\repo" };
        Assert.Equal(new OpenTarget.PaseoAgent("p1"), paseo.ResolveOpenTarget());

        var agyCli = new AgentSession { Id = "antigravity:g1", AgentType = AgentType.Antigravity, ProjectPath = @"C:\repo", SupportsConversationUri = false };
        Assert.Equal(new OpenTarget.VsCodeProject(@"C:\repo"), agyCli.ResolveOpenTarget());

        var agyVsc = agyCli with { SupportsConversationUri = true };
        Assert.Equal(new OpenTarget.VsCodeConversation(@"C:\repo", "vscode://google.google-antigravity/open-conversation?cascadeId=g1"), agyVsc.ResolveOpenTarget());

        var pathless = new AgentSession { Id = "claude:abc", AgentType = AgentType.ClaudeCode };
        Assert.Null(pathless.ResolveOpenTarget());
    }
}
