using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using AgentHud.Discovery;
using AgentHud.Models;
using AgentHud.Windows;

namespace AgentHud;

public partial class MainWindow : Window, INotifyPropertyChanged
{
    private readonly AgentSessionRegistry _registry = new();
    // 세션 정보 출처: 로컬 세션 파일 스캔(AgentDiscoveryService) 또는 Paseo 데몬
    private readonly SessionSourceController _sources;
    private bool _expanded;
    private Size _compactSize = new(280, 220);
    private bool _minimized;
    private Size _restoreSize;
    private double _anchorRight;
    private VirtualDesktopFollower? _desktopFollower;
    // 숨긴 세션 ID → 마지막으로 본 표시 상태
    private readonly Dictionary<string, AgentState> _dismissed = [];
    public int HiddenCount => _dismissed.Count;
    public ObservableCollection<AgentSession> Sessions { get; } = [];
    private bool _showWaitingSymbols;
    public bool ShowWaitingSymbols
    {
        get => _showWaitingSymbols;
        set
        {
            if (_showWaitingSymbols == value) return;
            _showWaitingSymbols = value;
            PropertyChanged?.Invoke(this, new(nameof(ShowWaitingSymbols)));
        }
    }
    // 사용량 막대의 균등 소비(권장 잔량) 눈금 표시
    private bool _showPaceMarker = true;
    public bool ShowPaceMarker { get => _showPaceMarker; set { if (_showPaceMarker == value) return; SetField(ref _showPaceMarker, value, nameof(ShowPaceMarker)); UpdateUsage(_registry.GetAllAgents()); } }
    private readonly CodexProvider _codex;
    public int CodexActiveMinutes
    {
        get => (int)_codex.ActiveWindow.TotalMinutes;
        set
        {
            value = Math.Clamp(value, 1, 1440);
            if (value == CodexActiveMinutes) return;
            _codex.ActiveWindow = TimeSpan.FromMinutes(value);
            PropertyChanged?.Invoke(this, new(nameof(CodexActiveMinutes)));
            _ = _sources.RefreshNativeAsync();
        }
    }
    // Paseo 연동: 출처 선택(Auto/Native/Paseo), 연결 상태, "Paseo 창이 최소화됐을 때만 알약 표시"
    public string PaseoModeName
    {
        get => _sources.Mode.ToString();
        set
        {
            if (!Enum.TryParse<PaseoMode>(value, out var mode) || mode == _sources.Mode) return;
            _sources.Mode = mode;
            PropertyChanged?.Invoke(this, new(nameof(PaseoModeName)));
        }
    }
    public string PaseoStatus => _sources.Source switch
    {
        SessionSource.Paseo => Loc.F("Paseo.Status.Connected", _sources.PaseoAgentCount),
        SessionSource.Native => Loc.T("Paseo.Status.Local"),
        _ => Loc.T("Paseo.Status.Waiting")
    };
    private bool _pillOnlyWhenPaseoMinimized;
    private PaseoWindowWatcher? _paseoWatcher;
    public bool PillOnlyWhenPaseoMinimized
    {
        get => _pillOnlyWhenPaseoMinimized;
        set
        {
            if (_pillOnlyWhenPaseoMinimized == value) return;
            SetField(ref _pillOnlyWhenPaseoMinimized, value, nameof(PillOnlyWhenPaseoMinimized));
            _paseoWatcher?.Dispose(); _paseoWatcher = null;
            if (value) { _paseoWatcher = new PaseoWindowWatcher(); _paseoWatcher.Changed += ApplyPillVisibility; }
            ApplyPillVisibility();
        }
    }
    // 알약(최소화) 상태에서 옵션이 켜져 있고 Paseo 창이 하나라도 열려 있으면 HUD를 숨김. Paseo가 없으면 항상 표시
    private void ApplyPillVisibility()
    {
        var hide = _minimized && _pillOnlyWhenPaseoMinimized && PaseoWindows.AllMinimized() == false;
        if (hide && IsVisible) Hide();
        else if (!hide && !IsVisible && IsLoaded) { ShowActivated = false; Show(); }
    }
    private readonly AutoResumer _resumer = new(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentHud"));
    public bool AutoResume
    {
        get => _resumer.Enabled;
        set
        {
            if (_resumer.Enabled == value) return;
            _resumer.Enabled = value;
            PropertyChanged?.Invoke(this, new(nameof(AutoResume)));
        }
    }
    public string ResumePrompt
    {
        get => _resumer.Prompt;
        set
        {
            if (_resumer.Prompt == value) return;
            _resumer.Prompt = value;
            PropertyChanged?.Invoke(this, new(nameof(ResumePrompt)));
        }
    }
    // 깨어 있을 때 WoL 매직패킷을 받으면 최근 Claude 세션을 Remote Control로 연다.
    // 절전 중 wake 원인은 NIC가 아니라 PCIe 루트 포트로 기록되고 키보드·마우스와 구분되지 않아 쓰지 않음 → 깨운 뒤 패킷을 한 번 더 보내는 방식
    private readonly RemoteControlLauncher _remote = new(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentHud"));
    private MagicPacketListener? _magicListener;
    public bool RemoteControlOnWake { get => _remote.Enabled; set { if (_remote.Enabled == value) return; _remote.Enabled = value; PropertyChanged?.Invoke(this, new(nameof(RemoteControlOnWake))); RestartMagicListener(); } }
    private int _remoteControlPort = 9;
    public int RemoteControlPort { get => _remoteControlPort; set { value = Math.Clamp(value, 1, 65535); if (_remoteControlPort == value) return; _remoteControlPort = value; PropertyChanged?.Invoke(this, new(nameof(RemoteControlPort))); RestartMagicListener(); } }
    private string _remoteControlPassword = "";
    public string RemoteControlPassword { get => _remoteControlPassword; set { value ??= ""; if (_remoteControlPassword == value) return; _remoteControlPassword = value; PropertyChanged?.Invoke(this, new(nameof(RemoteControlPassword))); RestartMagicListener(); } }
    private string _remoteControlStatus = "";
    public string RemoteControlStatus { get => _remoteControlStatus; private set => SetField(ref _remoteControlStatus, value, nameof(RemoteControlStatus)); }
    private void RestartMagicListener()
    {
        _magicListener?.Dispose(); _magicListener = null;
        if (!_remote.Enabled) { RemoteControlStatus = ""; return; }
        // 형식이 틀린 비밀번호로는 아무 패킷도 받지 않음(비밀번호 없이 열리는 것 방지)
        if (!MagicPacketListener.TryParsePassword(_remoteControlPassword, out var password)) { RemoteControlStatus = Loc.T("Settings.RemoteControlBadPassword"); return; }
        try
        {
            var macs = RemoteControlLauncher.PhysicalAdapters().Select(n => n.GetPhysicalAddress().GetAddressBytes()).ToList();
            _magicListener = new MagicPacketListener(_remoteControlPort, macs, password);
            _magicListener.Received += () => Dispatcher.BeginInvoke(() => TriggerRemoteControl("magic packet"));
            RemoteControlStatus = Loc.F("Settings.RemoteControlListening", _remoteControlPort);
        }
        catch (System.Net.Sockets.SocketException e) { RemoteControlStatus = Loc.F("Settings.RemoteControlBindFailed", _remoteControlPort, e.Message); }
    }
    private async void TriggerRemoteControl(string reason)
    {
        if (!_remote.TryBegin()) return;
        // Paseo 세션 ID는 Claude 대화 ID가 아니므로 Remote Control(--resume) 대상에서 뺀다
        var result = await _remote.LaunchAsync(_registry.GetAllAgents().Where(x => x.PaseoAgentId is null).ToArray(), reason);
        SleepInhibitor.Set(_remote.IsRunning || _registry.GetAllAgents().Any(x => x.DisplayState is AgentState.Working or AgentState.Thinking or AgentState.Monitoring));
        if (!NotificationsEnabled) return;
        var body = result.Outcome switch
        {
            RemoteControlOutcome.Continued => Loc.F("Notify.RemoteControlContinued", result.Session!.DisplayTitle),
            RemoteControlOutcome.Forked => Loc.F("Notify.RemoteControlForked", result.Session!.DisplayTitle),
            RemoteControlOutcome.NoSession => Loc.T("Notify.RemoteControlNoSession"),
            RemoteControlOutcome.NoCli => Loc.T("Notify.RemoteControlNoCli"),
            _ => Loc.T("Notify.RemoteControlFailed")
        };
        var header = Loc.F("Notify.RemoteControlTitle", result.Session?.ProjectName ?? "Claude");
        if (DiscordEnabled) _ = _discord.SendAsync($"{header}: {body}");
        var w = new NotificationWindow(header, body, null);
        w.Loaded += (_, _) => LayoutNotifications();
        w.Closed += (_, _) => { _notifications.Remove(w); LayoutNotifications(); };
        _notifications.Add(w);
        w.Show();
    }
    private readonly RateLimitNotifier _limitNotifier = new();
    public bool NotifyLimitReset
    {
        get => _limitNotifier.Enabled;
        set
        {
            if (_limitNotifier.Enabled == value) return;
            _limitNotifier.Enabled = value;
            PropertyChanged?.Invoke(this, new(nameof(NotifyLimitReset)));
        }
    }
    // 켜면 숨긴 세션이나 HUD 목록에서 빠진 세션(종료된 Claude 프로세스 등)은 알리지 않음
    private bool _notifyVisibleOnly = true;
    public bool NotifyVisibleOnly
    {
        get => _notifyVisibleOnly;
        set
        {
            if (_notifyVisibleOnly == value) return;
            _notifyVisibleOnly = value;
            PropertyChanged?.Invoke(this, new(nameof(NotifyVisibleOnly)));
        }
    }
    // 상단 종 아이콘. 끄면 사운드·Discord·한도 리셋 팝업을 모두 보내지 않음(상태 추적은 계속해서 다시 켤 때 몰아서 울리지 않게 함)
    private bool _notificationsEnabled = true;
    public bool NotificationsEnabled
    {
        get => _notificationsEnabled;
        set
        {
            if (_notificationsEnabled == value) return;
            _notificationsEnabled = value;
            PropertyChanged?.Invoke(this, new(nameof(NotificationsEnabled)));
            PropertyChanged?.Invoke(this, new(nameof(BellGlyph)));
            PropertyChanged?.Invoke(this, new(nameof(BellToolTip)));
        }
    }
    public string BellGlyph => NotificationsEnabled ? "" : "";
    public string BellToolTip => Loc.T(NotificationsEnabled ? "Main.NotificationsOn" : "Main.NotificationsOff");
    private void Bell_OnClick(object sender, RoutedEventArgs e) { NotificationsEnabled = !NotificationsEnabled; SavePlacement(); }
    // 완료·질문 사운드. 키는 SoundSetting.Options, 파일 경로는 키가 File일 때만 사용
    private string _completeSound = "Asterisk", _askSound = "Exclamation", _completeSoundFile = "", _askSoundFile = "";
    public string CompleteSound { get => _completeSound; set => SetField(ref _completeSound, value, nameof(CompleteSound)); }
    public string CompleteSoundFile { get => _completeSoundFile; set => SetField(ref _completeSoundFile, value ?? "", nameof(CompleteSoundFile)); }
    public string AskSound { get => _askSound; set => SetField(ref _askSound, value, nameof(AskSound)); }
    public string AskSoundFile { get => _askSoundFile; set => SetField(ref _askSoundFile, value ?? "", nameof(AskSoundFile)); }
    private bool _completeSoundEnabled = true, _askSoundEnabled = true;
    public bool CompleteSoundEnabled { get => _completeSoundEnabled; set => SetField(ref _completeSoundEnabled, value, nameof(CompleteSoundEnabled)); }
    public bool AskSoundEnabled { get => _askSoundEnabled; set => SetField(ref _askSoundEnabled, value, nameof(AskSoundEnabled)); }
    // Discord 웹훅 알림. URL은 DPAPI 파일(DiscordWebhookStore)에만 두고 placement.json에는 쓰지 않는다
    private readonly DiscordNotifier _discord = new();
    public bool DiscordEnabled { get => _discord.Enabled; set { if (_discord.Enabled == value) return; _discord.Enabled = value; PropertyChanged?.Invoke(this, new(nameof(DiscordEnabled))); } }
    public bool DiscordNotifyAsk { get => _discord.NotifyAsk; set { if (_discord.NotifyAsk == value) return; _discord.NotifyAsk = value; PropertyChanged?.Invoke(this, new(nameof(DiscordNotifyAsk))); } }
    public bool DiscordNotifyComplete { get => _discord.NotifyComplete; set { if (_discord.NotifyComplete == value) return; _discord.NotifyComplete = value; PropertyChanged?.Invoke(this, new(nameof(DiscordNotifyComplete))); } }
    private string _discordStatus = "";
    public string DiscordStatus { get => _discordStatus; private set => SetField(ref _discordStatus, value, nameof(DiscordStatus)); }
    public void SetDiscordWebhook(string? url)
    {
        url = url?.Trim();
        if (!string.IsNullOrEmpty(url) && !DiscordNotifier.IsValidWebhookUrl(url)) { DiscordStatus = Loc.T("Discord.Invalid"); return; }
        DiscordWebhookStore.Save(url);
        _discord.WebhookUrl = string.IsNullOrEmpty(url) ? null : url;
        DiscordStatus = Loc.T(_discord.WebhookUrl is null ? "Discord.NotSet" : "Discord.Saved");
    }
    public async Task TestDiscordAsync()
    {
        if (_discord.WebhookUrl is null) { DiscordStatus = Loc.T("Discord.NotSet"); return; }
        DiscordStatus = Loc.T(await _discord.SendAsync(Loc.T("Discord.TestMessage")) ? "Discord.TestOk" : "Discord.TestFailed");
    }
    private void SetField<T>(ref T field, T value, string name)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new(name));
    }
    // 세션별 직전 표시 상태. 상태가 바뀌는 순간에만 소리를 낸다
    private readonly Dictionary<string, AgentState> _lastStates = [];
    private readonly TurnTimer _turns = new();
    private bool _soundsPrimed;
    private readonly HashSet<string> _headlessIds = [];
    public ObservableCollection<HeadlessGroup> HeadlessGroups { get; } = [];
    // 실행 중인 헤드리스만 센다. 말풍선에는 최근 5분 안에 끝난 것도 함께, 오류·한도 도달이 있으면 개수를 빨갛게
    private void UpdateHeadlessGroups(IReadOnlyCollection<AgentSession> headless)
    {
        var now = DateTime.UtcNow;
        var recent = headless.Where(x => !x.IsActive && now - x.LastActivityAt.ToUniversalTime() < TimeSpan.FromMinutes(5)).ToArray();
        var groups = headless.Where(x => x.IsActive).GroupBy(x => x.AgentType).OrderBy(g => g.Key).Select(g =>
        {
            var done = recent.Where(x => x.AgentType == g.Key).ToArray();
            var lines = g.Select(x => $"▶ {x.DisplayTitle} · {x.ProjectName} ({x.DisplayState})").Concat(done.Select(x => $"✓ {x.DisplayTitle} · {x.ProjectName}"));
            var problem = g.Concat(done).Any(x => x.DisplayState is AgentState.Error or AgentState.RateLimited);
            return new HeadlessGroup(g.Key, g.Count(), string.Join(Environment.NewLine, lines.Prepend(Loc.F("Headless.Tip", g.First().DisplayName))), problem);
        }).ToArray();
        for (var i = 0; i < groups.Length; i++)
        {
            if (i >= HeadlessGroups.Count) HeadlessGroups.Add(groups[i]);
            else if (HeadlessGroups[i] != groups[i]) HeadlessGroups[i] = groups[i];
        }
        while (HeadlessGroups.Count > groups.Length) HeadlessGroups.RemoveAt(HeadlessGroups.Count - 1);
    }
    private SessionSource _lastSource = SessionSource.None;
    private void PlayStateSounds(IReadOnlyCollection<AgentSession> all)
    {
        bool complete = false, ask = false;
        var events = new List<(AgentSession, AgentState, TimeSpan?)>();
        var seen = new HashSet<string>();
        foreach (var s in all)
        {
            seen.Add(s.Id);
            var state = s.DisplayState;
            var known = _lastStates.TryGetValue(s.Id, out var prev);
            _lastStates[s.Id] = state;
            var elapsed = _turns.Observe(s.Id, state, _soundsPrimed);
            // 첫 스캔이나 오래된 세션이 뒤늦게 발견된 경우는 알리지 않음
            if (!_soundsPrimed || (known && prev == state)) continue;
            if (state is not (AgentState.Completed or AgentState.WaitingForInput or AgentState.WaitingForApproval)) continue;
            var age = DateTime.UtcNow - s.LastActivityAt.ToUniversalTime();
            if (s.ParentSessionId is not null || age > TimeSpan.FromSeconds(60))
            {
                if (_discord.Enabled) _discord.Log($"skip {state} {s.DisplayName} / {s.ProjectName}: {(s.ParentSessionId is not null ? "subagent" : $"last activity {age.TotalSeconds:0}s ago")}");
                continue;
            }
            if (state == AgentState.Completed) complete = true;
            else ask = true;
            events.Add((s, state, elapsed));
        }
        if (events.Count > 0 && NotificationsEnabled) _ = _discord.NotifyAsync(events);
        foreach (var id in _lastStates.Keys.Where(id => !seen.Contains(id)).ToArray()) { _lastStates.Remove(id); _turns.Forget(id); }
        // 출처 전환 중의 빈 목록으로는 준비 완료로 보지 않음(새 출처의 첫 목록이 한꺼번에 알림으로 울리지 않게)
        _soundsPrimed |= all.Count > 0;
        if (!NotificationsEnabled) return;
        if (ask && AskSoundEnabled) SoundSetting.Play(AskSound, AskSoundFile);
        else if (complete && CompleteSoundEnabled) SoundSetting.Play(CompleteSound, CompleteSoundFile);
    }
    private readonly List<NotificationWindow> _notifications = [];
    private void ShowLimitReset(AgentSession session)
    {
        if (!NotificationsEnabled) return;
        _ = _discord.NotifyLimitResetAsync(session);
        var body = Loc.F("Notify.LimitResetBody", session.DisplayTitle, session.RateLimitResetAt!.Value.ToLocalTime())
            + " " + Loc.T(AutoResume ? "Notify.AutoResumeSoon" : "Notify.ClickToOpen");
        var w = new NotificationWindow(Loc.F("Notify.LimitResetTitle", session.DisplayName, session.ProjectName), body, () => { _registry.AcknowledgeCompletion(session.Id); OpenInVsCode(session); });
        w.Loaded += (_, _) => LayoutNotifications();
        w.Closed += (_, _) => { _notifications.Remove(w); LayoutNotifications(); };
        _notifications.Add(w);
        w.Show();
        System.Media.SystemSounds.Asterisk.Play();
    }
    // 작업 영역 오른쪽 아래부터 위로 쌓음
    private void LayoutNotifications()
    {
        var area = SystemParameters.WorkArea;
        var bottom = area.Bottom - 12;
        foreach (var w in _notifications)
        {
            w.Left = area.Right - w.Width - 12;
            bottom -= w.ActualHeight;
            w.Top = bottom;
            bottom -= 8;
        }
    }
    // 표시 언어(빈 문자열이면 시스템 언어)
    public string UiLanguage
    {
        get => Loc.Instance.Language;
        set
        {
            if (Loc.Instance.Language == (value ?? Loc.Auto)) return;
            Loc.Instance.Language = value ?? Loc.Auto;
            PropertyChanged?.Invoke(this, new(nameof(UiLanguage)));
            PropertyChanged?.Invoke(this, new(nameof(ResumePrompt)));
            // 세션 항목의 문구(제목 없음, 한도 툴팁 등)는 항목을 다시 넣어야 갱신됨
            Sessions.Clear();
            UpdateSessions();
            PropertyChanged?.Invoke(this, new(nameof(ClaudeApiStatus)));
            PropertyChanged?.Invoke(this, new(nameof(OpenCodeGoStatus)));
            PropertyChanged?.Invoke(this, new(nameof(CursorUsageStatus)));
            PropertyChanged?.Invoke(this, new(nameof(UpdateStatus)));
            PropertyChanged?.Invoke(this, new(nameof(UpdateMenuText)));
            PropertyChanged?.Invoke(this, new(nameof(UpdateDotToolTip)));
            PropertyChanged?.Invoke(this, new(nameof(BellToolTip)));
            UpdateUsage(_registry.GetAllAgents());
        }
    }
    // 자동 업데이트: 시작 시와 6시간마다 GitHub 최신 릴리스를 확인. 팝업으로 재촉하지 않고 헤더 점 + 우클릭 메뉴 문구만 바꾸며,
    // 설치는 사용자가 메뉴(또는 설정의 "지금 확인")에서 고르고 확인 창에 동의할 때만 진행
    private readonly AppUpdater _updater = new(DataDirectory);
    private bool _autoUpdateCheck = true;
    public bool AutoUpdateCheck { get => _autoUpdateCheck; set { SetField(ref _autoUpdateCheck, value, nameof(AutoUpdateCheck)); if (value) _ = CheckForUpdateAsync(false); } }
    public bool UpdateSupported => _updater.Supported;
    private string? _updateStatus;
    public string UpdateStatus { get => _updateStatus ?? (_updater.Supported ? Loc.F("Update.Current", _updater.CurrentText) : Loc.T("Update.DevBuild")); private set => SetField(ref _updateStatus, value, nameof(UpdateStatus)); }
    private UpdateRelease? _pendingUpdate;
    private UpdateRelease? PendingUpdate
    {
        get => _pendingUpdate;
        set
        {
            _pendingUpdate = value;
            PropertyChanged?.Invoke(this, new(nameof(UpdateMenuText)));
            PropertyChanged?.Invoke(this, new(nameof(UpdateDotVisibility)));
            PropertyChanged?.Invoke(this, new(nameof(UpdateDotToolTip)));
        }
    }
    // 개발 빌드(UpdateAsset 메타데이터 없음)에서도 메뉴는 보이되 비활성 + 이유 표시
    public string UpdateMenuText => !_updater.Supported ? Loc.T("Main.CheckUpdateDev") : PendingUpdate is { } r ? Loc.F("Main.InstallUpdate", r.Tag) : Loc.T("Main.CheckUpdate");
    public Visibility UpdateDotVisibility => PendingUpdate is null ? Visibility.Collapsed : Visibility.Visible;
    public string? UpdateDotToolTip => PendingUpdate is { } r ? Loc.F("Main.UpdateDotTip", r.Tag) : null;
    private bool _updateBusy;
    private async void StartUpdateTimer()
    {
        if (!_updater.Supported) return;
        await Task.Delay(TimeSpan.FromSeconds(15));
        using var timer = new PeriodicTimer(TimeSpan.FromHours(6));
        do { if (AutoUpdateCheck) await CheckForUpdateAsync(false); } while (await timer.WaitForNextTickAsync());
    }
    // manual이면 결과를 대화상자로 알리고, 새 버전이 있으면 바로 설치 여부를 묻는다
    public async Task CheckForUpdateAsync(bool manual)
    {
        if (!_updater.Supported || _updateBusy) return;
        _updateBusy = true;
        if (manual) UpdateStatus = Loc.T("Update.Checking");
        try
        {
            PendingUpdate = await _updater.CheckAsync();
            UpdateStatus = PendingUpdate is { } r ? Loc.F("Update.Available", r.Tag) : Loc.F("Update.UpToDate", _updater.CurrentText);
        }
        catch (Exception e) when (e is System.Net.Http.HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            if (manual) { UpdateStatus = Loc.F("Update.Failed", e.Message); MessageBox.Show(UpdateStatus, "Agent HUD"); }
            return;
        }
        finally { _updateBusy = false; }
        if (!manual) return;
        if (PendingUpdate is null) MessageBox.Show(UpdateStatus, "Agent HUD");
        else await InstallUpdateAsync();
    }
    public async Task InstallUpdateAsync()
    {
        if (PendingUpdate is not { } release || _updateBusy) return;
        if (MessageBox.Show(Loc.F("Update.Confirm", release.Tag, _updater.CurrentText), "Agent HUD", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        // 설치 폴더에 쓸 수 없으면 직접 받도록 릴리스 페이지를 연다
        if (!AppUpdater.CanWriteInstallDir()) { ShellOpen(release.PageUrl); UpdateStatus = Loc.T("Update.NotWritable"); return; }
        _updateBusy = true;
        UpdateStatus = Loc.F("Update.Downloading", release.Tag);
        try { await _updater.PrepareAsync(release); }
        catch (Exception e) { UpdateStatus = Loc.F("Update.Failed", e.Message); _updateBusy = false; MessageBox.Show(UpdateStatus, "Agent HUD"); return; }
        Close();
    }
    private void UpdateMenu_OnClick(object sender, RoutedEventArgs e) => _ = PendingUpdate is null ? CheckForUpdateAsync(true) : InstallUpdateAsync();
    private SettingsWindow? _settingsWindow;
    private void Settings_OnClick(object sender, RoutedEventArgs e)
    {
        if (_settingsWindow is not null) { _settingsWindow.Activate(); return; }
        _settingsWindow = new SettingsWindow { Owner = this, DataContext = this };
        _settingsWindow.Left = Math.Max(SystemParameters.VirtualScreenLeft, Left - _settingsWindow.Width - 8);
        _settingsWindow.Top = Top;
        _settingsWindow.Closed += (_, _) => { _settingsWindow = null; SavePlacement(); };
        _settingsWindow.Show();
    }
    public int ActiveCount => Sessions.Count(x => x.IsActive);
    public MemoStore Memos { get; } = new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentHud", "memos.json"));
    // 메모 아이콘 MultiBinding 갱신용 카운터
    public int MemoVersion { get; private set; }
    private readonly Dictionary<string, MemoWindow> _memoWindows = [];
    public event PropertyChangedEventHandler? PropertyChanged;

    public MainWindow()
    {
        InitializeComponent(); DataContext = this;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        _codex = new CodexProvider(home);
        _claudeApi.Updated += () => Dispatcher.BeginInvoke(() => { RefreshClaudeAccountUi(); UpdateUsage(_registry.GetAllAgents()); });
        Closed += (_, _) => { _claudeApi.Dispose(); _openCodeGo.Dispose(); _cursorUsage.Dispose(); _antigravity.Dispose(); _updater.Dispose(); };
        RefreshClaudeAccountUi();
        _openCodeGo.Updated += () => Dispatcher.BeginInvoke(() => { PropertyChanged?.Invoke(this, new(nameof(OpenCodeGoStatus))); UpdateUsage(_registry.GetAllAgents()); });
        _cursorUsage.Updated += () => Dispatcher.BeginInvoke(() => { PropertyChanged?.Invoke(this, new(nameof(CursorUsageStatus))); UpdateUsage(_registry.GetAllAgents()); });
        _antigravity.Updated += () => Dispatcher.BeginInvoke(() => UpdateUsage(_registry.GetAllAgents()));
        var antigravity = new AntigravityProvider(home);
        IAgentProvider[] providers = [new ClaudeCodeProvider(home), _codex, new OpenCodeProvider(home, dataHome: Environment.GetEnvironmentVariable("XDG_DATA_HOME")), new CursorProvider(), antigravity];
        // Paseo 모드에서도 Claude·Codex·Antigravity를 5초마다 확인해 Paseo가 모르는 헤드리스(`claude -p`, `codex exec`)와
        // 외부(터미널·VS Code)/누락 활성 세션을 보완 표시한다(로컬 스캔과 동시에 돌지 않으므로 같은 공급자 재사용)
        _sources = new SessionSourceController(() => new AgentDiscoveryService(providers, _registry), _registry, () => PaseoHome.Discover(home, Environment.GetEnvironmentVariable("PASEO_HOME"))?.Endpoint, headless: [providers[0], _codex, antigravity]);
        // 출처가 바뀌면 새 목록의 첫 상태는 알리지 않음(전환 때 소리·Discord가 몰아서 울리지 않게). Replace보다 먼저 와야 하므로 Invoke
        _sources.StateChanged += () => Dispatcher.Invoke(() =>
        {
            if (_sources.Source != _lastSource) { _lastSource = _sources.Source; _soundsPrimed = false; }
            PropertyChanged?.Invoke(this, new(nameof(PaseoStatus)));
            UpdateUsage(_registry.GetAllAgents());
        });
        _registry.Changed += (_, _) => Dispatcher.Invoke(UpdateSessions);
        ContentRendered += (_, _) => _desktopFollower ??= new VirtualDesktopFollower(new WindowInteropHelper(this).Handle);
        Closed += (_, _) => { _desktopFollower?.Dispose(); SleepInhibitor.Set(false); };
        _remote.Exited += () => Dispatcher.BeginInvoke(UpdateSessions);
        Closed += (_, _) => _magicListener?.Dispose();
        _discord.WebhookUrl = DiscordWebhookStore.Load();
        _discord.LogDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentHud");
        Loaded += (_, _) => { RestorePlacement(); _sources.Start();_claudeApi.Start(); _openCodeGo.Start(); _cursorUsage.Start(); _antigravity.Start(); StartUpdateTimer(); };
        Closing += OnClosing;
        // 최소화 중 세션 수가 바뀌어 폭이 변해도 오른쪽 끝을 고정
        SizeChanged += (_, _) => { if (_minimized) Left = _anchorRight - ActualWidth; };
        Memos.Changed += (_, _) => { MemoVersion++; PropertyChanged?.Invoke(this, new(nameof(MemoVersion))); };
    }
    private void UpdateSessions()
    {
        var all = _registry.GetAllAgents();
        // Paseo가 세션을 관리하는 동안 자동 재개는 하지 않음(Paseo 밖에 같은 대화의 프로세스를 하나 더 띄우게 됨)
        if (!_sources.IsPaseoActive) _resumer.Check(all);
        PropertyChanged?.Invoke(this, new(nameof(PaseoStatus)));
        // 띄운 Remote Control이 원격 입력을 기다리는 동안 다시 잠들지 않게 함
        SleepInhibitor.Set(_remote.IsRunning || all.Any(x => x.DisplayState is AgentState.Working or AgentState.Thinking or AgentState.Monitoring));
        // 헤드리스(claude -p, codex exec)는 한 줄씩 보여 주지 않고 에이전트별 "아이콘 + 실행 중 개수" 칸으로 묶으며, 완료 알림도 보내지 않는다.
        // Claude -p는 프로세스가 끝나면 IsHeadless가 풀리므로 한 번 헤드리스로 본 대화는 같은 대화가 대화형으로 다시 실행될 때까지 헤드리스로 취급
        foreach (var s in all) { if (s.IsHeadless) _headlessIds.Add(s.Id); else if (s.IsActive) _headlessIds.Remove(s.Id); }
        _headlessIds.IntersectWith(all.Select(x => x.Id));
        var headless = all.Where(x => _headlessIds.Contains(x.Id)).ToArray();
        var interactive = all.Where(x => !_headlessIds.Contains(x.Id)).ToArray();
        UpdateHeadlessGroups(headless);
        PlayStateSounds(interactive);
        // 숨긴 세션은 초기화 전까지 숨기되, 새로 대기·완료 상태가 되면 다시 표시
        foreach (var (id, seen) in _dismissed.ToArray())
        {
            if (all.FirstOrDefault(x => x.Id == id) is not { } s) _dismissed.Remove(id);
            else if (s.DisplayState != seen && NeedsAttention(s.DisplayState)) _dismissed.Remove(id);
            else _dismissed[id] = s.DisplayState;
        }
        var next = interactive.Where(x => !_dismissed.ContainsKey(x.Id) && (x.HasUnreadCompletion || x.IsActive || DateTime.UtcNow - x.LastActivityAt.ToUniversalTime() < TimeSpan.FromSeconds(30))).ToArray();
        _shownAgents = next.Concat(headless.Where(x => x.IsActive)).Select(x => x.AgentType).ToHashSet();
        foreach (var session in _limitNotifier.TakeDue(NotifyVisibleOnly ? next : interactive)) ShowLimitReset(session);
        for (var i = 0; i < next.Length; i++)
        {
            if (i >= Sessions.Count) Sessions.Add(next[i]);
            else if (Sessions[i] != next[i]) Sessions[i] = next[i];
        }
        while (Sessions.Count > next.Length) Sessions.RemoveAt(Sessions.Count - 1);
        UpdateUsage(all);
        PropertyChanged?.Invoke(this, new(nameof(ActiveCount)));
        PropertyChanged?.Invoke(this, new(nameof(HiddenCount)));
    }
    // 하단 사용량 막대. 목록에 보이는 세션이 있는 에이전트만 표시(× 로 숨긴 세션은 없는 것으로 봄)
    public ObservableCollection<UsageRow> UsageRows { get; } = [];
    private HashSet<AgentType> _shownAgents = [];
    // Claude는 서버 한도를 로컬에서 알 수 없어, 사용자가 정한 토큰 예산(백만 단위, 0이면 막대 없이 합계만)을 기준으로 함
    private readonly ClaudeLimitLinks _claudeLink = new(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentHud"));
    // 켜면 Claude Code 상태줄 스크립트를 등록해 서버 기준 한도를 받아옴(발견된 설정 루트마다 settings.json 수정). 기본값(default)
    // 사용자가 명시적으로 끈 것(false)과 "아직 물어본 적 없음"(null)을 구분해야 해서 선택 여부는 placement.json에 별도 저장
    private bool? _claudeLinkChoice;
    public bool ClaudeLimitLinked
    {
        get => _claudeLink.IsLinked;
        set
        {
            if (_claudeLink.IsLinked == value) { _claudeLinkChoice = value; return; }
            try { if (value) _claudeLink.Link(); else _claudeLink.Unlink(); _claudeLinkChoice = value; }
            catch (Exception e) { MessageBox.Show(this, e.Message, Loc.T("Error.ClaudeLinkFailed")); }
            PropertyChanged?.Invoke(this, new(nameof(ClaudeLimitLinked)));
            UpdateUsage(_registry.GetAllAgents());
        }
    }
    // claude.ai 사용량 API 연동(WebView 로그인 → sessionKey/org DPAPI 저장). 고급/비공식 옵션이라 명시적으로 켜야 하고(opt-in),
    // 5분마다 조회. VS Code 확장처럼 statusLine이 실행되지 않는 환경을 쓰는 사람을 위한 보조 경로
    private readonly ClaudeUsageApi _claudeApi = new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentHud"));
    public string ClaudeOrgId { get => _claudeApi.OrgId ?? ""; set { _claudeApi.OrgId = value; PropertyChanged?.Invoke(this, new(nameof(ClaudeOrgId))); } }
    public string ClaudeApiStatus => _claudeApi.Status;
    public bool ClaudeApiHasKey => _claudeApi.HasKey;
    public bool ClaudeApiEnabled
    {
        get => _claudeApi.Enabled;
        set
        {
            if (_claudeApi.Enabled == value) return;
            _claudeApi.Enabled = value;
            PropertyChanged?.Invoke(this, new(nameof(ClaudeApiEnabled)));
            PropertyChanged?.Invoke(this, new(nameof(ClaudeApiStatus)));
            UpdateUsage(_registry.GetAllAgents());
        }
    }
    public ObservableCollection<ClaudeApiAccount> ClaudeApiAccounts { get; } = [];
    public string ClaudeDetectedAccount { get; private set; } = "";
    private void RefreshClaudeAccountUi()
    {
        var accounts = _claudeApi.Accounts;
        for (var i = 0; i < accounts.Count; i++)
        {
            if (i >= ClaudeApiAccounts.Count) ClaudeApiAccounts.Add(accounts[i]);
            else if (ClaudeApiAccounts[i] != accounts[i]) ClaudeApiAccounts[i] = accounts[i];
        }
        while (ClaudeApiAccounts.Count > accounts.Count) ClaudeApiAccounts.RemoveAt(ClaudeApiAccounts.Count - 1);
        PropertyChanged?.Invoke(this, new(nameof(ClaudeOrgId)));
        PropertyChanged?.Invoke(this, new(nameof(ClaudeApiHasKey)));
        PropertyChanged?.Invoke(this, new(nameof(ClaudeApiStatus)));
        PropertyChanged?.Invoke(this, new(nameof(ClaudeDetectedAccount)));
    }
    public void LoginClaude(Window owner)
    {
        new ClaudeLoginWindow(_claudeApi, DataDirectory) { Owner = owner }.ShowDialog();
        RefreshClaudeAccountUi();
        UpdateUsage(_registry.GetAllAgents());
    }
    public Task RefreshClaudeAsync() => _claudeApi.RefreshAsync();
    public void LogoutClaude()
    {
        try { _claudeApi.ClearLogin(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { MessageBox.Show(this, Loc.T("Claude.LogoutFailed")); }
        RefreshClaudeAccountUi();
        UpdateUsage(_registry.GetAllAgents());
    }
    public void RemoveClaudeAccount(string orgId)
    {
        try { _claudeApi.RemoveAccount(orgId); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { MessageBox.Show(this, Loc.T("Claude.LogoutFailed")); }
        RefreshClaudeAccountUi();
        UpdateUsage(_registry.GetAllAgents());
    }
    private static readonly string DataDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentHud");
    private readonly OpenCodeGoUsageApi _openCodeGo = new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentHud"));
    private readonly CursorUsageApi _cursorUsage = new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentHud"));
    private readonly AntigravityUsageCli _antigravity = new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentHud"));
    public string OpenCodeWorkspaceId { get => _openCodeGo.WorkspaceId; set { _openCodeGo.WorkspaceId = value; PropertyChanged?.Invoke(this, new(nameof(OpenCodeWorkspaceId))); } }
    public string OpenCodeGoStatus => _openCodeGo.Status;
    public string CursorUsageStatus => _cursorUsage.Status;
    public void LoginOpenCode(Window owner) => new OpenCodeLoginWindow(_openCodeGo, DataDirectory) { Owner = owner }.ShowDialog();
    public void LoginCursor(Window owner) => new CursorLoginWindow(_cursorUsage, DataDirectory) { Owner = owner }.ShowDialog();
    public Task RefreshOpenCodeAsync() => _openCodeGo.RefreshAsync();
    public Task RefreshCursorAsync() => _cursorUsage.RefreshAsync();
    public void LogoutOpenCode()
    {
        try { _openCodeGo.ClearCookies(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { MessageBox.Show(this, Loc.T("Go.LogoutFailed")); }
    }
    public void LogoutCursor()
    {
        try { _cursorUsage.ClearCookies(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { MessageBox.Show(this, Loc.T("Cursor.LogoutFailed")); }
    }
    private double _claudeBudget5h, _claudeBudgetWeek;
    public double ClaudeBudget5h { get => _claudeBudget5h; set { value = Math.Max(0, value); if (_claudeBudget5h == value) return; _claudeBudget5h = value; PropertyChanged?.Invoke(this, new(nameof(ClaudeBudget5h))); UpdateUsage(_registry.GetAllAgents()); } }
    public double ClaudeBudgetWeek { get => _claudeBudgetWeek; set { value = Math.Max(0, value); if (_claudeBudgetWeek == value) return; _claudeBudgetWeek = value; PropertyChanged?.Invoke(this, new(nameof(ClaudeBudgetWeek))); UpdateUsage(_registry.GetAllAgents()); } }
    private void UpdateUsage(IReadOnlyCollection<AgentSession> all)
    {
        var now = DateTime.UtcNow;
        var rows = new List<UsageRow>();
        // Paseo 연결 중이면 데몬이 받아 둔 사용량(Claude oauth/usage, Codex wham/usage, agy 플러그인)을 우선 사용
        var paseo = _sources.IsPaseoActive ? _sources.PaseoUsage : [];
        bool FromPaseo(AgentType type) => paseo.Any(x => x.Agent == type);
        _antigravity.QueryPaused = FromPaseo(AgentType.Antigravity);
        var claude = all.Where(x => x.AgentType == AgentType.ClaudeCode).ToArray();
        if (claude.Length > 0 && FromPaseo(AgentType.ClaudeCode)) { rows.AddRange(PaseoRows(paseo, AgentType.ClaudeCode, now)); ClaudeDetectedAccount = ""; }
        else if (claude.Length > 0)
        {
            // 가장 최근 활동 Claude 세션의 organizationUuid로 사용량 API 계정을, 설정 루트로 statusLine 값을 고른다.
            var focus = claude.OrderByDescending(x => x.LastActivityAt).First();
            var orgId = focus.AccountOrgId;
            var accountLabel = focus.AccountEmail
                ?? _claudeApi.Accounts.FirstOrDefault(x => string.Equals(x.OrgId, orgId, StringComparison.OrdinalIgnoreCase))?.Label
                ?? orgId;
            ClaudeDetectedAccount = string.IsNullOrWhiteSpace(accountLabel) ? Loc.T("Claude.DetectedUnknown") : Loc.F("Claude.Detected", accountLabel);
            PropertyChanged?.Invoke(this, new(nameof(ClaudeDetectedAccount)));

            var apiSnap = orgId is not null ? _claudeApi.SnapshotFor(orgId)
                : _claudeApi.Accounts.Count == 1 ? _claudeApi.SnapshotFor(_claudeApi.Accounts[0].OrgId)
                : ClaudeLimitSnapshot.None;
            // statusLine 값은 설정 루트마다 따로 기록되므로 최근 세션의 루트 것만 쓴다(계정끼리 섞지 않음)
            _claudeLink.Sync(_claudeLinkChoice ?? _claudeLink.IsLinked);
            var statusSnap = _claudeLink.ReadSnapshot(focus.ClaudeConfigDir);
            // statusLine(기본, 공식 CLI 값)과 sessionKey API(선택, 비공식) 중 더 신선하고 유효한 쪽을 쓴다.
            // 정책은 ClaudeLimitPolicy.Pick에 있다(두 소스를 섞지 않고, 창별 resets_at도 따로 확인).
            var lastActivity = claude.Max(x => x.LastActivityAt).ToUniversalTime();
            var pick = ClaudeLimitPolicy.Pick(statusSnap, apiSnap, now, lastActivity);
            var sameOrgTokens = claude.Where(x => orgId is null || string.Equals(x.AccountOrgId, orgId, StringComparison.OrdinalIgnoreCase)).ToArray();
            rows.Add(ClaudeLimitRow("5h", pick.FiveHour, pick.FiveHourStale, pick.UpdatedAt, sameOrgTokens.Sum(x => x.Tokens5h), _claudeBudget5h, now));
            rows.Add(ClaudeLimitRow(UsageRow.Week, pick.SevenDay, pick.SevenDayStale, pick.UpdatedAt, sameOrgTokens.Sum(x => x.TokensWeek), _claudeBudgetWeek, now));
            // Fable 주간 한도는 응답에 있을 때만 한 줄 더(토큰 추정치로 대신하지 않음)
            if (pick.Fable is { } fable) rows.Add(ClaudeLimitRow(UsageRow.Fable, fable, pick.FableStale, pick.UpdatedAt, 0, 0, now));
        }
        else ClaudeDetectedAccount = "";
        // 한도는 계정 단위라 가장 최근 활동한 세션의 값을 사용
        if (all.Any(x => x.AgentType == AgentType.Codex) && FromPaseo(AgentType.Codex)) rows.AddRange(PaseoRows(paseo, AgentType.Codex, now));
        else if (all.Any(x => x.AgentType == AgentType.Codex))
        {
            var codex = all.Where(x => x.AgentType == AgentType.Codex && x.PrimaryLimit is not null).MaxBy(x => x.LastActivityAt);
            if (codex is null) rows.Add(new(AgentType.Codex, "", null, Loc.T("Usage.NoLimitInfo")));
            else
            {
                rows.Add(CodexRow(AgentType.Codex, "5h", codex.PrimaryLimit!, now));
                if (codex.SecondaryLimit is { } week) rows.Add(CodexRow(AgentType.Codex, UsageRow.Week, week, now));
            }
        }
        if (_openCodeGo.Latest is { } go)
        {
            rows.Add(CodexRow(AgentType.OpenCode, "5h", go.FiveHour, now) with { PacePercent = null });
            rows.Add(CodexRow(AgentType.OpenCode, UsageRow.Week, go.Week, now) with { PacePercent = null });
            rows.Add(CodexRow(AgentType.OpenCode, UsageRow.Month, go.Month, now) with { PacePercent = null });
        }
        else if (!string.IsNullOrEmpty(OpenCodeWorkspaceId)) rows.Add(new(AgentType.OpenCode, "Go", null, OpenCodeGoStatus));
        // Claude/Codex와 같이 활성 Cursor 세션이 있을 때만 게이지를 보여 준다(로그인만 된 상태에서는 숨김).
        if (all.Any(x => x.AgentType == AgentType.Cursor))
        {
            if (_cursorUsage.Latest is { } cursor)
            {
                if (cursor.Auto is { } auto) rows.Add(CodexRow(AgentType.Cursor, UsageRow.Auto, auto, now) with { PacePercent = null });
                if (cursor.Api is { } api) rows.Add(CodexRow(AgentType.Cursor, UsageRow.Api, api, now) with { PacePercent = null });
                if (cursor.Plan is { } plan) rows.Add(CodexRow(AgentType.Cursor, UsageRow.Plan, plan, now) with { PacePercent = null });
            }
            else if (_cursorUsage.HasCookies) rows.Add(new(AgentType.Cursor, "Cursor", null, CursorUsageStatus));
        }
        // agy는 세션 목록을 읽지 않으므로 설치·로그인돼 값이 있으면 표시. 한 번도 안 쓴 그룹(100%, 리셋 없음)은 숨기되 전부 미사용이면 첫 그룹만
        if (FromPaseo(AgentType.Antigravity)) rows.AddRange(PaseoRows(paseo, AgentType.Antigravity, now));
        else if (_antigravity.Latest is { } agy)
        {
            var groups = agy.Groups.Where(g => g.InUse).DefaultIfEmpty(agy.Groups[0]).ToArray();
            foreach (var group in groups)
            {
                var prefix = group == agy.Groups[0] ? null : group.Name[..Math.Min(1, group.Name.Length)] + " ";
                if (group.FiveHour is { } five) rows.Add(CodexRow(AgentType.Antigravity, "5h", five, now) with { Prefix = prefix, GroupName = group.Name });
                if (group.Week is { } week) rows.Add(CodexRow(AgentType.Antigravity, UsageRow.Week, week, now) with { Prefix = prefix, GroupName = group.Name });
            }
        }
        // 이미지 생성 한도는 /usage에 없어 로그에서 추정. 한도를 아직 못 배웠으면(소진된 적 없음) 장수만 글자로
        if (_antigravity.ImageQuota is { } img)
        {
            var row = CodexRow(AgentType.Antigravity, UsageRow.Image, new(img.Exhausted ? 100 : img.Cap is { } c ? Math.Min(100, img.Used * 100.0 / c) : 0, img.ResetsAt), now) with { PacePercent = null, GroupName = Loc.T("Usage.ImageGroup"), TextToolTip = Loc.T("Usage.ImageTip") };
            rows.Add(img.Cap is { } cap ? row with { BarLabel = $"{Math.Max(0, cap - img.Used)}/{cap}" }
                : row with { UsedPercent = null, Text = Loc.F("Usage.ImageCount", img.Used) + (row.Text.Length > 0 ? " · " + row.Text : "") });
        }
        rows.RemoveAll(x => !_shownAgents.Contains(x.AgentType));
        if (!ShowPaceMarker) for (var i = 0; i < rows.Count; i++) rows[i] = rows[i] with { PacePercent = null };
        for (var i = 0; i < rows.Count; i++)
        {
            if (i >= UsageRows.Count) UsageRows.Add(rows[i]);
            else if (UsageRows[i] != rows[i]) UsageRows[i] = rows[i];
        }
        while (UsageRows.Count > rows.Count) UsageRows.RemoveAt(UsageRows.Count - 1);
    }
    // Paseo 사용량 → 게이지. 한도 그룹이 여럿이면(Antigravity: Gemini / Claude & GPT) 쓴 적 있는 그룹만, 전부 미사용이면 첫 그룹만(agy 표시와 같은 규칙)
    private static IEnumerable<UsageRow> PaseoRows(IReadOnlyList<PaseoLimit> all, AgentType type, DateTime now)
    {
        var groups = all.Where(x => x.Agent == type).GroupBy(x => x.Group ?? "").ToArray();
        var first = groups[0].Key;
        var shown = groups.Where(g => g.Any(x => x.Window.UsedPercent > 0 || x.Window.ResetsAt != DateTime.MaxValue)).DefaultIfEmpty(groups[0]);
        foreach (var group in shown)
            foreach (var limit in group)
            {
                var row = CodexRow(type, limit.Label, limit.Window, now);
                // 눈금 계산(CodexRow)은 5시간·7일 창만 맞으므로 다른 길이는 숨김
                if (limit.Length != TimeSpan.FromHours(5) && limit.Length != TimeSpan.FromDays(7)) row = row with { PacePercent = null };
                yield return group.Key.Length == 0 ? row : row with { Prefix = group.Key == first ? null : group.Key[..1] + " ", GroupName = group.Key };
            }
    }
    private static UsageRow ClaudeRow(string label, long tokens, double budgetM) =>
        budgetM <= 0 ? new(AgentType.ClaudeCode, label, null, Loc.F("Usage.Tokens", FormatTokens(tokens)))
        : new(AgentType.ClaudeCode, label, Math.Min(100, tokens / (budgetM * 1_000_000) * 100), $"{FormatTokens(tokens)}/{budgetM:0.#}M");
    // 한도 창이 없으면(두 소스 모두 값 없음) 토큰 예산 추정치로, 있지만 오래됐으면 "Stale"로(창의 ResetsAt마저
    // 지났으면 숫자 없이 "Stale"만), 아니면 실제 게이지로
    private static UsageRow ClaudeLimitRow(string label, LimitWindow? window, bool stale, DateTime updatedAtUtc, long tokens, double budgetM, DateTime now) =>
        window is null ? ClaudeRow(label, tokens, budgetM)
        : !stale ? CodexRow(AgentType.ClaudeCode, label, window, now)
        : new(AgentType.ClaudeCode, label, null, window.ResetsAt <= now ? Loc.T("Usage.Stale") : Loc.F("Usage.StaleValue", window.UsedPercent))
            { TextToolTip = Loc.F("Usage.StaleTip", updatedAtUtc.ToLocalTime()) };
    private static UsageRow CodexRow(AgentType agent, string label, LimitWindow window, DateTime now)
    {
        var used = window.PercentAt(now);
        var left = window.ResetsAt - now;
        var reset = left <= TimeSpan.Zero || left > TimeSpan.FromDays(label is UsageRow.Month or UsageRow.Plan ? 32 : 8) ? "" : left.TotalHours >= 24 ? Loc.F("Usage.ResetDays", left.TotalDays) : Loc.F("Usage.ResetHoursMinutes", (int)left.TotalHours, left.Minutes);
        // 균등하게 쓴다고 가정한 권장 잔량 = 창에서 남은 시간의 비율
        var length = label == "5h" ? TimeSpan.FromHours(5) : TimeSpan.FromDays(7);
        double? pace = left <= TimeSpan.Zero || left > length ? null : left / length * 100;        return new(agent, label, used, reset, pace);
    }
    private static string FormatTokens(long n) => n >= 1_000_000 ? $"{n / 1_000_000.0:0.0}M" : n >= 1_000 ? $"{n / 1_000.0:0.0}K" : n.ToString();
    private static bool NeedsAttention(AgentState state) => state is AgentState.WaitingForInput or AgentState.WaitingForApproval or AgentState.Completed;
    private void Header_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e) { if (e.ClickCount == 2) ToggleMinimized(); else DragMove(); }
    // 숨기기(×)를 연타하면 아래 행이 올라와 두 번째 클릭이 그 행의 더블클릭으로 인식되므로, 직전 숨기기 직후의 더블클릭은 무시
    private long _lastDismissTick = long.MinValue / 2;
    private void List_OnMouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (Environment.TickCount64 - _lastDismissTick < 600) return;
        if (ItemsControl.ContainerFromElement((ListBox)sender, (DependencyObject)e.OriginalSource) is ListBoxItem { DataContext: AgentSession session })
        {
            _registry.AcknowledgeCompletion(session.Id);
            OpenInVsCode(session);
        }
        else ToggleExpanded();
    }
    private static async void OpenInVsCode(AgentSession session)
    {
        if (session.PaseoAgentId is { } agentId) { OpenInPaseo(agentId); return; }
        var path = session.WorktreePath ?? session.ProjectPath;
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) return;
        if (session.AgentType == AgentType.Cursor)
        {
            // No verified cursor:// deep link for a composer id; open the project in Cursor only.
            try { using var cursor = Process.Start(new ProcessStartInfo("cmd.exe") { ArgumentList = { "/c", "cursor", path }, CreateNoWindow = true, UseShellExecute = false }); if (cursor is not null) await cursor.WaitForExitAsync(); }
            catch { ShellOpen("cursor://file/" + path.Replace('\\', '/')); }
            return;
        }
        // 프로젝트 창을 먼저 활성화해야 vscode:// URI가 그 창으로 전달됨
        try { using var code = Process.Start(new ProcessStartInfo("cmd.exe") { ArgumentList = { "/c", "code", path }, CreateNoWindow = true, UseShellExecute = false }); if (code is not null) await code.WaitForExitAsync(); }
        catch { ShellOpen("vscode://file/" + path.Replace('\\', '/')); }
        if (session.ConversationUri is { } uri) { await Task.Delay(700); ShellOpen(uri); }
    }
    // Paseo.exe에 딥링크를 인자로 넘기면 실행 중인 인스턴스가 해당 에이전트를 연다(새 프로세스는 single-instance로 바로 종료).
    // 실행 파일이나 서버 ID를 못 찾거나 실패하면 Paseo 창만 앞으로 가져온다
    private static void OpenInPaseo(string agentId)
    {
        PaseoWindows.AllowForeground();
        if (PaseoWindows.ExecutablePath() is { } exe && PaseoHome.Discover(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Environment.GetEnvironmentVariable("PASEO_HOME"))?.ServerId is { } serverId)
        {
            try { using var p = Process.Start(new ProcessStartInfo(exe) { ArgumentList = { PaseoHome.AgentDeepLink(serverId, agentId) }, UseShellExecute = false }); return; }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { }
        }
        PaseoWindows.Focus();
    }
    private static void ShellOpen(string target) { try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); } catch { } }
    private void ToggleExpanded()
    {
        if (!_expanded)
        {
            _compactSize = new Size(ActualWidth, ActualHeight);
            Width = Math.Max(430, ActualWidth);
            Height = Math.Max(ActualHeight, Math.Clamp(70 + Sessions.Count * 30, 180, 620));
        }
        else { Width = _compactSize.Width; Height = _compactSize.Height; }
        _expanded = !_expanded;
    }
    private void Minimize_OnClick(object sender, RoutedEventArgs e) => ToggleMinimized();
    private void Mini_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2) { ToggleMinimized(); return; }
        DragMove();
        _anchorRight = Left + ActualWidth;
    }
    private void ToggleMinimized()
    {
        _minimized = !_minimized;
        FullView.Visibility = _minimized ? Visibility.Collapsed : Visibility.Visible;
        MiniView.Visibility = _minimized ? Visibility.Visible : Visibility.Collapsed;
        if (_minimized)
        {
            _restoreSize = new Size(ActualWidth, ActualHeight);
            _anchorRight = Left + ActualWidth;
            MinWidth = MinHeight = 0;
            Frame.Padding = new Thickness(4, 2, 4, 2);
            ResizeMode = ResizeMode.NoResize;
            SizeToContent = SizeToContent.WidthAndHeight;
        }
        else
        {
            SizeToContent = SizeToContent.Manual;
            ResizeMode = ResizeMode.CanResizeWithGrip;
            Frame.Padding = new Thickness(14);
            MinWidth = 240; MinHeight = 100;
            Left = _anchorRight - _restoreSize.Width;
            Width = _restoreSize.Width; Height = _restoreSize.Height;
        }
        ApplyPillVisibility();
    }
    private void Memo_OnClick(object sender, RoutedEventArgs e) => ShowMemo("", Loc.T("Main.Memo"), Memos.Global, Memos.SetGlobal);
    private void ProjectMemo_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: AgentSession session }) ShowProjectMemo(session);
    }
    private void MemoIcon_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: AgentSession session }) return;
        e.Handled = true;
        ShowProjectMemo(session);
    }
    private void ShowProjectMemo(AgentSession session)
    {
        if (session.ProjectPath is not { } path || string.IsNullOrWhiteSpace(path)) return;
        ShowMemo("project:" + path.ToUpperInvariant(), Loc.F("Memo.ProjectHeader", session.ProjectName), Memos.GetProject(path) ?? "", text => Memos.SetProject(path, text));
    }
    // 같은 대상의 메모 창이 이미 열려 있으면 앞으로 가져오고, 없으면 HUD 왼쪽에 새로 연다
    private void ShowMemo(string key, string header, string text, Action<string> save)
    {
        if (_memoWindows.TryGetValue(key, out var open)) { open.Activate(); return; }
        var w = new MemoWindow(header, text, save) { Owner = this };
        w.Left = Math.Max(SystemParameters.VirtualScreenLeft, Left - w.Width - 8 - _memoWindows.Count * 24);
        w.Top = Top + _memoWindows.Count * 24;
        w.Closed += (_, _) => _memoWindows.Remove(key);
        _memoWindows[key] = w;
        w.Show();
    }
    private void Dismiss_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: AgentSession session }) return;
        _lastDismissTick = Environment.TickCount64;
        // 완료 표시는 확인 처리해 숨긴 직후 다시 나타나지 않게 함
        _dismissed[session.Id] = session.HasUnreadCompletion ? AgentState.Idle : session.DisplayState;
        if (session.HasUnreadCompletion) _registry.AcknowledgeCompletion(session.Id);
        UpdateSessions();
    }
    private void ResetHidden_OnClick(object sender, RoutedEventArgs e) { _dismissed.Clear(); UpdateSessions(); }
    private void Close_OnClick(object sender, RoutedEventArgs e) => Close();
    private async void OnClosing(object? sender, CancelEventArgs e)
    {
        foreach (var w in _memoWindows.Values.ToArray()) w.Close();
        foreach (var w in _notifications.ToArray()) w.Close();
        SavePlacement();
        _paseoWatcher?.Dispose();
        await _sources.DisposeAsync();
    }
    private static string PlacementPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentHud", "placement.json");
    private void RestorePlacement()
    {
        try { if (File.Exists(PlacementPath)) { var p = JsonSerializer.Deserialize<Placement>(File.ReadAllText(PlacementPath)); if (p is not null) { UiLanguage = p.Language ?? Loc.Auto; ShowWaitingSymbols = p.ShowWaitingSymbols; ShowPaceMarker = p.ShowPaceMarker; CodexActiveMinutes = p.CodexActiveMinutes; AutoResume = p.AutoResume; NotifyLimitReset = p.NotifyLimitReset; NotifyVisibleOnly = p.NotifyVisibleOnly; ClaudeOrgId = p.ClaudeOrgId ?? ""; OpenCodeWorkspaceId = p.OpenCodeWorkspaceId ?? ""; ClaudeBudget5h = p.ClaudeBudget5h; ClaudeBudgetWeek = p.ClaudeBudgetWeek; _autoUpdateCheck = p.AutoUpdateCheck; DiscordEnabled = p.DiscordEnabled; DiscordNotifyAsk = p.DiscordNotifyAsk; DiscordNotifyComplete = p.DiscordNotifyComplete; NotificationsEnabled = p.NotificationsEnabled; RemoteControlPort = p.RemoteControlPort; RemoteControlPassword = p.RemoteControlPassword ?? ""; RemoteControlOnWake = p.RemoteControlOnWake; PaseoModeName = p.PaseoMode ?? nameof(PaseoMode.Auto); PillOnlyWhenPaseoMinimized = p.PillOnlyWhenPaseoMinimized; if (p.ResumePrompt is { } prompt) ResumePrompt = prompt; CompleteSoundEnabled = p.CompleteSoundEnabled && p.CompleteSound != SoundSetting.Off; CompleteSound = p.CompleteSound == SoundSetting.Off ? "Asterisk" : p.CompleteSound; CompleteSoundFile = p.CompleteSoundFile ?? ""; AskSoundEnabled = p.AskSoundEnabled && p.AskSound != SoundSetting.Off; AskSound = p.AskSound == SoundSetting.Off ? "Exclamation" : p.AskSound; AskSoundFile = p.AskSoundFile ?? ""; Left = p.Left; Top = p.Top; if (double.IsFinite(p.Width) && p.Width >= MinWidth) Width = p.Width; if (double.IsFinite(p.Height) && p.Height >= MinHeight) Height = p.Height; ApplyClaudeLimitDefaults(p); } } else { Left = SystemParameters.WorkArea.Right - Width - 20; Top = 20; ApplyClaudeLimitDefaults(null); } } catch { Left = SystemParameters.WorkArea.Right - Width - 20; Top = 20; ApplyClaudeLimitDefaults(null); }
    }
    // 기존 사용자 마이그레이션: placement.json에 선택 기록이 없으면(처음 실행 또는 이전 버전 업그레이드) statusLine을
    // 조용히 한 번 연동(기본값, 실패해도 다음 실행에서 재시도). usage API는 이미 로그인해 둔
    // 사용자만 자동으로 opt-in 상태로 넘어가고, 그 외에는 꺼진 채로 시작한다(새로운 고급 옵션이므로)
    private void ApplyClaudeLimitDefaults(Placement? p)
    {
        _claudeApi.Enabled = p?.ClaudeApiEnabled ?? (_claudeApi.HasKey && !string.IsNullOrWhiteSpace(ClaudeOrgId));
        if (p?.ClaudeLinkEnabled is { } linked) { if (linked && !_claudeLink.IsLinked) _claudeLink.LinkQuietly(); }
        else if (!_claudeLink.IsLinked && _claudeLink.LinkQuietly()) _claudeLinkChoice = true;
    }
    private void SavePlacement()
    {
        try { Directory.CreateDirectory(Path.GetDirectoryName(PlacementPath)!); var p = _minimized ? new Placement(_anchorRight - _restoreSize.Width, Top, _restoreSize.Width, _restoreSize.Height) : new Placement(Left, Top, ActualWidth, ActualHeight); File.WriteAllText(PlacementPath, JsonSerializer.Serialize(p with { Language = UiLanguage, ShowWaitingSymbols = ShowWaitingSymbols, ShowPaceMarker = ShowPaceMarker, CodexActiveMinutes = CodexActiveMinutes, AutoResume = AutoResume, ResumePrompt = _resumer.CustomPrompt, NotifyLimitReset = NotifyLimitReset, NotifyVisibleOnly = NotifyVisibleOnly, ClaudeOrgId = ClaudeOrgId, OpenCodeWorkspaceId = OpenCodeWorkspaceId, ClaudeBudget5h = ClaudeBudget5h, ClaudeBudgetWeek = ClaudeBudgetWeek, CompleteSound = CompleteSound, CompleteSoundFile = CompleteSoundFile, AskSound = AskSound, AskSoundFile = AskSoundFile, CompleteSoundEnabled = CompleteSoundEnabled, AskSoundEnabled = AskSoundEnabled, ClaudeLinkEnabled = _claudeLinkChoice ?? ClaudeLimitLinked, ClaudeApiEnabled = ClaudeApiEnabled, AutoUpdateCheck = AutoUpdateCheck, DiscordEnabled = DiscordEnabled, DiscordNotifyAsk = DiscordNotifyAsk, DiscordNotifyComplete = DiscordNotifyComplete, NotificationsEnabled = NotificationsEnabled, RemoteControlOnWake = RemoteControlOnWake, RemoteControlPort = RemoteControlPort, RemoteControlPassword = RemoteControlPassword.Length == 0 ? null : RemoteControlPassword, PaseoMode = PaseoModeName, PillOnlyWhenPaseoMinimized = PillOnlyWhenPaseoMinimized })); } catch { }
    }
    private sealed record Placement(double Left, double Top, double Width = 280, double Height = 220, bool ShowWaitingSymbols = false, int CodexActiveMinutes = 5, bool AutoResume = false, string? ResumePrompt = null, bool NotifyLimitReset = true, bool NotifyVisibleOnly = true, double ClaudeBudget5h = 0, double ClaudeBudgetWeek = 0, string? ClaudeOrgId = null, string CompleteSound = "Asterisk", string? CompleteSoundFile = null, string AskSound = "Exclamation", string? AskSoundFile = null, bool CompleteSoundEnabled = true, bool AskSoundEnabled = true, string? Language = null, string? OpenCodeWorkspaceId = null, bool? ClaudeLinkEnabled = null, bool? ClaudeApiEnabled = null, bool AutoUpdateCheck = true, bool ShowPaceMarker = true, bool DiscordEnabled = false, bool DiscordNotifyAsk = true, bool DiscordNotifyComplete = true, bool NotificationsEnabled = true, bool RemoteControlOnWake = false, int RemoteControlPort = 9, string? RemoteControlPassword = null, string? PaseoMode = null, bool PillOnlyWhenPaseoMinimized = false);
}


