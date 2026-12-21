using System.Runtime.InteropServices;
using System.Threading;

namespace PengchuanTray;

/// <summary>
/// 一键回输入框的电脑侧记忆与回焦（方案 B，2026-12-21 L 级）。
///
/// 记忆时机：仅「文字以键入方式成功注入进目标输入框」后，记录此时的前台顶层窗口与插入符位置
/// （换算成顶层窗口客户区坐标：先撤掉边框/标题栏偏移，窗口被挪动后仍能点对位置）。
/// 剪贴板模式、实时差分跳过、注入失败都不记忆。
/// 持久化决定：只存内存，托盘重启即清空 —— 窗口句柄跨进程重启可能被复用，持久化会点到别的窗口；
/// 重启后点击返回「无记录（no_record）」，提示用户重新发送一次文字即可。
///
/// 回焦步骤：复用 FR-57 的 RemoteApps.FocusWindow（含最小化还原与 UIPI 判定）
/// → 把鼠标移到记忆点并单击一次（点击即让输入框重新获得键盘焦点，并把光标落在记忆位置）。
/// </summary>
internal static class InputReturnTarget
{
    private const int CursorSettleMs = 30;
    private const int ClickSettleMs = 60;

    /// <summary>一次记忆：顶层窗口句柄、所属进程（防句柄复用）与客户区坐标点（物理像素）。</summary>
    private sealed class Snapshot
    {
        public IntPtr Hwnd;
        public uint Pid;
        public int ClientX;
        public int ClientY;
    }

