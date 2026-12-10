using System.Windows;
using System.Windows.Threading;
using AgentHud.Discovery;
using AgentHud.Models;
using AgentHud.Services;
using AgentHud.Sessions;
using AgentHud.Settings;
using AgentHud.Usage;
using AgentHud.ViewModels;
using AgentHud.Windows;

namespace AgentHud;

// Windows 앱의 컴포지션 루트 & 코디네이터:
// Core 엔진(SessionStore, SessionSourceCoordinator, UsageAggregator, AppSettings)과
// Windows 인프라(Usage API, NotificationManager, RemoteControlService, UpdateService)를 연결해 ViewModel에 투영한다.
public sealed class HudApplication : IAsyncDisposable
{
    public static string DataDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentHud");
    public static string PlacementPath { get; } = Path.Combine(DataDirectory, "placement.json");

    private readonly Dispatcher _dispatcher;
    private readonly Action _requestClose;
    private readonly CodexProvider _codex;
    private readonly ClaudeLimitLinks _claudeLink;
    private bool? _claudeLinkChoice;
    private bool _showWaitingSymbols;
    private bool _showPaceMarker = true;
    private bool _notificationsEnabled = true;
    private bool _pillOnlyWhenPaseoMinimized;
    private string _completeSound = "Asterisk", _askSound = "Exclamation", _completeSoundFile = "", _askSoundFile = "";
    private bool _completeSoundEnabled = true, _askSoundEnabled = true;
    private double _claudeBudget5h, _claudeBudgetWeek;

    public SessionStore Store { get; } = new();
    public SessionSourceCoordinator Sources { get; }
    public AutoResumer Resumer { get; }
    public MemoStore Memos { get; }
    public NotificationManager Notifications { get; }
    public RemoteControlService RemoteControl { get; }
    public UpdateService Updates { get; }

    public ClaudeUsageApi ClaudeApi { get; }
    public OpenCodeGoUsageApi OpenCodeGo { get; }
    public CursorUsageApi CursorUsage { get; }
    public AntigravityUsageCli AntigravityUsage { get; }

    public HudViewModel Hud { get; }
    public SettingsViewModel Settings { get; }

    public event Action? PillPolicyChanged;

    public HudApplication(Dispatcher dispatcher, Action requestClose)
    {
        _dispatcher = dispatcher;
        _requestClose = requestClose;

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        _codex = new CodexProvider(home);
        var antigravity = new AntigravityProvider(home);
        IAgentProvider[] providers =
        [
            new ClaudeCodeProvider(home),
            _codex,
            new OpenCodeProvider(home, dataHome: Environment.GetEnvironmentVariable("XDG_DATA_HOME")),
            new CursorProvider(),
            antigravity
        ];

        Sources = new SessionSourceCoordinator(
            () => new AgentDiscoveryService(providers, Store),
            Store,
            () => PaseoHome.Discover(home, Environment.GetEnvironmentVariable("PASEO_HOME"))?.Endpoint,
            supplementalProviders: [providers[0], _codex, antigravity]);

        Resumer = new AutoResumer(home, DataDirectory);
        Memos = new MemoStore(Path.Combine(DataDirectory, "memos.json"));
        Notifications = new NotificationManager(DataDirectory);
        RemoteControl = new RemoteControlService(home, DataDirectory);
        Updates = new UpdateService(DataDirectory);

        _claudeLink = new ClaudeLimitLinks(home, DataDirectory);
        ClaudeApi = new ClaudeUsageApi(DataDirectory);
        OpenCodeGo = new OpenCodeGoUsageApi(DataDirectory);
        CursorUsage = new CursorUsageApi(DataDirectory);
        AntigravityUsage = new AntigravityUsageCli(DataDirectory);

        Hud = new HudViewModel(this);
        Settings = new SettingsViewModel(this);

        WireEvents();
        Settings.RefreshClaudeAccounts();
    }

