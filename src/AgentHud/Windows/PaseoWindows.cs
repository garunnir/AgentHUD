using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace AgentHud.Windows;

// Paseo(Electron) 최상위 창 찾기·앞으로 가져오기·최소화 감시. Paseo.exe는 여러 프로세스(렌더러·데몬 등)로 뜨고 창은 그중 일부만 가진다
internal static class PaseoWindows
{
    public static int[] ProcessIds()
    {
        var list = Process.GetProcessesByName("Paseo");
        try { return list.Select(x => x.Id).ToArray(); }
        finally { foreach (var p in list) p.Dispose(); }
    }

    public static string? ExecutablePath()
    {
        foreach (var p in Process.GetProcessesByName("Paseo"))
            using (p)
                try { if (p.MainModule?.FileName is { } path) return path; }
                catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { }
        return null;
    }

    // 사용자가 보는 앱 창(보이거나 최소화된, 제목 있는, 소유자 없는, 도구 창이 아닌 창)
    public static List<nint> Find(int[] pids)
    {
        var result = new List<nint>();
        if (pids.Length == 0) return result;
        EnumWindows((hwnd, _) =>
        {
            GetWindowThreadProcessId(hwnd, out var pid);
            if (Array.IndexOf(pids, (int)pid) < 0) return true;
            if (!IsWindowVisible(hwnd) || GetWindow(hwnd, GW_OWNER) != 0 || GetWindowTextLength(hwnd) == 0) return true;
            if ((GetWindowLongPtr(hwnd, GWL_EXSTYLE) & WS_EX_TOOLWINDOW) != 0) return true;
            result.Add(hwnd);
            return true;
        }, 0);
        return result;
    }

    // null: Paseo가 실행 중이 아님. true: 창이 모두 최소화됐거나 트레이로 숨김(보이는 창 없음). false: 하나라도 열려 있음
    public static bool? AllMinimized()
    {
        var pids = ProcessIds();
        if (pids.Length == 0) return null;
        return Find(pids).All(IsIconic);
    }

    public static bool Focus()
    {
        var window = Find(ProcessIds()).FirstOrDefault();
        if (window == 0) return false;
        if (IsIconic(window)) ShowWindow(window, SW_RESTORE);
        return SetForegroundWindow(window);
    }

    // 더블클릭 직후 우리 프로세스가 가진 포그라운드 권한을 Paseo가 창을 띄울 때 쓰도록 넘김
    public static void AllowForeground() => AllowSetForegroundWindow(ASFW_ANY);

    private const int GW_OWNER = 4, GWL_EXSTYLE = -20, SW_RESTORE = 9, ASFW_ANY = -1;
    private const long WS_EX_TOOLWINDOW = 0x80;
    private delegate bool EnumWindowsProc(nint hwnd, nint lParam);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, nint lParam);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint hwnd, int cmd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextLength(nint hwnd);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern long GetWindowLongPtr(nint hwnd, int index);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint hwnd, int cmd);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(int pid);
}

// 최소화·복원·포그라운드 변경은 WinEvent로 바로, 트레이로 숨김·창 닫힘은 5초 주기로 확인. UI 스레드에서 만들고 해제할 것
internal sealed class PaseoWindowWatcher : IDisposable
{
    private const uint EVENT_SYSTEM_FOREGROUND = 0x0003, EVENT_SYSTEM_MINIMIZESTART = 0x0016, EVENT_SYSTEM_MINIMIZEEND = 0x0017, WINEVENT_OUTOFCONTEXT = 0;
    private readonly WinEventProc _callback;
    private readonly nint _minimizeHook, _foregroundHook;
    private readonly DispatcherTimer _timer;
    public event Action? Changed;

    public PaseoWindowWatcher()
    {
        _callback = (_, _, _, _, _, _, _) => Changed?.Invoke();
        // 두 이벤트 모두 드물게 발생(시스템 전역이어도 부하 작음)
        _minimizeHook = SetWinEventHook(EVENT_SYSTEM_MINIMIZESTART, EVENT_SYSTEM_MINIMIZEEND, 0, _callback, 0, 0, WINEVENT_OUTOFCONTEXT);
        _foregroundHook = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, 0, _callback, 0, 0, WINEVENT_OUTOFCONTEXT);
        _timer = new DispatcherTimer(TimeSpan.FromSeconds(5), DispatcherPriority.Background, (_, _) => Changed?.Invoke(), Dispatcher.CurrentDispatcher);
    }

    public void Dispose()
    {
        _timer.Stop();
        if (_minimizeHook != 0) UnhookWinEvent(_minimizeHook);
        if (_foregroundHook != 0) UnhookWinEvent(_foregroundHook);
    }

    private delegate void WinEventProc(nint hook, uint eventType, nint hwnd, int idObject, int idChild, uint thread, uint time);
    [DllImport("user32.dll")] private static extern nint SetWinEventHook(uint min, uint max, nint module, WinEventProc callback, uint pid, uint thread, uint flags);
    [DllImport("user32.dll")] private static extern bool UnhookWinEvent(nint hook);
}
