using System.Text.Json;
using AgentHud.Discovery;

namespace AgentHud.Settings;

public sealed record WindowSettings(double? Left = null, double? Top = null, double Width = 280, double Height = 220);

public sealed record DisplaySettings(
    string Language = Loc.Auto,
    bool ShowWaitingSymbols = false,
    bool ShowPaceMarker = true,
    int CodexActiveMinutes = 5);

public sealed record SoundSlotSettings(bool Enabled = true, string Key = "Asterisk", string FilePath = "");

public sealed record SoundSettings(
    SoundSlotSettings Complete,
    SoundSlotSettings Ask)
{
    public static SoundSettings Default { get; } = new(
        new SoundSlotSettings(true, "Asterisk", ""),
        new SoundSlotSettings(true, "Exclamation", ""));
}

public sealed record NotificationSettings(
    bool Enabled = true,
    bool NotifyLimitReset = true,
    bool NotifyVisibleOnly = true,
    bool DiscordEnabled = false,
    bool DiscordNotifyAsk = true,
    bool DiscordNotifyComplete = true);

public sealed record AutomationSettings(
    bool AutoResume = false,
    string? CustomResumePrompt = null,
    bool RemoteControlOnWake = false,
    int RemoteControlPort = 9,
    string RemoteControlPassword = "",
    bool AutoUpdateCheck = true);

public sealed record UsageSettings(
    double ClaudeBudget5h = 0,
    double ClaudeBudgetWeek = 0,
    string ClaudeOrgId = "",
    bool? ClaudeLinkEnabled = null,
    bool? ClaudeApiEnabled = null,
    string OpenCodeWorkspaceId = "");

public sealed record PaseoSettings(
    PaseoMode Mode = PaseoMode.Auto,
    bool PillOnlyWhenPaseoMinimized = false);

public sealed record AppSettings(
    WindowSettings Window,
    DisplaySettings Display,
    SoundSettings Sounds,
    NotificationSettings Notifications,
    AutomationSettings Automation,
    UsageSettings Usage,
    PaseoSettings Paseo)
{
    public static AppSettings Default { get; } = new(
        new WindowSettings(),
        new DisplaySettings(),
        SoundSettings.Default,
        new NotificationSettings(),
        new AutomationSettings(),
        new UsageSettings(),
        new PaseoSettings());
}

// 기존 placement.json의 평면 JSON 포맷을 그대로 읽고 써서 기존 사용자 설정과 100% 호환 유지
public static class PlacementJsonStore
{
    private const string LegacyOffSound = "Off";