    private void WireEvents()
    {
        Store.Updated += snapshot => _dispatcher.BeginInvoke(() => ApplySnapshot(snapshot));
        Sources.StateChanged += () => _dispatcher.BeginInvoke(() =>
        {
            Settings.NotifyProperty(nameof(SettingsViewModel.PaseoStatus));
            RefreshUsage();
        });

        ClaudeApi.Updated += () => _dispatcher.BeginInvoke(() => { Settings.RefreshClaudeAccounts(); RefreshUsage(); });
        OpenCodeGo.Updated += () => _dispatcher.BeginInvoke(() => { Settings.NotifyProperty(nameof(SettingsViewModel.OpenCodeGoStatus)); RefreshUsage(); });
        CursorUsage.Updated += () => _dispatcher.BeginInvoke(() => { Settings.NotifyProperty(nameof(SettingsViewModel.CursorUsageStatus)); RefreshUsage(); });
        AntigravityUsage.Updated += () => _dispatcher.BeginInvoke(RefreshUsage);

        Notifications.DiscordStatusChanged += () => _dispatcher.BeginInvoke(() => Settings.NotifyProperty(nameof(SettingsViewModel.DiscordStatus)));
        RemoteControl.StatusChanged += () => _dispatcher.BeginInvoke(() => Settings.NotifyProperty(nameof(SettingsViewModel.RemoteControlStatus)));
        RemoteControl.Exited += () => _dispatcher.BeginInvoke(UpdateSleepInhibitor);
        RemoteControl.MagicPacketReceived += () => _dispatcher.BeginInvoke(() => _ = TriggerRemoteControlAsync("magic packet"));
        Updates.StateChanged += () => _dispatcher.BeginInvoke(() =>
        {
            Hud.RefreshUpdateUi();
            Settings.NotifyProperty(nameof(SettingsViewModel.UpdateStatus));
            Settings.NotifyProperty(nameof(SettingsViewModel.AutoUpdateCheck));
        });
    }

    // Properties accessed by ViewModels & MainWindow
    public bool ShowWaitingSymbols => _showWaitingSymbols;
    public bool ShowPaceMarker => _showPaceMarker;
    public bool NotificationsEnabled => _notificationsEnabled;
    public bool PillOnlyWhenPaseoMinimized => _pillOnlyWhenPaseoMinimized;
    public int CodexActiveMinutes => (int)_codex.ActiveWindow.TotalMinutes;
    public bool CompleteSoundEnabled => _completeSoundEnabled;
    public string CompleteSound => _completeSound;
    public string CompleteSoundFile => _completeSoundFile;
    public bool AskSoundEnabled => _askSoundEnabled;
    public string AskSound => _askSound;
    public string AskSoundFile => _askSoundFile;
    public bool ClaudeLimitLinked => _claudeLink.IsLinked;
    public double ClaudeBudget5h => _claudeBudget5h;
    public double ClaudeBudgetWeek => _claudeBudgetWeek;

    public (WindowSettings Window, bool LoadedFromFile) RestoreSettings()
    {
        var (s, loaded) = PlacementJsonStore.Load(PlacementPath);
        if (loaded)
        {
            SetLanguage(s.Display.Language);
            SetShowWaitingSymbols(s.Display.ShowWaitingSymbols);
            SetShowPaceMarker(s.Display.ShowPaceMarker);
            SetCodexActiveMinutes(s.Display.CodexActiveMinutes);

            _completeSoundEnabled = s.Sounds.Complete.Enabled;
            _completeSound = s.Sounds.Complete.Key;
            _completeSoundFile = s.Sounds.Complete.FilePath;
            _askSoundEnabled = s.Sounds.Ask.Enabled;
            _askSound = s.Sounds.Ask.Key;
            _askSoundFile = s.Sounds.Ask.FilePath;

            _notificationsEnabled = s.Notifications.Enabled;
            Store.NotifyLimitReset = s.Notifications.NotifyLimitReset;
            Store.NotifyVisibleOnly = s.Notifications.NotifyVisibleOnly;
            Notifications.DiscordEnabled = s.Notifications.DiscordEnabled;
            Notifications.DiscordNotifyAsk = s.Notifications.DiscordNotifyAsk;
            Notifications.DiscordNotifyComplete = s.Notifications.DiscordNotifyComplete;
            Hud.RefreshNotificationsUi();

            Resumer.Enabled = s.Automation.AutoResume;
            if (s.Automation.CustomResumePrompt is { } prompt) Resumer.Prompt = prompt;
            RemoteControl.Configure(s.Automation.RemoteControlOnWake, s.Automation.RemoteControlPort, s.Automation.RemoteControlPassword);
            Updates.AutoCheck = s.Automation.AutoUpdateCheck;

            ClaudeApi.OrgId = s.Usage.ClaudeOrgId;
            OpenCodeGo.WorkspaceId = s.Usage.OpenCodeWorkspaceId;
            _claudeBudget5h = s.Usage.ClaudeBudget5h;
            _claudeBudgetWeek = s.Usage.ClaudeBudgetWeek;

            Sources.Mode = s.Paseo.Mode;
            SetPillOnlyWhenPaseoMinimized(s.Paseo.PillOnlyWhenPaseoMinimized);

            ApplyClaudeLimitDefaults(s.Usage);
        }
        else
        {
            ApplyClaudeLimitDefaults(null);
        }
        return (s.Window, loaded);
    }

