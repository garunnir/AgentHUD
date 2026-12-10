using System.Windows;
using AgentHud.Models;
using AgentHud.Sessions;
using AgentHud.Settings;

namespace AgentHud.Services;

// 사운드 · Discord 웹훅 · 우측 하단 알림 팝업 스택 관리 전담
public sealed class NotificationManager
{
    private readonly DiscordNotifier _discord = new();
    private readonly List<NotificationWindow> _popups = [];
    private string _discordStatus = "";

    public NotificationManager(string dataDirectory)
    {
        _discord.WebhookUrl = DiscordWebhookStore.Load();
        _discord.LogDirectory = dataDirectory;
    }

    public bool DiscordEnabled { get => _discord.Enabled; set => _discord.Enabled = value; }
    public bool DiscordNotifyAsk { get => _discord.NotifyAsk; set => _discord.NotifyAsk = value; }
    public bool DiscordNotifyComplete { get => _discord.NotifyComplete; set => _discord.NotifyComplete = value; }
    public string DiscordStatus => _discordStatus;
    public event Action? DiscordStatusChanged;

    public void SetDiscordWebhook(string? url)
    {
        url = url?.Trim();
        if (!string.IsNullOrEmpty(url) && !DiscordNotifier.IsValidWebhookUrl(url))
        {
            SetDiscordStatus(Loc.T("Discord.Invalid"));
            return;
        }
        DiscordWebhookStore.Save(url);
        _discord.WebhookUrl = string.IsNullOrEmpty(url) ? null : url;
        SetDiscordStatus(Loc.T(_discord.WebhookUrl is null ? "Discord.NotSet" : "Discord.Saved"));
    }

    public async Task TestDiscordAsync()
    {
        if (_discord.WebhookUrl is null) { SetDiscordStatus(Loc.T("Discord.NotSet")); return; }
        var ok = await _discord.SendAsync(Loc.T("Discord.TestMessage"));
        SetDiscordStatus(Loc.T(ok ? "Discord.TestOk" : "Discord.TestFailed"));
    }

    public void HandleTransitions(SessionSnapshot snapshot, SoundSettings sounds, bool enabled)
    {
        if (_discord.Enabled)
        {
            foreach (var skip in snapshot.SkippedTransitions)
                _discord.Log($"skip {skip.State} {skip.Session.DisplayName} / {skip.Session.ProjectName}: {skip.Reason}");
        }
        if (snapshot.Transitions.Count == 0 || !enabled) return;

        _ = _discord.NotifyAsync(snapshot.Transitions.Select(e => (e.Session, e.State, e.TurnElapsed)));
        var ask = snapshot.Transitions.Any(e => e.State is AgentState.WaitingForInput or AgentState.WaitingForApproval);
        var complete = snapshot.Transitions.Any(e => e.State == AgentState.Completed);
        if (ask && sounds.Ask.Enabled) SoundSetting.Play(sounds.Ask.Key, sounds.Ask.FilePath);
        else if (complete && sounds.Complete.Enabled) SoundSetting.Play(sounds.Complete.Key, sounds.Complete.FilePath);
    }

    public void ShowLimitReset(AgentSession session, bool autoResume, bool enabled, Action<AgentSession> onClick)
    {
        if (!enabled) return;
        _ = _discord.NotifyLimitResetAsync(session);
        var title = string.IsNullOrWhiteSpace(session.SessionTitle) ? Loc.T("Session.Untitled") : session.SessionTitle;
        var body = Loc.F("Notify.LimitResetBody", title, session.RateLimitResetAt!.Value.ToLocalTime())
            + " " + Loc.T(autoResume ? "Notify.AutoResumeSoon" : "Notify.ClickToOpen");
        ShowPopup(Loc.F("Notify.LimitResetTitle", session.DisplayName, session.ProjectName), body, () => onClick(session));
        System.Media.SystemSounds.Asterisk.Play();
    }

    public void ShowRemoteControlOutcome(RemoteControlResult result, bool enabled)
    {
        if (!enabled) return;
        var sessionTitle = result.Session is { } s
            ? (string.IsNullOrWhiteSpace(s.SessionTitle) ? Loc.T("Session.Untitled") : s.SessionTitle)
            : "";
        var body = result.Outcome switch
        {
            RemoteControlOutcome.Continued => Loc.F("Notify.RemoteControlContinued", sessionTitle),
            RemoteControlOutcome.Forked => Loc.F("Notify.RemoteControlForked", sessionTitle),
            RemoteControlOutcome.NoSession => Loc.T("Notify.RemoteControlNoSession"),
            RemoteControlOutcome.NoCli => Loc.T("Notify.RemoteControlNoCli"),
            _ => Loc.T("Notify.RemoteControlFailed")
        };
        var header = Loc.F("Notify.RemoteControlTitle", result.Session?.ProjectName ?? "Claude");
        if (_discord.Enabled) _ = _discord.SendAsync($"{header}: {body}");
        ShowPopup(header, body, null);
    }

    public void ShowPopup(string header, string body, Action? onClick)
    {
        var w = new NotificationWindow(header, body, onClick);
        w.Loaded += (_, _) => LayoutPopups();
        w.Closed += (_, _) => { _popups.Remove(w); LayoutPopups(); };
        _popups.Add(w);
        w.Show();
    }

    public void CloseAll()
    {
        foreach (var w in _popups.ToArray()) w.Close();
    }

    private void LayoutPopups()
    {
        var area = SystemParameters.WorkArea;
        var bottom = area.Bottom - 12;
        foreach (var w in _popups)
        {
            w.Left = area.Right - w.Width - 12;
            bottom -= w.ActualHeight;
            w.Top = bottom;
            bottom -= 8;
        }
    }

    private void SetDiscordStatus(string value)
    {
        _discordStatus = value;
        DiscordStatusChanged?.Invoke();
    }
}