    public static (AppSettings Settings, bool LoadedFromFile) Load(string path)
    {
        try
        {
            if (!File.Exists(path)) return (AppSettings.Default, false);
            return Deserialize(File.ReadAllText(path)) is { } settings
                ? (settings, true)
                : (AppSettings.Default, false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return (AppSettings.Default, false);
        }
    }

    public static AppSettings? Deserialize(string json)
    {
        var dto = JsonSerializer.Deserialize<LegacyPlacementDto>(json);
        if (dto is null) return null;

        var mode = Enum.TryParse<PaseoMode>(dto.PaseoMode, out var parsedMode) ? parsedMode : PaseoMode.Auto;
        var completeEnabled = dto.CompleteSoundEnabled && dto.CompleteSound != LegacyOffSound;
        var completeKey = string.IsNullOrEmpty(dto.CompleteSound) || dto.CompleteSound == LegacyOffSound ? "Asterisk" : dto.CompleteSound;
        var askEnabled = dto.AskSoundEnabled && dto.AskSound != LegacyOffSound;
        var askKey = string.IsNullOrEmpty(dto.AskSound) || dto.AskSound == LegacyOffSound ? "Exclamation" : dto.AskSound;

        return new AppSettings(
            new WindowSettings(
                double.IsFinite(dto.Left) ? dto.Left : null,
                double.IsFinite(dto.Top) ? dto.Top : null,
                double.IsFinite(dto.Width) && dto.Width > 0 ? dto.Width : 280,
                double.IsFinite(dto.Height) && dto.Height > 0 ? dto.Height : 220),
            new DisplaySettings(
                dto.Language ?? Loc.Auto,
                dto.ShowWaitingSymbols,
                dto.ShowPaceMarker,
                Math.Clamp(dto.CodexActiveMinutes, 1, 1440)),
            new SoundSettings(
                new SoundSlotSettings(completeEnabled, completeKey, dto.CompleteSoundFile ?? ""),
                new SoundSlotSettings(askEnabled, askKey, dto.AskSoundFile ?? "")),
            new NotificationSettings(
                dto.NotificationsEnabled,
                dto.NotifyLimitReset,
                dto.NotifyVisibleOnly,
                dto.DiscordEnabled,
                dto.DiscordNotifyAsk,
                dto.DiscordNotifyComplete),
            new AutomationSettings(
                dto.AutoResume,
                dto.ResumePrompt,
                dto.RemoteControlOnWake,
                Math.Clamp(dto.RemoteControlPort, 1, 65535),
                dto.RemoteControlPassword ?? "",
                dto.AutoUpdateCheck),
            new UsageSettings(
                Math.Max(0, dto.ClaudeBudget5h),
                Math.Max(0, dto.ClaudeBudgetWeek),
                dto.ClaudeOrgId ?? "",
                dto.ClaudeLinkEnabled,
                dto.ClaudeApiEnabled,
                dto.OpenCodeWorkspaceId ?? ""),
            new PaseoSettings(
                mode,
                dto.PillOnlyWhenPaseoMinimized));
    }

    public static string Serialize(AppSettings settings)
    {
        var dto = new LegacyPlacementDto(
            Left: settings.Window.Left ?? 0,
            Top: settings.Window.Top ?? 0,
            Width: settings.Window.Width,
            Height: settings.Window.Height,
            ShowWaitingSymbols: settings.Display.ShowWaitingSymbols,
            CodexActiveMinutes: settings.Display.CodexActiveMinutes,
            AutoResume: settings.Automation.AutoResume,
            ResumePrompt: settings.Automation.CustomResumePrompt,
            NotifyLimitReset: settings.Notifications.NotifyLimitReset,
            NotifyVisibleOnly: settings.Notifications.NotifyVisibleOnly,
            ClaudeBudget5h: settings.Usage.ClaudeBudget5h,
            ClaudeBudgetWeek: settings.Usage.ClaudeBudgetWeek,
            ClaudeOrgId: settings.Usage.ClaudeOrgId,
            CompleteSound: settings.Sounds.Complete.Key,
            CompleteSoundFile: settings.Sounds.Complete.FilePath,
            AskSound: settings.Sounds.Ask.Key,
            AskSoundFile: settings.Sounds.Ask.FilePath,
            CompleteSoundEnabled: settings.Sounds.Complete.Enabled,
            AskSoundEnabled: settings.Sounds.Ask.Enabled,
            Language: settings.Display.Language,
            OpenCodeWorkspaceId: settings.Usage.OpenCodeWorkspaceId,
            ClaudeLinkEnabled: settings.Usage.ClaudeLinkEnabled,
            ClaudeApiEnabled: settings.Usage.ClaudeApiEnabled,
            AutoUpdateCheck: settings.Automation.AutoUpdateCheck,
            ShowPaceMarker: settings.Display.ShowPaceMarker,
            DiscordEnabled: settings.Notifications.DiscordEnabled,
            DiscordNotifyAsk: settings.Notifications.DiscordNotifyAsk,
            DiscordNotifyComplete: settings.Notifications.DiscordNotifyComplete,
            NotificationsEnabled: settings.Notifications.Enabled,
            RemoteControlOnWake: settings.Automation.RemoteControlOnWake,
            RemoteControlPort: settings.Automation.RemoteControlPort,
            RemoteControlPassword: settings.Automation.RemoteControlPassword.Length == 0 ? null : settings.Automation.RemoteControlPassword,
            PaseoMode: settings.Paseo.Mode.ToString(),
            PillOnlyWhenPaseoMinimized: settings.Paseo.PillOnlyWhenPaseoMinimized);
        return JsonSerializer.Serialize(dto);
    }

    public static void Save(string path, AppSettings settings)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, Serialize(settings));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private sealed record LegacyPlacementDto(
        double Left = 0,
        double Top = 0,
        double Width = 280,
        double Height = 220,
        bool ShowWaitingSymbols = false,
        int CodexActiveMinutes = 5,
        bool AutoResume = false,
        string? ResumePrompt = null,
        bool NotifyLimitReset = true,
        bool NotifyVisibleOnly = true,
        double ClaudeBudget5h = 0,
        double ClaudeBudgetWeek = 0,
        string? ClaudeOrgId = null,
        string CompleteSound = "Asterisk",
        string? CompleteSoundFile = null,
        string AskSound = "Exclamation",
        string? AskSoundFile = null,
        bool CompleteSoundEnabled = true,
        bool AskSoundEnabled = true,
        string? Language = null,
        string? OpenCodeWorkspaceId = null,
        bool? ClaudeLinkEnabled = null,
        bool? ClaudeApiEnabled = null,
        bool AutoUpdateCheck = true,
        bool ShowPaceMarker = true,
        bool DiscordEnabled = false,
        bool DiscordNotifyAsk = true,
        bool DiscordNotifyComplete = true,
        bool NotificationsEnabled = true,
        bool RemoteControlOnWake = false,
        int RemoteControlPort = 9,
        string? RemoteControlPassword = null,
        string? PaseoMode = null,
        bool PillOnlyWhenPaseoMinimized = false);
}