    // 기존 사용자 마이그레이션: 선택 기록이 없으면 statusLine을 조용히 1회 연동, API는 기존 로그인 사용자만 opt-in
    private void ApplyClaudeLimitDefaults(UsageSettings? usage)
    {
        ClaudeApi.Enabled = usage?.ClaudeApiEnabled ?? (ClaudeApi.HasKey && !string.IsNullOrWhiteSpace(ClaudeApi.OrgId));
        if (usage?.ClaudeLinkEnabled is { } linked)
        {
            if (linked && !_claudeLink.IsLinked) _claudeLink.LinkQuietly();
        }
        else if (!_claudeLink.IsLinked && _claudeLink.LinkQuietly())
        {
            _claudeLinkChoice = true;
        }
    }

    public void SaveSettings(WindowSettings window)
    {
        var settings = new AppSettings(
            window,
            new DisplaySettings(Loc.Instance.Language, _showWaitingSymbols, _showPaceMarker, CodexActiveMinutes),
            new SoundSettings(
                new SoundSlotSettings(_completeSoundEnabled, _completeSound, _completeSoundFile),
                new SoundSlotSettings(_askSoundEnabled, _askSound, _askSoundFile)),
            new NotificationSettings(
                _notificationsEnabled,
                Store.NotifyLimitReset,
                Store.NotifyVisibleOnly,
                Notifications.DiscordEnabled,
                Notifications.DiscordNotifyAsk,
                Notifications.DiscordNotifyComplete),
            new AutomationSettings(
                Resumer.Enabled,
                Resumer.CustomPrompt,
                RemoteControl.Enabled,
                RemoteControl.Port,
                RemoteControl.Password,
                Updates.AutoCheck),
            new UsageSettings(
                _claudeBudget5h,
                _claudeBudgetWeek,
                ClaudeApi.OrgId ?? "",
                _claudeLinkChoice ?? _claudeLink.IsLinked,
                ClaudeApi.Enabled,
                OpenCodeGo.WorkspaceId),
            new PaseoSettings(Sources.Mode, _pillOnlyWhenPaseoMinimized));

        PlacementJsonStore.Save(PlacementPath, settings);
    }

    public void Start()
    {
        Sources.Start();
        ClaudeApi.Start();
        OpenCodeGo.Start();
        CursorUsage.Start();
        AntigravityUsage.Start();
        Updates.StartBackgroundChecks(action => _dispatcher.InvokeAsync(action).Task.Unwrap());
    }

    // Mutators
    public void ToggleNotifications()
    {
        _notificationsEnabled = !_notificationsEnabled;
        Hud.RefreshNotificationsUi();
    }

    public void SetLanguage(string language)
    {
        if (Loc.Instance.Language == language) return;
        Loc.Instance.Language = language;
        Hud.RefreshLocalization(Store.Current);
        Settings.RefreshLocalization();
        RefreshUsage();
    }

    public void SetShowWaitingSymbols(bool value)
    {
        if (_showWaitingSymbols == value) return;
        _showWaitingSymbols = value;
        Hud.RefreshWaitingSymbols();
        Settings.NotifyProperty(nameof(SettingsViewModel.ShowWaitingSymbols));
    }

    public void SetShowPaceMarker(bool value)
    {
        if (_showPaceMarker == value) return;
        _showPaceMarker = value;
        Settings.NotifyProperty(nameof(SettingsViewModel.ShowPaceMarker));
        RefreshUsage();
    }

    public void SetCodexActiveMinutes(int minutes)
    {
        minutes = Math.Clamp(minutes, 1, 1440);
        if (minutes == CodexActiveMinutes) return;
        _codex.ActiveWindow = TimeSpan.FromMinutes(minutes);
        Settings.NotifyProperty(nameof(SettingsViewModel.CodexActiveMinutes));
        _ = Sources.RefreshNativeAsync();
    }

