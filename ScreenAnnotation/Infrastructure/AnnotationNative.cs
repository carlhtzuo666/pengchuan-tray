using System.Drawing;
using System.Runtime.InteropServices;

namespace PengchuanTray.ScreenAnnotation.Infrastructure;

/// <summary>
/// 屏幕批注用到的 Win32 入口与显示度量。
/// 物理像素唯一真源 = GetDeviceCaps(GetDC(0), DESKTOPHORZRES/VERTRES)（DPI Spike 实测：
/// 在 DPI-Unaware 进程里 GetSystemMetricsForDpi / GetDpiForMonitor 会被虚拟化成假值）。
/// </summary>
internal static class AnnotationNative
{
    public const int DpiAwarenessContextPerMonitorAwareV2 = -4;

    public const int SmXVirtualScreen = 76;
    public const int SmYVirtualScreen = 77;
    public const int SmCxVirtualScreen = 78;
    public const int SmCyVirtualScreen = 79;

    private const int DesktopHorzRes = 118;
    private const int DesktopVertRes = 117;

    public const uint ModAlt = 0x0001;
    public const uint ModControl = 0x0002;
    public const uint ModShift = 0x0004;
    public const uint ModWin = 0x0008;
    public const uint ModNoRepeat = 0x4000;

    public const int WmHotkey = 0x0312;

    [DllImport("user32.dll")]
    public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);

    [DllImport("user32.dll")]
    public static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern int GetDeviceCaps(IntPtr hdc, int index);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll")]
    public static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    /// <summary>
    /// 当前线程视角下的整个虚拟屏（物理像素）。必须在已切到 PMv2 的批注线程上调用；
    /// 在 DPI-Unaware 的托盘主线程上调用会得到逻辑坐标（缩小后的值）。
    /// </summary>
    public static Rectangle VirtualScreenBounds()
    {
        var x = GetSystemMetrics(SmXVirtualScreen);
        var y = GetSystemMetrics(SmYVirtualScreen);
        var w = GetSystemMetrics(SmCxVirtualScreen);
        var h = GetSystemMetrics(SmCyVirtualScreen);
        if (w <= 0 || h <= 0)
        {
            return Rectangle.Empty;
        }
        return new Rectangle(x, y, w, h);
    }

    /// <summary>主屏物理分辨率（DESKTOPHORZRES / DESKTOPVERTRES），用于 DPI/缩放对拍。</summary>
    public static Size PrimaryPhysicalSize()
    {
        var hdc = GetDC(IntPtr.Zero);
        try
        {
            return new Size(GetDeviceCaps(hdc, DesktopHorzRes), GetDeviceCaps(hdc, DesktopVertRes));
        }
        finally
        {
            ReleaseDC(IntPtr.Zero, hdc);
        }
    }
}

/// <summary>屏幕复制工具：按物理像素矩形做一次冻结截图。</summary>
internal static class Win32ScreenCapture
{
    /// <summary>截取指定物理像素区域；失败抛出原生异常，由调用方转成用户可读文案。</summary>
    public static Bitmap Capture(Rectangle physicalRect)
    {
        if (physicalRect.Width <= 0 || physicalRect.Height <= 0)
        {
            throw new ArgumentException("截图区域为空");
        }
        var bmp = new Bitmap(physicalRect.Width, physicalRect.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        try
        {
            using var g = Graphics.FromImage(bmp);
            g.CopyFromScreen(physicalRect.Left, physicalRect.Top, 0, 0, new Size(physicalRect.Width, physicalRect.Height), CopyPixelOperation.SourceCopy);
        }
        catch
        {
            bmp.Dispose();
            throw;
        }
        return bmp;
    }

    /// <summary>整张图采样后几乎全黑：多见于独占全屏 / DRM 受保护画面，截不到内容。</summary>
    public static bool LooksBlack(Bitmap bmp)
    {
        const int grid = 16;
        var light = 0;
        var total = 0;
        var stepX = Math.Max(1, bmp.Width / grid);
        var stepY = Math.Max(1, bmp.Height / grid);
        for (var y = 0; y < bmp.Height; y += stepY)
        {
            for (var x = 0; x < bmp.Width; x += stepX)
            {
                var c = bmp.GetPixel(x, y);
                if (c.R + c.G + c.B > 24)
                {
                    light++;
                }
                total++;
            }
        }
        return total > 0 && light == 0;
    }
}
