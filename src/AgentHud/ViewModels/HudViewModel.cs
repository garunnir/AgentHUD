using System.Collections.ObjectModel;
using System.Windows;
using AgentHud.Sessions;
using AgentHud.Usage;

namespace AgentHud.ViewModels;

// MainWindow 전용 바인딩 ViewModel
public sealed class HudViewModel : ObservableObject
{
    private readonly HudApplication _app;
    private int _activeCount;
    private int _hiddenCount;
    private int _memoVersion;

    public HudViewModel(HudApplication app)
    {
        _app = app;
        _app.Memos.Changed += (_, _) => { MemoVersion++; OnPropertyChanged(nameof(MemoVersion)); };
    }

    public ObservableCollection<SessionRowViewModel> Sessions { get; } = [];
    public ObservableCollection<HeadlessGroupViewModel> HeadlessGroups { get; } = [];
    public ObservableCollection<UsageRowViewModel> UsageRows { get; } = [];

    public MemoStore Memos => _app.Memos;
    public int MemoVersion { get => _memoVersion; private set => SetField(ref _memoVersion, value); }
    public int ActiveCount { get => _activeCount; private set => SetField(ref _activeCount, value); }
    public int HiddenCount { get => _hiddenCount; private set => SetField(ref _hiddenCount, value); }

    public bool ShowWaitingSymbols => _app.ShowWaitingSymbols;
    public bool NotificationsEnabled => _app.NotificationsEnabled;
    public string BellGlyph => NotificationsEnabled ? "\uEA8F" : "\uE7ED";
    public string BellToolTip => Loc.T(NotificationsEnabled ? "Main.NotificationsOn" : "Main.NotificationsOff");

    public bool UpdateSupported => _app.Updates.Supported;
    public string UpdateMenuText => _app.Updates.MenuText;
    public Visibility UpdateDotVisibility => _app.Updates.DotVisibility;
    public string? UpdateDotToolTip => _app.Updates.DotToolTip;

    public void ApplySessionSnapshot(SessionSnapshot snapshot)
    {
        CollectionSync.Sync(Sessions, snapshot.Visible.Select(s => new SessionRowViewModel(s)).ToArray());
        CollectionSync.Sync(HeadlessGroups, snapshot.HeadlessGroups.Select(HeadlessGroupViewModel.FromSummary).ToArray());
        ActiveCount = snapshot.ActiveVisibleCount;
        HiddenCount = snapshot.HiddenCount;
    }

    public void ApplyUsage(IReadOnlyList<UsageEntry> entries) =>
        CollectionSync.Sync(UsageRows, entries.Select(UsageRowViewModel.FromEntry).ToArray());

    public void RefreshNotificationsUi()
    {
        OnPropertyChanged(nameof(NotificationsEnabled));
        OnPropertyChanged(nameof(BellGlyph));
        OnPropertyChanged(nameof(BellToolTip));
    }

    public void RefreshWaitingSymbols() => OnPropertyChanged(nameof(ShowWaitingSymbols));

    public void RefreshUpdateUi()
    {
        OnPropertyChanged(nameof(UpdateMenuText));
        OnPropertyChanged(nameof(UpdateDotVisibility));
        OnPropertyChanged(nameof(UpdateDotToolTip));
    }

    public void RefreshLocalization(SessionSnapshot current)
    {
        Sessions.Clear();
        ApplySessionSnapshot(current);
        RefreshNotificationsUi();
        RefreshUpdateUi();
    }
}