    public bool SetCompleteSoundEnabled(bool value) { if (_completeSoundEnabled == value) return false; _completeSoundEnabled = value; return true; }
    public bool SetCompleteSound(string value) { if (_completeSound == value) return false; _completeSound = value; return true; }
    public bool SetCompleteSoundFile(string value) { value ??= ""; if (_completeSoundFile == value) return false; _completeSoundFile = value; return true; }
    public bool SetAskSoundEnabled(bool value) { if (_askSoundEnabled == value) return false; _askSoundEnabled = value; return true; }
    public bool SetAskSound(string value) { if (_askSound == value) return false; _askSound = value; return true; }
    public bool SetAskSoundFile(string value) { value ??= ""; if (_askSoundFile == value) return false; _askSoundFile = value; return true; }

    public void SetAutoUpdateCheck(bool value)
    {
        Updates.AutoCheck = value;
        if (value) _ = CheckUpdateAsync(manual: false);
    }

    public void SetClaudeLimitLinked(bool value, Window? owner = null)
    {
        if (_claudeLink.IsLinked == value) { _claudeLinkChoice = value; return; }
        try
        {
            if (value) _claudeLink.Link();
            else _claudeLink.Unlink();
            _claudeLinkChoice = value;
        }
        catch (Exception e)
        {
            if (owner is not null) MessageBox.Show(owner, e.Message, Loc.T("Error.ClaudeLinkFailed"));
            else MessageBox.Show(e.Message, Loc.T("Error.ClaudeLinkFailed"));
        }
        Settings.NotifyProperty(nameof(SettingsViewModel.ClaudeLimitLinked));
        RefreshUsage();
    }

    public void SetClaudeApiEnabled(bool value)
    {
        if (ClaudeApi.Enabled == value) return;
        ClaudeApi.Enabled = value;
        Settings.NotifyProperty(nameof(SettingsViewModel.ClaudeApiEnabled));
        Settings.NotifyProperty(nameof(SettingsViewModel.ClaudeApiStatus));
        RefreshUsage();
    }

    public void SetClaudeBudget5h(double value)
    {
        value = Math.Max(0, value);
        if (_claudeBudget5h == value) return;
        _claudeBudget5h = value;
        Settings.NotifyProperty(nameof(SettingsViewModel.ClaudeBudget5h));
        RefreshUsage();
    }

    public void SetClaudeBudgetWeek(double value)
    {
        value = Math.Max(0, value);
        if (_claudeBudgetWeek == value) return;
        _claudeBudgetWeek = value;
        Settings.NotifyProperty(nameof(SettingsViewModel.ClaudeBudgetWeek));
        RefreshUsage();
    }

    public void SetPillOnlyWhenPaseoMinimized(bool value)
    {
        if (_pillOnlyWhenPaseoMinimized == value) return;
        _pillOnlyWhenPaseoMinimized = value;
        Settings.NotifyProperty(nameof(SettingsViewModel.PillOnlyWhenPaseoMinimized));
        PillPolicyChanged?.Invoke();
    }

    // Actions
    public void OpenSession(AgentSession session)
    {
        Store.AcknowledgeCompletion(session.Id);
        _ = SessionLauncher.OpenAsync(session);
    }

    public void DismissSession(string id) => Store.Dismiss(id);
    public void ResetDismissed() => Store.ResetDismissed();

    public Task CheckOrInstallUpdateAsync() =>
        Updates.Pending is null ? CheckUpdateAsync(manual: true) : Updates.InstallAsync(_requestClose);

    public Task CheckUpdateAsync(bool manual) => Updates.CheckAsync(manual, _requestClose);

    public void LoginClaude(Window owner)
    {
        var dialog = WebLoginWindow.ForClaude(ClaudeApi, DataDirectory);
        dialog.Owner = owner;
        dialog.ShowDialog();
        Settings.RefreshClaudeAccounts();
        RefreshUsage();
    }