    private static Snapshot? _last;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GUITHREADINFO
    {
        public int cbSize;
        public uint flags;
        public IntPtr hwndActive;
        public IntPtr hwndFocus;
        public IntPtr hwndCapture;
        public IntPtr hwndMenuOwner;
        public IntPtr hwndMoveSize;
        public IntPtr hwndCaret;
        public RECT rcCaret;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);
    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll")]
    private static extern bool GetGUIThreadInfo(uint idThread, ref GUITHREADINFO pgui);
    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);
    [DllImport("user32.dll")]
    private static extern bool ScreenToClient(IntPtr hWnd, ref POINT lpPoint);
    [DllImport("user32.dll")]
    private static extern bool ClientToScreen(IntPtr hWnd, ref POINT lpPoint);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetCursorPos(out POINT lpPoint);

    /// <summary>
    /// 记忆当前前台窗口与输入光标位置（在文字成功注入后调用；本机不支持时静默跳过）。
    /// 取不到可点击的坐标就不记忆，避免下次点到窗口里的按钮。
    /// </summary>
    internal static void Record()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        try
        {
            var hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero || !IsWindow(hwnd) || !IsWindowVisible(hwnd))
            {
                return;
            }
            if (!TryGetClientPoint(hwnd, out var cx, out var cy))
            {
                return;
            }
            GetWindowThreadProcessId(hwnd, out var pid);
            _last = new Snapshot { Hwnd = hwnd, Pid = pid, ClientX = cx, ClientY = cy };
        }
        catch
        {
            // 记忆失败不影响文字注入本身
        }
    }

    /// <summary>
    /// 按上次记忆回焦并单击一次。返回状态：ok / no_record / uipi / fail，Message 仅用于电脑日志。
    /// </summary>
    internal static (string Status, string Message) ReturnToLast()
    {
        var target = _last;
        if (target is null)
        {
            return ("no_record", "尚未收到过键入方式的文字");
        }
        var hwnd = target.Hwnd;
        // 窗口已关闭/隐藏或句柄已被别的进程复用：视为记录失效（清空），让用户重新发一次文字
        if (!IsWindow(hwnd) || !IsWindowVisible(hwnd))
        {
            if (ReferenceEquals(_last, target))
            {
                _last = null;
            }
            return ("no_record", "记忆窗口已关闭");
        }
        GetWindowThreadProcessId(hwnd, out var pid);
        if (pid != target.Pid)
        {
            if (ReferenceEquals(_last, target))
            {
                _last = null;
            }
            return ("no_record", "记忆窗口已失效");
        }
        // 切前台：含最小化还原；目标进程已提权而托盘未提权时返回 uipi
        var focus = RemoteApps.FocusWindow(hwnd.ToInt64().ToString("x"));
        if (focus.Status != "ok")
        {
            return focus;
        }
        if (!IsInClient(hwnd, target.ClientX, target.ClientY))
        {
            return ("fail", "记忆位置已超出窗口客户区");
        }
        var p = new POINT { X = target.ClientX, Y = target.ClientY };
        if (!ClientToScreen(hwnd, ref p))
        {
            return ("fail", "坐标换算失败");
        }
        if (!SetCursorPos(p.X, p.Y))
        {
            // 诊断：记录换算后的屏幕坐标与系统错误码，便于定位回焦失败原因（2026-12-21）
            return ("fail", $"移动鼠标失败 hwnd={hwnd} screen=({p.X},{p.Y}) client=({target.ClientX},{target.ClientY}) err={Marshal.GetLastWin32Error()}");
        }
        Thread.Sleep(CursorSettleMs);
        if (!TextInjector.LeftClick())
        {
            return ("fail", "点击失败");
        }
        Thread.Sleep(ClickSettleMs);
        return GetForegroundWindow() == hwnd ? ("ok", string.Empty) : ("fail", "点击后目标窗口未保持前台");
    }

    /// <summary>
    /// 取一个位于目标窗口客户区内的记忆点（客户区坐标）：
    /// ① 插入符矩形中心（记事本等标准控件可用，最贴近用户想回到的光标位置）；
    /// ② 浏览器/Electron 等不暴露插入符时，若鼠标当前就在该窗口客户区内，用鼠标位置
    ///    （用户通常先在电脑点过输入框再拿手机续写，鼠标大概率还停在输入框上）。
    /// 都取不到返回 false。
    /// </summary>
    private static bool TryGetClientPoint(IntPtr hwnd, out int clientX, out int clientY)
    {
        clientX = 0;
        clientY = 0;
        try
        {
            var tid = GetWindowThreadProcessId(hwnd, out _);
            if (tid != 0)
            {
                var info = new GUITHREADINFO { cbSize = Marshal.SizeOf<GUITHREADINFO>() };
                if (GetGUIThreadInfo(tid, ref info) && info.hwndCaret != IntPtr.Zero)
                {
                    var rect = info.rcCaret;
                    if (rect.Right > rect.Left || rect.Bottom > rect.Top)
                    {
                        var sx = (rect.Left + rect.Right) / 2;
                        // 零高插入符取上沿下 2px，仍落在这一行文字里
                        var sy = rect.Bottom > rect.Top ? (rect.Top + rect.Bottom) / 2 : rect.Top + 2;
                        var p = new POINT { X = sx, Y = sy };
                        if (ScreenToClient(hwnd, ref p) && IsInClient(hwnd, p.X, p.Y))
                        {
                            clientX = p.X;
                            clientY = p.Y;
                            return true;
                        }
                    }
                }
            }
            if (GetCursorPos(out var cur))
            {
                var p = cur;
                if (ScreenToClient(hwnd, ref p) && IsInClient(hwnd, p.X, p.Y))
                {
                    clientX = p.X;
                    clientY = p.Y;
                    return true;
                }
            }
        }
        catch
        {
            // 取点失败按「无坐标」处理
        }
        return false;
    }

    /// <summary>判断客户区坐标点是否落在窗口客户区内（排除边框与滚动出界的位置）</summary>
    private static bool IsInClient(IntPtr hwnd, int x, int y)
    {
        if (!GetClientRect(hwnd, out var rect))
        {
            return false;
        }
        return x >= 0 && y >= 0 && x < rect.Right && y < rect.Bottom;
    }
}
