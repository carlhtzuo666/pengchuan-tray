using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using PengchuanTray.ScreenAnnotation.Application;
using PengchuanTray.ScreenAnnotation.Domain;

namespace PengchuanTray.ScreenAnnotation.Infrastructure;

/// <summary>批注开始前的目标窗口快照（顶层窗口；句柄仅在本次批注会话内使用）。</summary>
internal sealed class AnnotationTarget
{
    public AnnotationTarget(long handle, uint pid, string processName, string className, string title)
    {
        Handle = handle;
        Pid = pid;
        ProcessName = processName;
        ClassName = className;
        Title = title;
    }

    public long Handle { get; }
    public uint Pid { get; }
    public string ProcessName { get; }
    public string ClassName { get; }
    public string Title { get; }

    public override string ToString() => $"{ProcessName} | {Title} | {ClassName} | hwnd=0x{Handle:x} pid={Pid}";
}

/// <summary>
/// 跟踪最近一个「真正的应用窗口」。托盘菜单/任务栏/本程序弹层不覆盖它，
/// 这样从托盘菜单进入批注时，仍能回到打开菜单前的输入框所在窗口。
/// </summary>
internal static class ForegroundTracker
{
    private delegate void WinEventDelegate(IntPtr hook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint eventThread, uint eventTime);

    private const uint EventSystemForeground = 0x0003;
    private const uint WineventOutOfContext = 0x0000;
    private const uint WineventSkipOwnProcess = 0x0002;
    private const uint GaRoot = 2;

    private static readonly object Sync = new();
    private static readonly string[] IgnoredClasses =
    {
        "#32768", "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "Progman", "WorkerW",
        "NotifyIconOverflowWindow", "Windows.UI.Core.CoreWindow", "ForegroundStaging",
        "MultitaskingViewFrame", "TopLevelWindowForOverflowXamlIsland", "XamlExplorerHostIslandWindow"
    };

    private static IntPtr _hook;
    private static WinEventDelegate? _callback;
    private static AnnotationTarget? _last;
    private static Action<string>? _log;

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr hmodWinEventProc, WinEventDelegate lpfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool UnhookWinEvent(IntPtr hWinEventHook);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern int GetWindowTextLength(IntPtr hWnd);

    internal static void Install(Action<string> log)
    {
        lock (Sync)
        {
            if (_hook != IntPtr.Zero)
            {
                _log = log;
                return;
            }
            _log = log;
            _callback = OnForegroundChanged;
            _hook = SetWinEventHook(EventSystemForeground, EventSystemForeground, IntPtr.Zero, _callback, 0, 0, WineventOutOfContext | WineventSkipOwnProcess);
            var current = GetForegroundWindow();
            if (IsEligible(current))
            {
                _last = Describe(current);
            }
            log(_hook != IntPtr.Zero
                ? $"[批注注入] 前台目标跟踪已启动，当前记忆 [{_last}]"
                : "[批注注入] 前台目标跟踪启动失败，将从热键触发时的前台窗口取目标");
        }
    }

    internal static void Uninstall()
    {
        lock (Sync)
        {
            if (_hook != IntPtr.Zero)
            {
                UnhookWinEvent(_hook);
                _hook = IntPtr.Zero;
            }
            _callback = null;
            _last = null;
            _log = null;
        }
    }

    internal static AnnotationTarget? Capture()
    {
        lock (Sync)
        {
            var current = GetForegroundWindow();
            if (IsEligible(current))
            {
                _last = Describe(current);
            }
            return _last;
        }
    }

    private static void OnForegroundChanged(IntPtr hook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint eventThread, uint eventTime)
    {
        if (eventType != EventSystemForeground || idObject != 0 || hwnd == IntPtr.Zero)
        {
            return;
        }
        try
        {
            lock (Sync)
            {
                if (IsEligible(hwnd))
                {
                    _last = Describe(hwnd);
                }
            }
        }
        catch
        {
            // 前台事件回调失败不能影响系统输入
        }
    }