// 헤더·알약의 헤드리스 묶음 한 칸: 에이전트 아이콘 + 실행 중 개수, 말풍선에 제목 목록
public sealed record HeadlessGroup(AgentType AgentType, int Running, string Tip, bool HasProblem)
{
    public System.Windows.Media.Brush CountBrush => HasProblem ? System.Windows.Media.Brushes.IndianRed : System.Windows.Media.Brushes.White;
}

// 하단 사용량 한 줄. UsedPercent가 null이면 막대 없이 텍스트만
public sealed record UsageRow(AgentType AgentType, string Label, double? UsedPercent, string Text, double? PacePercent = null)
{
    // "Stale"(오래됨) 표시에 왜 그런지 설명하는 말풍선. null이면 기본 BarToolTip만 보임
    public string? TextToolTip { get; init; }
    // 권장 잔량 눈금 위치(막대를 PaceLeft:PaceRight로 분할). 값이 없으면 눈금을 숨김
    public System.Windows.GridLength PaceLeft => new(PacePercent ?? 0, System.Windows.GridUnitType.Star);
    public System.Windows.GridLength PaceRight => new(100 - (PacePercent ?? 0), System.Windows.GridUnitType.Star);
    public System.Windows.Visibility PaceVisibility => PacePercent is null ? System.Windows.Visibility.Collapsed : System.Windows.Visibility.Visible;
    public const string Week = "week";
    public const string Month = "month";
    public const string Auto = "auto";
    public const string Api = "api";
    public const string Plan = "plan";
    public const string Fable = "Fable";
    public const string Image = "image";
    public string DisplayLabel => Prefix + Label switch
    {
        Week => Loc.T("Usage.Week"), Month => Loc.T("Usage.Month"), Auto => Loc.T("Usage.Auto"), Api => Loc.T("Usage.Api"), Plan => Loc.T("Usage.Plan"), Image => Loc.T("Usage.Image"), _ => Label
    };
    public string? BarToolTip => PacePercent is { } p ? Loc.F("Usage.PaceTip", p) : null;
    // 같은 에이전트에 한도 그룹이 여럿일 때(Antigravity: Gemini / Claude·GPT) 라벨 앞 접두어와 아이콘 말풍선용 그룹 이름
    public string? Prefix { get; init; }
    public string? GroupName { get; init; }
    public string AgentName => (AgentType switch { AgentType.ClaudeCode => "Claude", AgentType.OpenCode => "OpenCode", AgentType.Cursor => "Cursor", AgentType.Antigravity => "Antigravity", _ => "Codex" })
        + (GroupName is { Length: > 0 } g ? " · " + g : "");
    // 게이지는 남은 비율을 채움
    public double Value => 100 - (UsedPercent ?? 0);
    // 퍼센트 대신 막대에 쓸 글자(Antigravity 이미지: 남은 장수/한도)
    public string? BarLabel { get; init; }
    public string BarText => BarLabel ?? $"{Value:0}%";
    public System.Windows.Visibility BarVisibility => UsedPercent is null ? System.Windows.Visibility.Collapsed : System.Windows.Visibility.Visible;
    public System.Windows.Media.Brush Fill => UsedPercent switch
    {
        >= 90 => System.Windows.Media.Brushes.IndianRed,
        >= 70 => System.Windows.Media.Brushes.Goldenrod,
        _ => System.Windows.Media.Brushes.SteelBlue
    };
}
