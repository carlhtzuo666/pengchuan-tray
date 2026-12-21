using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace PengchuanTray;

/// <summary>
/// FR-57（2026-12-19）：电脑可见顶层窗口枚举与一键切焦点。
///
/// 边界：
///  - 只枚举「可见、非最小化、非工具窗、非归属弹窗、非 DWM 隐形」的顶层窗口，按系统 Z 序（前台在前）；
///  - 上限返回 30 个；应用名取进程 ProductName/FileDescription，取不到回退进程名；
///  - 切焦点受 Windows UIPI 限制：目标窗口以管理员权限运行而托盘未提权时直接返回 uipi；
///  - 不启动新应用、不枚举托盘/后台进程。
/// </summary>
internal static class RemoteApps
{
    private const int MaxApps = 30;
    /// <summary>JSON 负载字节上限：给中继 8192 字节上限预留封装与其它字段余量</summary>
    private const int MaxPayloadBytes = 7200;
    private const int GwlExStyle = -20;
    private const long WsExToolWindow = 0x00000080;
    private const uint GwOwner = 4;
    private const int DwmwaCloaked = 14;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint TokenQuery = 0x0008;
    private const int TokenElevation = 20;
    /// <summary>虚拟键：Alt（切前台兜底时短暂按下再松开）</summary>
    private const byte VkMenu = 0x12;
    /// <summary>keybd_event 标志：松开按键</summary>
    private const uint KeyeventfKeyUp = 0x0002;

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc proc, IntPtr lParam);
    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);
    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder sb, int max);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLength(IntPtr hWnd);
    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hWnd, uint cmd);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int index);
    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int cmd);
    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr hWnd);
    [DllImport("user32.dll")]
    private static extern IntPtr SetFocus(IntPtr hWnd);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool attach);
    [DllImport("user32.dll")]
    private static extern void SwitchToThisWindow(IntPtr hWnd, bool altTab);
    [DllImport("user32.dll")]
    private static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr token, int infoClass, out int info, int infoLen, out int retLen);
    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out int value, int size);

    /// <summary>一条可见顶层窗口记录（JSON 字段缩写减小帧体积）</summary>
    private sealed record AppRow(string id, string n, string t);

    /// <summary>
    /// 生成应用列表 JSON（紧凑 UTF-8 文本，中文不转义以省字节）：total 为枚举到的可见窗口总数，
    /// fg 为当前前台窗口句柄十六进制，items 最多 30 条且保证序列化后不超过负载上限。
    /// </summary>
    internal static string BuildAppListJson()
    {
        var fg = GetForegroundWindow();
        var fgHex = fg != IntPtr.Zero ? fg.ToInt64().ToString("x") : string.Empty;
        var rows = new List<AppRow>();
        var names = new Dictionary<uint, string>();
        var total = 0;
        EnumWindows((hwnd, _) =>
        {
            if (!IsVisibleAppWindow(hwnd))
            {
                return true;
            }
            total++;
            if (rows.Count >= MaxApps)
            {
                return true;
            }
            var pid = PidOf(hwnd);
            var title = ReadTitle(hwnd);
            var name = ResolveAppName(pid, names);
            rows.Add(new AppRow(hwnd.ToInt64().ToString("x"), name, title));
            return true;
        }, IntPtr.Zero);
        var options = new JsonSerializerOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };
        // 从全量开始按尾部裁剪：优先保证能装下更多条目，而不是直接截断文本发生半个 JSON
        while (true)
        {
            var payload = JsonSerializer.Serialize(new { total, fg = fgHex, items = rows }, options);
            if (Encoding.UTF8.GetByteCount(payload) <= MaxPayloadBytes || rows.Count <= 1)
            {
                return payload;
            }
            rows.RemoveAt(rows.Count - 1);
        }
    }

    /// <summary>把指定句柄窗口切到前台；返回 (状态 ok/uipi/fail, 说明)。</summary>
    internal static (string Status, string Message) FocusWindow(string hex)
    {
        if (!long.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var raw) || raw == 0)
        {
            return ("fail", "窗口标识非法");
        }
        var hwnd = new IntPtr(raw);
        if (!IsWindow(hwnd) || !IsWindowVisible(hwnd))
        {
            return ("fail", "窗口已关闭或不可见");
        }
        var pid = PidOf(hwnd);
        if (pid != 0 && IsElevatedPid(pid) && !IsElevatedPid((uint)Environment.ProcessId))
        {
            // 目标进程已提权而托盘未提权：UIPI 阻断跨完整性级别注入与前置，直接给明确结果
            return ("uipi", string.Empty);
        }
        try
        {
            if (IsIconic(hwnd))
            {
                ShowWindow(hwnd, 9); // SW_RESTORE
            }
            // 前台线程输入队列挂接是 Win32 官方推荐的跨进程前置做法；结束后必须摘除
            var fg = GetForegroundWindow();
            var fgThread = fg != IntPtr.Zero ? GetWindowThreadProcessId(fg, out _) : 0;
            var targetThread = GetWindowThreadProcessId(hwnd, out _);
            var cur = GetCurrentThreadId();
            var attachedFg = false;
            var attachedTarget = false;
            var errFg = 0;
            var errTarget = 0;
            if (fgThread != 0 && fgThread != cur)
            {
                attachedFg = AttachThreadInput(cur, fgThread, true);
                errFg = Marshal.GetLastWin32Error();
            }
            if (targetThread != 0 && targetThread != cur && targetThread != fgThread)
            {
                attachedTarget = AttachThreadInput(cur, targetThread, true);
                errTarget = Marshal.GetLastWin32Error();
            }
            BringWindowToTop(hwnd);
            var ok = SetForegroundWindow(hwnd);
            SetFocus(hwnd);
            if (attachedTarget)
            {
                AttachThreadInput(cur, targetThread, false);
            }
            if (attachedFg)
            {
                AttachThreadInput(cur, fgThread, false);
            }
            // 系统对前台锁有延迟：最多观察 3 次（约 120ms），避免用户看到「已切换到」但窗口没动
            for (var i = 0; i < 3 && GetForegroundWindow() != hwnd; i++)
            {
                Thread.Sleep(40);
                if (!ok && GetForegroundWindow() != hwnd)
                {
                    SwitchToThisWindow(hwnd, true);
                    ok = true;
                }
            }
            // 前台锁兜底（2026-12-21）：当前台是 Chromium/Electron 系窗口（如 DS Bot）时，
            // 上面的 AttachThreadInput + SetForegroundWindow 会被系统拒绝；短暂按住 Alt 再切即可放行（随即松开）。
            var altOk = false;
            var fgAfterAttach = GetForegroundWindow();
            if (fgAfterAttach != hwnd)
            {
                keybd_event(VkMenu, 0, 0, UIntPtr.Zero);
                try
                {
                    altOk = SetForegroundWindow(hwnd);
                    SwitchToThisWindow(hwnd, true);
                    for (var i = 0; i < 6 && GetForegroundWindow() != hwnd; i++)
                    {
                        Thread.Sleep(30);
                    }
                }
                finally
                {
                    keybd_event(VkMenu, 0, KeyeventfKeyUp, UIntPtr.Zero);
                }
            }
            var fgNow = GetForegroundWindow();
            if (fgNow == hwnd)
            {
                return ("ok", string.Empty);
            }
            // 诊断（2026-12-21）：附带切前台各步结果，定位系统拒绝原因
            return ("fail", $"系统拒绝切换前台窗口 fg={fg.ToInt64():x} ok={ok} attachFg={attachedFg} attachTarget={attachedTarget} fgAfterAttach={fgAfterAttach.ToInt64():x} alt={altOk} fgNow={fgNow.ToInt64():x} cur={cur} fgThread={fgThread} targetThread={targetThread} errFg={errFg} errTarget={errTarget}");
        }
        catch (Exception ex)
        {
            return ("fail", ex.Message);
        }
    }

    private static bool IsVisibleAppWindow(IntPtr hwnd)
    {
        if (!IsWindowVisible(hwnd) || IsIconic(hwnd))
        {
            return false;
        }
        // 工具窗/归属弹窗/隐形 UWP 窗口都会污染列表
        var exStyle = GetWindowLongPtr(hwnd, GwlExStyle).ToInt64();
        if ((exStyle & WsExToolWindow) != 0)
        {
            return false;
        }
        if (GetWindow(hwnd, GwOwner) != IntPtr.Zero)
        {
            return false;
        }
        if (DwmGetWindowAttribute(hwnd, DwmwaCloaked, out var cloaked, sizeof(int)) == 0 && cloaked != 0)
        {
            return false;
        }
        return GetWindowTextLength(hwnd) > 0;
    }

    private static uint PidOf(IntPtr hwnd)
    {
        GetWindowThreadProcessId(hwnd, out var pid);
        return pid;
    }

    private static string ReadTitle(IntPtr hwnd)
    {
        var len = GetWindowTextLength(hwnd);
        if (len <= 0)
        {
            return string.Empty;
        }
        var sb = new StringBuilder(len + 2);
        GetWindowText(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    private static string ResolveAppName(uint pid, Dictionary<uint, string> cache)
    {
        if (cache.TryGetValue(pid, out var cached))
        {
            return cached;
        }
        var name = "应用";
        try
        {
            using var proc = Process.GetProcessById((int)pid);
            var info = proc.MainModule?.FileVersionInfo;
            var product = info?.ProductName?.Trim();
            var desc = info?.FileDescription?.Trim();
            if (!string.IsNullOrEmpty(product))
            {
                name = product;
            }
            else if (!string.IsNullOrEmpty(desc))
            {
                name = desc;
            }
            else if (!string.IsNullOrEmpty(proc.ProcessName))
            {
                name = proc.ProcessName;
            }
        }
        catch
        {
            // 系统受保护进程可能拒绝读取模块信息：保持通用名称，不中断枚举
        }
        cache[pid] = name;
        return name;
    }

    private static bool IsElevatedPid(uint pid)
    {
        var proc = IntPtr.Zero;
        var token = IntPtr.Zero;
        try
        {
            proc = OpenProcess(ProcessQueryLimitedInformation, false, pid);
            if (proc == IntPtr.Zero || !OpenProcessToken(proc, TokenQuery, out token))
            {
                return false;
            }
            return GetTokenInformation(token, TokenElevation, out var elevated, sizeof(int), out _) && elevated != 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (token != IntPtr.Zero)
            {
                CloseHandle(token);
            }
            if (proc != IntPtr.Zero)
            {
                CloseHandle(proc);
            }
        }
    }
}
