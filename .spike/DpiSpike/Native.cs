using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace DpiSpike;

/// <summary>
/// Win32 互操作与度量采集：用于对照 GetSystemMetrics（DPI-unaware 下返回逻辑像素）与
/// GetSystemMetricsForDpi / GetDpiForMonitor（物理像素）两套度量，并驱动真实指针与鼠标事件。
/// </summary>
internal static class Native
{
    // DPI 感知上下文常量（负数句柄）
    public const int ContextUnaware = -1;
    public const int ContextPerMonitorV2 = -4;

    public const int MouseMove = 0x0001;
    public const int LeftDown = 0x0002;
    public const int LeftUp = 0x0004;

    public const int SmCxScreen = 0;
    public const int SmCyScreen = 1;
    public const int SmXVirtualScreen = 76;
    public const int SmYVirtualScreen = 77;
    public const int SmCxVirtualScreen = 78;
    public const int SmCyVirtualScreen = 79;

    public const int HorzRes = 8;
    public const int VertRes = 10;
    public const int DesktopHorzRes = 118;
    public const int DesktopVertRes = 117;

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool SetProcessDpiAwarenessContext(int value);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool SetThreadDpiAwarenessContext(int value);

    [DllImport("user32.dll")]
    public static extern int GetThreadDpiAwarenessContext();

    [DllImport("user32.dll")]
    public static extern int GetAwarenessFromDpiAwarenessContext(int value);

    [DllImport("user32.dll")]
    public static extern bool AreDpiAwarenessContextsEqual(int a, int b);

    [DllImport("user32.dll")]
    public static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll")]
    public static extern int GetSystemMetricsForDpi(int index, uint dpi);

    [DllImport("user32.dll")]
    public static extern uint GetDpiForSystem();

    [DllImport("user32.dll")]
    public static extern uint GetDpiForWindow(nint hwnd);

    [DllImport("user32.dll")]
    public static extern nint MonitorFromPoint(Point pt, uint flags);

    [DllImport("user32.dll")]
    public static extern nint MonitorFromWindow(nint hwnd, uint flags);

    [DllImport("shcore.dll")]
    public static extern int GetDpiForMonitor(nint hmonitor, int type, out uint dpiX, out uint dpiY);

    [DllImport("user32.dll")]
    public static extern bool GetCursorPos(out Point pt);

    [DllImport("user32.dll")]
    public static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll")]
    public static extern void mouse_event(uint flags, int dx, int dy, uint data, nuint extra);

    [DllImport("user32.dll")]
    public static extern bool GetWindowRect(nint hwnd, out Rect rect);

    [DllImport("user32.dll")]
    public static extern bool GetClientRect(nint hwnd, out Rect rect);

    [DllImport("user32.dll")]
    public static extern bool ClientToScreen(nint hwnd, ref Point pt);

    [DllImport("user32.dll")]
    public static extern bool ScreenToClient(nint hwnd, ref Point pt);

    [DllImport("user32.dll")]
    public static extern nint GetForegroundWindow();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetWindowText(nint hwnd, StringBuilder text, int maxCount);

    [DllImport("user32.dll")]
    public static extern nint GetDC(nint hwnd);

    [DllImport("user32.dll")]
    public static extern int ReleaseDC(nint hwnd, nint dc);

    [DllImport("gdi32.dll")]
    public static extern int GetDeviceCaps(nint dc, int index);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern nint OpenInputDesktop(uint flags, bool inherit, uint access);

    [DllImport("user32.dll")]
    public static extern bool CloseDesktop(nint desktop);

    [StructLayout(LayoutKind.Sequential)]
    public struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    // 输入桌面是否可访问：若返回 0，说明当前进程所在桌面不是活动输入桌面（如锁屏、会话切换），
    // 自动化注入鼠标/键盘将不可靠。这里只做只读探测。
    public static bool HasInputDesktop()
    {
        nint h = OpenInputDesktop(0, false, 0x0001);
        if (h == 0) return false;
        CloseDesktop(h);
        return true;
    }

    public static string CursorText()
    {
        return GetCursorPos(out Point p) ? p.X + "," + p.Y : "(读取失败)";
    }

    public static string ForegroundText()
    {
        nint h = GetForegroundWindow();
        var sb = new StringBuilder(256);
        GetWindowText(h, sb, sb.Capacity);
        return "hwnd=" + h + " title=" + (sb.Length > 0 ? sb.ToString() : "(空)");
    }

