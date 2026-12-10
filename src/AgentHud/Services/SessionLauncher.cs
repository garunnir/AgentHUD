using System.Diagnostics;
using AgentHud.Discovery;
using AgentHud.Models;
using AgentHud.Windows;

namespace AgentHud.Services;

// OpenTarget(Paseo / Cursor / VS Code 대화·폴더) 실행 전담
public static class SessionLauncher
{
    public static async Task OpenAsync(AgentSession session)
    {
        if (session.ResolveOpenTarget() is not { } target) return;
        await OpenTargetAsync(target);
    }

    public static async Task OpenTargetAsync(OpenTarget target)
    {
        switch (target)
        {
            case OpenTarget.PaseoAgent paseo:
                OpenInPaseo(paseo.AgentId);
                return;
            case OpenTarget.CursorProject cursor:
                if (!Directory.Exists(cursor.FolderPath)) return;
                try
                {
                    using var p = Process.Start(new ProcessStartInfo("cmd.exe")
                    {
                        ArgumentList = { "/c", "cursor", cursor.FolderPath },
                        CreateNoWindow = true,
                        UseShellExecute = false
                    });
                    if (p is not null) await p.WaitForExitAsync();
                }
                catch { ShellOpen("cursor://file/" + cursor.FolderPath.Replace('\\', '/')); }
                return;
            case OpenTarget.VsCodeConversation conv:
                if (!Directory.Exists(conv.FolderPath)) return;
                await OpenVsCodeFolderAsync(conv.FolderPath);
                await Task.Delay(700);
                ShellOpen(conv.ConversationUri);
                return;
            case OpenTarget.VsCodeProject project:
                if (!Directory.Exists(project.FolderPath)) return;
                await OpenVsCodeFolderAsync(project.FolderPath);
                return;
        }
    }

    private static async Task OpenVsCodeFolderAsync(string path)
    {
        try
        {
            using var code = Process.Start(new ProcessStartInfo("cmd.exe")
            {
                ArgumentList = { "/c", "code", path },
                CreateNoWindow = true,
                UseShellExecute = false
            });
            if (code is not null) await code.WaitForExitAsync();
        }
        catch { ShellOpen("vscode://file/" + path.Replace('\\', '/')); }
    }

    // Paseo.exe에 딥링크를 인자로 넘기면 실행 중인 인스턴스가 해당 에이전트를 연다(프로토콜은 레지스트리 미등록)
    private static void OpenInPaseo(string agentId)
    {
        PaseoWindows.AllowForeground();
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (PaseoWindows.ExecutablePath() is { } exe
            && PaseoHome.Discover(home, Environment.GetEnvironmentVariable("PASEO_HOME"))?.ServerId is { } serverId)
        {
            try
            {
                using var p = Process.Start(new ProcessStartInfo(exe)
                {
                    ArgumentList = { PaseoHome.AgentDeepLink(serverId, agentId) },
                    UseShellExecute = false
                });
                return;
            }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { }
        }
        PaseoWindows.Focus();
    }

    public static void ShellOpen(string target)
    {
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); }
        catch { }
    }
}