    private static bool IsEligible(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd) || !IsWindowVisible(hwnd))
        {
            return false;
        }
        var root = GetAncestor(hwnd, GaRoot);
        if (root != IntPtr.Zero)
        {
            hwnd = root;
        }
        GetWindowThreadProcessId(hwnd, out var pid);
        if (pid == 0 || pid == (uint)Environment.ProcessId)
        {
            return false;
        }
        var cls = ClassNameOf(hwnd);
        if (Array.IndexOf(IgnoredClasses, cls) >= 0)
        {
            return false;
        }
        return true;
    }

    private static AnnotationTarget Describe(IntPtr hwnd)
    {
        var root = GetAncestor(hwnd, GaRoot);
        if (root != IntPtr.Zero)
        {
            hwnd = root;
        }
        GetWindowThreadProcessId(hwnd, out var pid);
        var cls = ClassNameOf(hwnd);
        var title = TitleOf(hwnd);
        var process = string.Empty;
        try
        {
            process = Process.GetProcessById((int)pid).ProcessName;
        }
        catch
        {
            // 进程已退出时保留句柄与类名，交付前还会再次校验
        }
        return new AnnotationTarget(hwnd.ToInt64(), pid, process, cls, title);
    }

    private static string ClassNameOf(IntPtr hwnd)
    {
        var sb = new StringBuilder(256);
        var n = GetClassName(hwnd, sb, sb.Capacity);
        return n > 0 ? sb.ToString(0, n) : string.Empty;
    }

    private static string TitleOf(IntPtr hwnd)
    {
        var len = GetWindowTextLength(hwnd);
        if (len <= 0)
        {
            return string.Empty;
        }
        var sb = new StringBuilder(Math.Min(len + 1, 512));
        var n = GetWindowText(hwnd, sb, sb.Capacity);
        return n > 0 ? sb.ToString(0, n) : string.Empty;
    }
}

/// <summary>
/// 批注完成后的统一交付：合成带标记的原图 + 各标记说明/语音转写文字，回到原窗口并只粘贴一次。
/// 不发送回车。目标不在「确认支持混合粘贴」名单内时，明确提示并只注入文字，避免图片被静默吞掉。
/// </summary>
internal static class AnnotationDelivery
{
    // 跨线程 AttachThreadInput/SetForegroundWindow 卸载输入队列有延迟；140ms 实测会吞掉紧随其后的 Ctrl+V，留足回焦稳定时间。
    private const int FocusSettleMs = 350;
    private const int ClipboardRetryCount = 3;
    private const int ClipboardRetryDelayMs = 90;

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    /// <summary>把各标记说明拼成一段可直接交给大模型的文字；没有说明返回空串。</summary>
    internal static string BuildText(AnnotationDocument document)
    {
        var sb = new StringBuilder();
        foreach (var mark in document.Marks)
        {
            var note = (mark.Note ?? string.Empty).Trim();
            if (note.Length == 0)
            {
                continue;
            }
            if (sb.Length == 0)
            {
                sb.Append("【屏幕批注】");
            }
            sb.AppendLine();
            sb.Append($"标记 {mark.Index}：{note}");
        }
        return sb.ToString();
    }

    /// <summary>
    /// 只对已验证能从同一次粘贴读取图片文件项和纯文本的输入目标做图文混合粘贴。
    /// DS Bot 桌面端的输入框在同一个 PASTE_COMMAND 中先收图片文件、再写入 text/plain；
    /// 其他目标不经源码核实就不假定支持图片，统一降级为纯文字，避免图片被静默吞掉。
    /// </summary>
    internal static bool SupportsImagePaste(AnnotationTarget target)
    {
        var process = target.ProcessName.Trim().ToLowerInvariant();
        return process == "deepseek harness";
    }

