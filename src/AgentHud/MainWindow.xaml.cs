using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using AgentHud.Models;
using AgentHud.Settings;
using AgentHud.ViewModels;
using AgentHud.Windows;

namespace AgentHud;

// 순수 창 제어 Shell (드래그 · 확장/최소화 · 알약 표시 · 가상 데스크톱 · 자식 창 관리)
public partial class MainWindow : Window
{
    private readonly HudApplication _app;
    private bool _expanded;
    private Size _compactSize = new(280, 220);
    private bool _minimized;
    private Size _restoreSize;
    private double _anchorRight;
    private long _lastDismissTick = long.MinValue / 2;

    private VirtualDesktopFollower? _desktopFollower;
    private PaseoWindowWatcher? _paseoWatcher;
    private SettingsWindow? _settingsWindow;
    private readonly Dictionary<string, MemoWindow> _memoWindows = [];

    public MainWindow()
    {
        InitializeComponent();
        _app = new HudApplication(Dispatcher, Close);
        DataContext = _app.Hud;

        _app.PillPolicyChanged += OnPillPolicyChanged;
        ContentRendered += (_, _) => _desktopFollower ??= new VirtualDesktopFollower(new WindowInteropHelper(this).Handle);
        Loaded += OnLoaded;
        Closing += OnClosing;
        SizeChanged += (_, _) => { if (_minimized) Left = _anchorRight - ActualWidth; };
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        var (window, loaded) = _app.RestoreSettings();
        if (loaded && window.Left is { } left && window.Top is { } top)
        {
            Left = left;
            Top = top;
            if (double.IsFinite(window.Width) && window.Width >= MinWidth) Width = window.Width;
            if (double.IsFinite(window.Height) && window.Height >= MinHeight) Height = window.Height;
        }
        else
        {
            Left = SystemParameters.WorkArea.Right - Width - 20;
            Top = 20;
        }
        OnPillPolicyChanged();
        _app.Start();
    }

    private async void OnClosing(object? sender, CancelEventArgs e)
    {
        foreach (var w in _memoWindows.Values.ToArray()) w.Close();
        SaveSettings();
        _paseoWatcher?.Dispose();
        _desktopFollower?.Dispose();
        await _app.DisposeAsync();
    }

    private void SaveSettings()
    {
        var window = _minimized
            ? new WindowSettings(_anchorRight - _restoreSize.Width, Top, _restoreSize.Width, _restoreSize.Height)
            : new WindowSettings(Left, Top, ActualWidth, ActualHeight);
        _app.SaveSettings(window);
    }

    private void OnPillPolicyChanged()
    {
        _paseoWatcher?.Dispose();
        _paseoWatcher = null;
        if (_app.PillOnlyWhenPaseoMinimized)
        {
            _paseoWatcher = new PaseoWindowWatcher();
            _paseoWatcher.Changed += ApplyPillVisibility;
        }
        ApplyPillVisibility();
    }

    private void ApplyPillVisibility()
    {
        var hide = _minimized && _app.PillOnlyWhenPaseoMinimized && PaseoWindows.AllMinimized() == false;
        if (hide && IsVisible) Hide();
        else if (!hide && !IsVisible && IsLoaded) { ShowActivated = false; Show(); }
    }

    private void Header_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2) ToggleMinimized();
        else DragMove();
    }

    private void Mini_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2) { ToggleMinimized(); return; }
        DragMove();
        _anchorRight = Left + ActualWidth;
    }

    private void List_OnMouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        // 숨기기(×) 연타 직후 올라온 아래 행의 더블클릭 오인 방지
        if (Environment.TickCount64 - _lastDismissTick < 600) return;
        if (ItemsControl.ContainerFromElement((ListBox)sender, (DependencyObject)e.OriginalSource) is ListBoxItem { DataContext: SessionRowViewModel row })
            _app.OpenSession(row.Session);
        else
            ToggleExpanded();
    }

    private void ToggleExpanded()
    {
        if (!_expanded)
        {
            _compactSize = new Size(ActualWidth, ActualHeight);
            Width = Math.Max(430, ActualWidth);
            Height = Math.Max(ActualHeight, Math.Clamp(70 + _app.Hud.Sessions.Count * 30, 180, 620));
        }
        else
        {
            Width = _compactSize.Width;
            Height = _compactSize.Height;
        }
        _expanded = !_expanded;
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
            MinWidth = 240;
            MinHeight = 100;
            Left = _anchorRight - _restoreSize.Width;
            Width = _restoreSize.Width;
            Height = _restoreSize.Height;
        }
        ApplyPillVisibility();
    }

    private void Minimize_OnClick(object sender, RoutedEventArgs e) => ToggleMinimized();
    private void Close_OnClick(object sender, RoutedEventArgs e) => Close();
    private void Bell_OnClick(object sender, RoutedEventArgs e) { _app.ToggleNotifications(); SaveSettings(); }
    private void UpdateMenu_OnClick(object sender, RoutedEventArgs e) => _ = _app.CheckOrInstallUpdateAsync();
    private void ResetHidden_OnClick(object sender, RoutedEventArgs e) => _app.ResetDismissed();

    private void Dismiss_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: SessionRowViewModel row }) return;
        _lastDismissTick = Environment.TickCount64;
        _app.DismissSession(row.Id);
    }

    private void Settings_OnClick(object sender, RoutedEventArgs e)
    {
        if (_settingsWindow is not null) { _settingsWindow.Activate(); return; }
        _settingsWindow = new SettingsWindow { Owner = this, DataContext = _app.Settings };
        _settingsWindow.Left = Math.Max(SystemParameters.VirtualScreenLeft, Left - _settingsWindow.Width - 8);
        _settingsWindow.Top = Top;
        _settingsWindow.Closed += (_, _) => { _settingsWindow = null; SaveSettings(); };
        _settingsWindow.Show();
    }

    private void Memo_OnClick(object sender, RoutedEventArgs e) =>
        ShowMemo("", Loc.T("Main.Memo"), _app.Memos.Global, _app.Memos.SetGlobal);

    private void ProjectMemo_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: SessionRowViewModel row }) ShowProjectMemo(row.Session);
    }

    private void MemoIcon_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: SessionRowViewModel row }) return;
        e.Handled = true;
        ShowProjectMemo(row.Session);
    }

    private void ShowProjectMemo(AgentSession session)
    {
        if (session.ProjectPath is not { } path || string.IsNullOrWhiteSpace(path)) return;
        ShowMemo("project:" + path.ToUpperInvariant(), Loc.F("Memo.ProjectHeader", session.ProjectName),
            _app.Memos.GetProject(path) ?? "", text => _app.Memos.SetProject(path, text));
    }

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
}
