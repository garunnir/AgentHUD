using System.Collections.ObjectModel;
using System.Windows;
using AgentHud.Discovery;
using AgentHud.Sessions;

namespace AgentHud.ViewModels;

// SettingsWindow 전용 바인딩 ViewModel (MainWindow 캐스팅 없이 모든 설정·액션을 캡슐화)
public sealed class SettingsViewModel : ObservableObject
{
    private readonly HudApplication _app;
    private string _claudeDetectedAccount = "";

    public SettingsViewModel(HudApplication app) => _app = app;

    public ObservableCollection<ClaudeApiAccount> ClaudeApiAccounts { get; } = [];

    public string UiLanguage
    {
        get => Loc.Instance.Language;
        set => _app.SetLanguage(value ?? Loc.Auto);
    }

    public bool ShowWaitingSymbols
    {
        get => _app.ShowWaitingSymbols;
        set => _app.SetShowWaitingSymbols(value);
    }

    public bool ShowPaceMarker
    {
        get => _app.ShowPaceMarker;
        set => _app.SetShowPaceMarker(value);
    }

    public int CodexActiveMinutes
    {
        get => _app.CodexActiveMinutes;
        set => _app.SetCodexActiveMinutes(value);
    }

    public bool CompleteSoundEnabled { get => _app.CompleteSoundEnabled; set { if (_app.SetCompleteSoundEnabled(value)) OnPropertyChanged(); } }
    public string CompleteSound { get => _app.CompleteSound; set { if (_app.SetCompleteSound(value)) OnPropertyChanged(); } }
    public string CompleteSoundFile { get => _app.CompleteSoundFile; set { if (_app.SetCompleteSoundFile(value)) OnPropertyChanged(); } }

    public bool AskSoundEnabled { get => _app.AskSoundEnabled; set { if (_app.SetAskSoundEnabled(value)) OnPropertyChanged(); } }
    public string AskSound { get => _app.AskSound; set { if (_app.SetAskSound(value)) OnPropertyChanged(); } }
    public string AskSoundFile { get => _app.AskSoundFile; set { if (_app.SetAskSoundFile(value)) OnPropertyChanged(); } }

    public bool AutoUpdateCheck { get => _app.Updates.AutoCheck; set => _app.SetAutoUpdateCheck(value); }
    public bool UpdateSupported => _app.Updates.Supported;
    public string UpdateStatus => _app.Updates.Status;

    public bool NotifyLimitReset { get => _app.Store.NotifyLimitReset; set { _app.Store.NotifyLimitReset = value; OnPropertyChanged(); } }
    public bool NotifyVisibleOnly { get => _app.Store.NotifyVisibleOnly; set { _app.Store.NotifyVisibleOnly = value; OnPropertyChanged(); } }

    public bool AutoResume { get => _app.Resumer.Enabled; set { if (_app.Resumer.Enabled == value) return; _app.Resumer.Enabled = value; OnPropertyChanged(); } }
    public string ResumePrompt { get => _app.Resumer.Prompt; set { if (_app.Resumer.Prompt == value) return; _app.Resumer.Prompt = value; OnPropertyChanged(); } }

    public bool RemoteControlOnWake { get => _app.RemoteControl.Enabled; set { _app.RemoteControl.Enabled = value; OnPropertyChanged(); } }
    public int RemoteControlPort { get => _app.RemoteControl.Port; set { _app.RemoteControl.Port = value; OnPropertyChanged(); } }
    public string RemoteControlPassword { get => _app.RemoteControl.Password; set { _app.RemoteControl.Password = value; OnPropertyChanged(); } }
    public string RemoteControlStatus => _app.RemoteControl.Status;

    public bool DiscordEnabled { get => _app.Notifications.DiscordEnabled; set { _app.Notifications.DiscordEnabled = value; OnPropertyChanged(); } }
    public bool DiscordNotifyAsk { get => _app.Notifications.DiscordNotifyAsk; set { _app.Notifications.DiscordNotifyAsk = value; OnPropertyChanged(); } }
    public bool DiscordNotifyComplete { get => _app.Notifications.DiscordNotifyComplete; set { _app.Notifications.DiscordNotifyComplete = value; OnPropertyChanged(); } }
    public string DiscordStatus => _app.Notifications.DiscordStatus;

