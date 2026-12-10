using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using AgentHud.ViewModels;

namespace AgentHud;

public partial class SettingsWindow : Window
{
    public SettingsWindow()
    {
        InitializeComponent();
        MaxHeight = Math.Max(200, SystemParameters.WorkArea.Height - 40);
    }

    private SettingsViewModel? ViewModel => DataContext as SettingsViewModel;

    private void Header_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e) => DragMove();
    private void Close_OnClick(object sender, RoutedEventArgs e) => Close();

    private void BrowseSound_OnClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } vm || sender is not FrameworkElement { Tag: string slot }) return;
        var dialog = new Microsoft.Win32.OpenFileDialog { Filter = Loc.T("Sound.FileFilter"), Title = Loc.T("Sound.PickTitle") };
        if (dialog.ShowDialog(this) == true) vm.SetSoundFile(slot, dialog.FileName);
    }

    private void TestSound_OnClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel is { } vm && sender is FrameworkElement { Tag: string slot }) vm.PreviewSound(slot);
    }

    private void ClaudeLogin_OnClick(object sender, RoutedEventArgs e) => ViewModel?.LoginClaude(this);
    private async void ClaudeRefresh_OnClick(object sender, RoutedEventArgs e) => await RunBusyAsync(sender, () => ViewModel!.RefreshClaudeAsync());
    private void ClaudeLogout_OnClick(object sender, RoutedEventArgs e) => ViewModel?.LogoutClaude(this);

    private void ClaudeRemoveAccount_OnClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel is { } vm && sender is FrameworkElement { Tag: string orgId } && !string.IsNullOrWhiteSpace(orgId))
            vm.RemoveClaudeAccount(this, orgId);
    }

    private void DiscordSave_OnClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } vm) return;
        vm.SetDiscordWebhook(DiscordBox.Password);
        if (DiscordNotifier.IsValidWebhookUrl(DiscordBox.Password.Trim()) || string.IsNullOrWhiteSpace(DiscordBox.Password))
            DiscordBox.Clear();
    }

    private async void DiscordTest_OnClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel is { } vm) await vm.TestDiscordAsync();
    }

    private void OpenCodeLogin_OnClick(object sender, RoutedEventArgs e) => ViewModel?.LoginOpenCode(this);
    private async void OpenCodeRefresh_OnClick(object sender, RoutedEventArgs e) => await RunBusyAsync(sender, () => ViewModel!.RefreshOpenCodeAsync());
    private void OpenCodeLogout_OnClick(object sender, RoutedEventArgs e) => ViewModel?.LogoutOpenCode(this);

    private void CursorLogin_OnClick(object sender, RoutedEventArgs e) => ViewModel?.LoginCursor(this);
    private async void CursorRefresh_OnClick(object sender, RoutedEventArgs e) => await RunBusyAsync(sender, () => ViewModel!.RefreshCursorAsync());
    private void CursorLogout_OnClick(object sender, RoutedEventArgs e) => ViewModel?.LogoutCursor(this);

    private async void CheckUpdate_OnClick(object sender, RoutedEventArgs e) => await RunBusyAsync(sender, () => ViewModel!.CheckUpdateManualAsync());

    private async Task RunBusyAsync(object sender, Func<Task> action)
    {
        if (ViewModel is null || sender is not Button button) return;
        button.IsEnabled = false;
        try { await action(); }
        finally { button.IsEnabled = true; }
    }
}