    public void LogoutClaude(Window owner)
    {
        try { ClaudeApi.ClearLogin(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { MessageBox.Show(owner, Loc.T("Claude.LogoutFailed")); }
        Settings.RefreshClaudeAccounts();
        RefreshUsage();
    }

    public void RemoveClaudeAccount(Window owner, string orgId)
    {
        try { ClaudeApi.RemoveAccount(orgId); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { MessageBox.Show(owner, Loc.T("Claude.LogoutFailed")); }
        Settings.RefreshClaudeAccounts();
        RefreshUsage();
    }

    public void LoginOpenCode(Window owner)
    {
        var dialog = WebLoginWindow.ForCookieClient(OpenCodeGo, DataDirectory, "opencode-webview2", "Go.LoginTitle", "Go.LoginHint", "Go.LoginRequired", "https://opencode.ai/console", "https://opencode.ai/console/api/go/status");
        dialog.Owner = owner;
        dialog.ShowDialog();
    }

    public void LogoutOpenCode(Window owner)
    {
        try { OpenCodeGo.ClearCookies(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { MessageBox.Show(owner, Loc.T("Go.LogoutFailed")); }
    }

    public void LoginCursor(Window owner)
    {
        var dialog = WebLoginWindow.ForCookieClient(CursorUsage, DataDirectory, "cursor-webview2", "Cursor.LoginTitle", "Cursor.LoginHint", "Cursor.LoginRequired", "https://cursor.com/dashboard/spending", "https://cursor.com/dashboard/spending");
        dialog.Owner = owner;
        dialog.ShowDialog();
    }

    public void LogoutCursor(Window owner)
    {
        try { CursorUsage.ClearCookies(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { MessageBox.Show(owner, Loc.T("Cursor.LogoutFailed")); }
    }

    // Core Pipeline → ViewModel & Side-Effects
    private void ApplySnapshot(SessionSnapshot snapshot)
    {
        if (!Sources.IsPaseoActive) Resumer.Check(snapshot.All);
        Settings.NotifyProperty(nameof(SettingsViewModel.PaseoStatus));
        UpdateSleepInhibitor();

        var sounds = new SoundSettings(
            new SoundSlotSettings(_completeSoundEnabled, _completeSound, _completeSoundFile),
            new SoundSlotSettings(_askSoundEnabled, _askSound, _askSoundFile));
        Notifications.HandleTransitions(snapshot, sounds, _notificationsEnabled);
        foreach (var session in snapshot.DueLimitResets)
            Notifications.ShowLimitReset(session, Resumer.Enabled, _notificationsEnabled, OpenSession);

        Hud.ApplySessionSnapshot(snapshot);
        RefreshUsage();
    }

    private void RefreshUsage()
    {
        _claudeLink.Sync(_claudeLinkChoice ?? _claudeLink.IsLinked);
        var current = Store.Current;
        var eval = UsageAggregator.Evaluate(new UsageInputs(
            AllSessions: current.All,
            ShownAgents: current.ShownAgents,
            IsPaseoActive: Sources.IsPaseoActive,
            PaseoLimits: Sources.PaseoUsage,
            ReadClaudeStatusLine: _claudeLink.ReadSnapshot,
            ReadClaudeApiSnapshot: ClaudeApi.SnapshotFor,
            ClaudeApiAccounts: ClaudeApi.Accounts.Select(a => new ClaudeAccountRef(a.OrgId, a.Label)).ToArray(),
            ClaudeBudget5h: _claudeBudget5h,
            ClaudeBudgetWeek: _claudeBudgetWeek,
            OpenCodeGo: OpenCodeGo.Latest,
            OpenCodeWorkspaceId: OpenCodeGo.WorkspaceId,
            OpenCodeStatus: OpenCodeGo.Status,
            Cursor: CursorUsage.Latest,
            CursorHasCookies: CursorUsage.HasCookies,
            CursorStatus: CursorUsage.Status,
            Antigravity: AntigravityUsage.Latest,
            AntigravityImage: AntigravityUsage.ImageQuota,
            ShowPaceMarker: _showPaceMarker,
            NowUtc: DateTime.UtcNow));

        AntigravityUsage.QueryPaused = eval.AntigravityFromPaseo;
        Settings.ClaudeDetectedAccount = eval.ClaudeDetectedAccount;
        Hud.ApplyUsage(eval.Entries);
    }

    private async Task TriggerRemoteControlAsync(string reason)
    {
        var result = await RemoteControl.TryLaunchAsync(Store.GetAllAgents(), reason);
        if (result is null) return;
        UpdateSleepInhibitor();
        Notifications.ShowRemoteControlOutcome(result, _notificationsEnabled);
    }

    private void UpdateSleepInhibitor() =>
        SleepInhibitor.Set(RemoteControl.IsRunning || Store.Current.ShouldInhibitSleep);

    public async ValueTask DisposeAsync()
    {
        Notifications.CloseAll();
        SleepInhibitor.Set(false);
        RemoteControl.Dispose();
        ClaudeApi.Dispose();
        OpenCodeGo.Dispose();
        CursorUsage.Dispose();
        AntigravityUsage.Dispose();
        Updates.Dispose();
        await Sources.DisposeAsync();
    }
}
