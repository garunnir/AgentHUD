using System.Net.Http;
using System.Text.Json;
using System.Windows;

namespace AgentHud.Services;

// GitHub 최신 릴리스 주기 확인(6시간) 및 사용자 동의 후 설치 흐름 관리
public sealed class UpdateService : IDisposable
{
    private readonly AppUpdater _updater;
    private readonly CancellationTokenSource _stop = new();
    private bool _autoCheck = true;
    private bool _busy;
    private string? _statusOverride;
    private UpdateRelease? _pending;

    public UpdateService(string dataDirectory) => _updater = new AppUpdater(dataDirectory);

    public event Action? StateChanged;

    public bool Supported => _updater.Supported;
    public UpdateRelease? Pending => _pending;
    public string Status => _statusOverride ?? (_updater.Supported ? Loc.F("Update.Current", _updater.CurrentText) : Loc.T("Update.DevBuild"));
    public string MenuText => !_updater.Supported
        ? Loc.T("Main.CheckUpdateDev")
        : _pending is { } r ? Loc.F("Main.InstallUpdate", r.Tag) : Loc.T("Main.CheckUpdate");
    public Visibility DotVisibility => _pending is null ? Visibility.Collapsed : Visibility.Visible;
    public string? DotToolTip => _pending is { } r ? Loc.F("Main.UpdateDotTip", r.Tag) : null;

    public bool AutoCheck
    {
        get => _autoCheck;
        set
        {
            if (_autoCheck == value) return;
            _autoCheck = value;
            StateChanged?.Invoke();
        }
    }

    public void StartBackgroundChecks(Func<Func<Task>, Task> runOnUi)
    {
        if (!_updater.Supported) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(15), _stop.Token);
                using var timer = new PeriodicTimer(TimeSpan.FromHours(6));
                do
                {
                    if (_autoCheck) await runOnUi(() => CheckAsync(manual: false, closeApp: () => { }));
                } while (await timer.WaitForNextTickAsync(_stop.Token));
            }
            catch (OperationCanceledException) { }
        });
    }

    public async Task CheckAsync(bool manual, Action closeApp)
    {
        if (!_updater.Supported || _busy) return;
        _busy = true;
        if (manual) SetStatus(Loc.T("Update.Checking"));
        try
        {
            _pending = await _updater.CheckAsync();
            SetStatus(_pending is { } r ? Loc.F("Update.Available", r.Tag) : Loc.F("Update.UpToDate", _updater.CurrentText));
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException)
        {
            if (manual)
            {
                SetStatus(Loc.F("Update.Failed", e.Message));
                MessageBox.Show(Status, "Agent HUD");
            }
            return;
        }
        finally { _busy = false; }

        if (!manual) return;
        if (_pending is null) MessageBox.Show(Status, "Agent HUD");
        else await InstallAsync(closeApp);
    }

    public async Task InstallAsync(Action closeApp)
    {
        if (_pending is not { } release || _busy) return;
        if (MessageBox.Show(Loc.F("Update.Confirm", release.Tag, _updater.CurrentText), "Agent HUD",
            MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;

        if (!AppUpdater.CanWriteInstallDir())
        {
            SessionLauncher.ShellOpen(release.PageUrl);
            SetStatus(Loc.T("Update.NotWritable"));
            return;
        }
        _busy = true;
        SetStatus(Loc.F("Update.Downloading", release.Tag));
        try { await _updater.PrepareAsync(release); }
        catch (Exception e)
        {
            SetStatus(Loc.F("Update.Failed", e.Message));
            _busy = false;
            MessageBox.Show(Status, "Agent HUD");
            return;
        }
        closeApp();
    }

    private void SetStatus(string status)
    {
        _statusOverride = status;
        StateChanged?.Invoke();
    }

    public void Dispose()
    {
        _stop.Cancel();
        _updater.Dispose();
        _stop.Dispose();
    }
}