    public static string ThreadContextText()
    {
        int ctx = GetThreadDpiAwarenessContext();
        return "awareness=" + GetAwarenessFromDpiAwarenessContext(ctx)
            + " (0=Unaware,1=System,2=PerMonitor,3=PerMonitorV2"
            + ") ctxEqualUnaware=" + AreDpiAwarenessContextsEqual(ctx, ContextUnaware)
            + " ctxEqualPMv2=" + AreDpiAwarenessContextsEqual(ctx, ContextPerMonitorV2);
    }

    /// <summary>
    /// 采集当前线程/进程的 DPI 度量。调用方须自行保证线程感知上下文符合期望（由 Program 的
    /// 辅助线程 ExecAware 或主线程 Unaware 调用）。
    /// </summary>
    public static Dictionary<string, object?> Collect(string label)
    {
        var d = new Dictionary<string, object?>();
        d["label"] = label;
        d["threadContext"] = ThreadContextText();

        int dpiForSystem = (int)GetDpiForSystem();
        nint monitor = MonitorFromPoint(new Point(0, 0), 2 /* MONITOR_DEFAULTTONEAREST */);
        int monDpiX = 0, monDpiY = 0;
        try
        {
            GetDpiForMonitor(monitor, 0 /* MDT_EFFECTIVE_DPI */, out uint dx, out uint dy);
            monDpiX = (int)dx; monDpiY = (int)dy;
        }
        catch (Exception ex) { d["getDpiForMonitorError"] = ex.Message; }
        int monitorDpi = monDpiX > 0 ? monDpiX : (dpiForSystem > 0 ? dpiForSystem : 96);

        d["getSystemMetrics"] = GetSystemMetrics(SmCxScreen) + "x" + GetSystemMetrics(SmCyScreen);
        d["virtualScreen"] = GetSystemMetrics(SmXVirtualScreen) + "," + GetSystemMetrics(SmYVirtualScreen) + "," + GetSystemMetrics(SmCxVirtualScreen) + "x" + GetSystemMetrics(SmCyVirtualScreen);
        d["getSystemMetricsForDpi@96"] = GetSystemMetricsForDpi(SmCxScreen, 96) + "x" + GetSystemMetricsForDpi(SmCyScreen, 96);
        d["getSystemMetricsForDpi@monitor"] = GetSystemMetricsForDpi(SmCxScreen, (uint)monitorDpi) + "x" + GetSystemMetricsForDpi(SmCyScreen, (uint)monitorDpi);
        d["getDpiForSystem"] = dpiForSystem;
        d["getDpiForMonitor"] = monDpiX + "x" + monDpiY;
        d["monitorSizeFromMetricsForDpi"] = "n/a";

        // 用 monitor 尺寸反算物理像素（GetSystemMetricsForDpi 在 unaware 线程下同样能给出物理值）
        int physW = GetSystemMetricsForDpi(SmCxScreen, (uint)monitorDpi);
        int physH = GetSystemMetricsForDpi(SmCyScreen, (uint)monitorDpi);
        d["physicalFromMonitorDpi"] = physW + "x" + physH;

        // 桌面 DC 能力：HORZRES(8) 在 aware 线程为物理像素；DESKTOPHORZRES(118) 在 DPI 虚拟化下也可能是物理像素
        nint hdc = GetDC(0);
        if (hdc != 0)
        {
            d["desktopDc.iHorzRes"] = GetDeviceCaps(hdc, HorzRes);
            d["desktopDc.iVertRes"] = GetDeviceCaps(hdc, VertRes);
            d["desktopDc.desktopHorzRes"] = GetDeviceCaps(hdc, DesktopHorzRes);
            d["desktopDc.desktopVertRes"] = GetDeviceCaps(hdc, DesktopVertRes);
            ReleaseDC(0, hdc);
        }

        try
        {
            Screen? s = Screen.PrimaryScreen;
            if (s != null)
            {
                d["winFormsPrimaryBounds"] = s.Bounds.X + "," + s.Bounds.Y + "," + s.Bounds.Width + "x" + s.Bounds.Height;
                d["winFormsWorkingArea"] = s.WorkingArea.X + "," + s.WorkingArea.Y + "," + s.WorkingArea.Width + "x" + s.WorkingArea.Height;
            }
            d["winFormsScreenCount"] = Screen.AllScreens.Length;
        }
        catch (Exception ex) { d["winFormsError"] = ex.Message; }

        return d;
    }
}