    /// <summary>尝试一次完整交付；不论成功、降级还是失败，都在日志与通知里明确结果。</summary>
    internal static bool TryDeliver(AnnotationTarget? target, AnnotationDocument document, Bitmap original, Action<string> log, Action<string, string> notify)
    {
        var text = BuildText(document);
        var hasMarks = document.Marks.Count > 0;
        if (target is null)
        {
            log("[批注注入] 未捕获到批注前的前台窗口，未注入");
            notify("屏幕批注", "未找到批注前的目标窗口，未自动注入；批注已保存，可在批注素材中复制");
            return false;
        }

        var supportsImage = SupportsImagePaste(target);
        log($"[批注注入] 开始 target=[{target}] 支持图片={supportsImage} 标记={document.Marks.Count} 文字={text.Length} 字");

        // 非白名单目标即使有图也只投文字：目标不会处理图片，混贴会让图片无声消失
        if (!supportsImage)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                log("[批注注入] 目标不支持图片且没有可降级的文字，未注入");
                notify("屏幕批注", "目标输入框不支持图片；本次没有说明文字可降级，未自动注入。批注图已保存，可在批注素材中复制");
                return false;
            }
            return Paste(target, null, text, supportsImage, log, notify);
        }

        using var composite = AnnotationRenderer.RenderComposite(original, document.Marks);
        return Paste(target, composite, text.Length > 0 ? text : null, supportsImage, log, notify);
    }

    private static bool Paste(AnnotationTarget target, Bitmap? image, string? text, bool imageExpected, Action<string> log, Action<string, string> notify)
    {
        if (!SetClipboard(image, text, log))
        {
            log("[批注注入] 写入剪贴板失败（可能被其他程序占用）");
            notify("屏幕批注", "剪贴板被占用，批注内容未自动注入；批注素材已保存");
            return false;
        }

        var focus = RemoteApps.FocusWindow(target.Handle.ToString("x"));
        if (focus.Status != "ok")
        {
            log($"[批注注入] 恢复目标窗口失败 status={focus.Status} msg={focus.Message}");
            notify("屏幕批注", $"未能切回批注前的窗口（{focus.Status}），内容已放入剪贴板，可手动粘贴");
            return false;
        }
        Thread.Sleep(FocusSettleMs);
        var hwnd = GetForegroundWindow();
        if (hwnd.ToInt64() != target.Handle)
        {
            log($"[批注注入] 回焦后前台不一致 expected=0x{target.Handle:x} actual=0x{hwnd.ToInt64():x}");
            notify("屏幕批注", "未能确认已回到原输入框，内容已放入剪贴板，可手动粘贴");
            return false;
        }

        var sent = TextInjector.PressCtrlV();
        if (!sent)
        {
            log("[批注注入] Ctrl+V 未被系统接受");
            notify("屏幕批注", "粘贴按键被系统拦截，内容已放入剪贴板，可手动粘贴");
            return false;
        }

        if (imageExpected)
        {
            var size = image is null ? string.Empty : $" {image.Width}x{image.Height}";
            var textPart = string.IsNullOrEmpty(text) ? "（无说明文字）" : $" + 说明文字 {text.Length} 字";
            log($"[批注注入] 已粘贴合成批注图{size}{textPart}，未发送回车");
            return true;
        }

        log($"[批注注入] 目标不支持图片，已降级仅粘贴文字 {text?.Length ?? 0} 字，未发送回车");
        notify("屏幕批注", "目标输入框不支持图片，已降级只注入文字；批注图已保存");
        return true;
    }

    private static bool SetClipboard(Bitmap? image, string? text, Action<string> log)
    {
        for (var i = 0; i < ClipboardRetryCount; i++)
        {
            try
            {
                var data = new DataObject();
                if (image is not null)
                {
                    // CF_DIB/Bitmap 供 Word 等传统富文本目标；PNG 流供 Chromium/Electron 作为图片文件项读取
                    data.SetImage(image);
                    using var png = new MemoryStream();
                    image.Save(png, ImageFormat.Png);
                    png.Position = 0;
                    data.SetData("PNG", false, png);
                }
                if (!string.IsNullOrEmpty(text))
                {
                    data.SetText(text, TextDataFormat.UnicodeText);
                }
                Clipboard.SetDataObject(data, true, ClipboardRetryCount, ClipboardRetryDelayMs);
                return true;
            }
            catch (Exception ex)
            {
                log($"[批注注入] 剪贴板写入重试 {i + 1}/{ClipboardRetryCount}：{ex.GetType().Name}: {ex.Message}");
                Thread.Sleep(ClipboardRetryDelayMs);
            }
        }
        return false;
    }
}
