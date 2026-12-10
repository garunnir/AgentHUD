using System.Net.Sockets;
using AgentHud.Models;

namespace AgentHud.Services;

// WoL 매직패킷 수신 → 최근 Claude 세션 Remote Control 자동 실행 관리
public sealed class RemoteControlService : IDisposable
{
    private readonly RemoteControlLauncher _launcher;
    private MagicPacketListener? _listener;
    private int _port = 9;
    private string _password = "";
    private string _status = "";

    public RemoteControlService(string homeDirectory, string dataDirectory)
    {
        _launcher = new RemoteControlLauncher(homeDirectory, dataDirectory);
        _launcher.Exited += () => Exited?.Invoke();
    }

    public event Action? MagicPacketReceived;
    public event Action? Exited;
    public event Action? StatusChanged;

    public bool IsRunning => _launcher.IsRunning;
    public string Status => _status;

    public bool Enabled
    {
        get => _launcher.Enabled;
        set
        {
            if (_launcher.Enabled == value) return;
            _launcher.Enabled = value;
            RestartListener();
        }
    }

    public int Port
    {
        get => _port;
        set
        {
            value = Math.Clamp(value, 1, 65535);
            if (_port == value) return;
            _port = value;
            RestartListener();
        }
    }

    public string Password
    {
        get => _password;
        set
        {
            value ??= "";
            if (_password == value) return;
            _password = value;
            RestartListener();
        }
    }

    public void Configure(bool enabled, int port, string password)
    {
        _launcher.Enabled = enabled;
        _port = Math.Clamp(port, 1, 65535);
        _password = password ?? "";
        RestartListener();
    }

    public async Task<RemoteControlResult?> TryLaunchAsync(IReadOnlyList<AgentSession> allSessions, string reason)
    {
        if (!_launcher.TryBegin()) return null;
        // Paseo 세션 ID는 Claude 대화 ID가 아니므로 Remote Control(--resume) 대상에서 제외
        var candidates = allSessions.Where(x => x.PaseoAgentId is null).ToArray();
        return await _launcher.LaunchAsync(candidates, reason);
    }

    private void RestartListener()
    {
        _listener?.Dispose();
        _listener = null;
        if (!_launcher.Enabled) { SetStatus(""); return; }
        if (!MagicPacketListener.TryParsePassword(_password, out var parsedPassword))
        {
            SetStatus(Loc.T("Settings.RemoteControlBadPassword"));
            return;
        }
        try
        {
            var macs = RemoteControlLauncher.PhysicalAdapters()
                .Select(n => n.GetPhysicalAddress().GetAddressBytes())
                .ToList();
            _listener = new MagicPacketListener(_port, macs, parsedPassword);
            _listener.Received += () => MagicPacketReceived?.Invoke();
            SetStatus(Loc.F("Settings.RemoteControlListening", _port));
        }
        catch (SocketException e)
        {
            SetStatus(Loc.F("Settings.RemoteControlBindFailed", _port, e.Message));
        }
    }

    private void SetStatus(string value)
    {
        _status = value;
        StatusChanged?.Invoke();
    }

    public void Dispose() => _listener?.Dispose();
}