    public bool ClaudeLimitLinked { get => _app.ClaudeLimitLinked; set => _app.SetClaudeLimitLinked(value); }
    public bool ClaudeApiEnabled { get => _app.ClaudeApi.Enabled; set => _app.SetClaudeApiEnabled(value); }
    public string ClaudeOrgId { get => _app.ClaudeApi.OrgId ?? ""; set { _app.ClaudeApi.OrgId = value; OnPropertyChanged(); } }
    public string ClaudeApiStatus => _app.ClaudeApi.Status;
    public bool ClaudeApiHasKey => _app.ClaudeApi.HasKey;
    public string ClaudeDetectedAccount { get => _claudeDetectedAccount; internal set => SetField(ref _claudeDetectedAccount, value); }
    public double ClaudeBudget5h { get => _app.ClaudeBudget5h; set => _app.SetClaudeBudget5h(value); }
    public double ClaudeBudgetWeek { get => _app.ClaudeBudgetWeek; set => _app.SetClaudeBudgetWeek(value); }

    public string OpenCodeWorkspaceId { get => _app.OpenCodeGo.WorkspaceId; set { _app.OpenCodeGo.WorkspaceId = value; OnPropertyChanged(); } }
    public string OpenCodeGoStatus => _app.OpenCodeGo.Status;
    public string CursorUsageStatus => _app.CursorUsage.Status;

    public string PaseoModeName
    {
        get => _app.Sources.Mode.ToString();
        set
        {
            if (!Enum.TryParse<PaseoMode>(value, out var mode) || mode == _app.Sources.Mode) return;
            _app.Sources.Mode = mode;
            OnPropertyChanged();
        }
    }

    public string PaseoStatus => _app.Sources.Source switch
    {
        SessionSource.Paseo => Loc.F("Paseo.Status.Connected", _app.Sources.PaseoAgentCount),
        SessionSource.Native => Loc.T("Paseo.Status.Local"),
        _ => Loc.T("Paseo.Status.Waiting")
    };

    public bool PillOnlyWhenPaseoMinimized
    {
        get => _app.PillOnlyWhenPaseoMinimized;
        set => _app.SetPillOnlyWhenPaseoMinimized(value);
    }

    // Actions called from SettingsWindow buttons
    public void PreviewSound(string slot)
    {
        if (slot == "Complete") SoundSetting.Play(CompleteSound, CompleteSoundFile);
        else SoundSetting.Play(AskSound, AskSoundFile);
    }

    public void SetSoundFile(string slot, string fileName)
    {
        if (slot == "Complete") { CompleteSoundFile = fileName; CompleteSound = SoundSetting.File; }
        else { AskSoundFile = fileName; AskSound = SoundSetting.File; }
    }

    public void SetDiscordWebhook(string? url) => _app.Notifications.SetDiscordWebhook(url);
    public Task TestDiscordAsync() => _app.Notifications.TestDiscordAsync();

    public void LoginClaude(Window owner) => _app.LoginClaude(owner);
    public Task RefreshClaudeAsync() => _app.ClaudeApi.RefreshAsync();
    public void LogoutClaude(Window owner) => _app.LogoutClaude(owner);
    public void RemoveClaudeAccount(Window owner, string orgId) => _app.RemoveClaudeAccount(owner, orgId);

    public void LoginOpenCode(Window owner) => _app.LoginOpenCode(owner);
    public Task RefreshOpenCodeAsync() => _app.OpenCodeGo.RefreshAsync();
    public void LogoutOpenCode(Window owner) => _app.LogoutOpenCode(owner);

    public void LoginCursor(Window owner) => _app.LoginCursor(owner);
    public Task RefreshCursorAsync() => _app.CursorUsage.RefreshAsync();
    public void LogoutCursor(Window owner) => _app.LogoutCursor(owner);

    public Task CheckUpdateManualAsync() => _app.CheckUpdateAsync(manual: true);

    internal void RefreshClaudeAccounts()
    {
        CollectionSync.Sync(ClaudeApiAccounts, _app.ClaudeApi.Accounts);
        OnPropertyChanged(nameof(ClaudeOrgId));
        OnPropertyChanged(nameof(ClaudeApiHasKey));
        OnPropertyChanged(nameof(ClaudeApiStatus));
        OnPropertyChanged(nameof(ClaudeDetectedAccount));
    }

    internal void NotifyProperty(string name) => OnPropertyChanged(name);

    internal void RefreshLocalization()
    {
        OnPropertyChanged(nameof(UiLanguage));
        OnPropertyChanged(nameof(ResumePrompt));
        OnPropertyChanged(nameof(ClaudeApiStatus));
        OnPropertyChanged(nameof(OpenCodeGoStatus));
        OnPropertyChanged(nameof(CursorUsageStatus));
        OnPropertyChanged(nameof(UpdateStatus));
        OnPropertyChanged(nameof(PaseoStatus));
    }
}
