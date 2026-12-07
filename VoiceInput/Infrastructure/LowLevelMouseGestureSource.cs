using System.Runtime.InteropServices;
using PengchuanTray.VoiceInput.Domain;

namespace PengchuanTray.VoiceInput.Infrastructure;

/// <summary>
/// 全局低级鼠标钩子（WH_MOUSE_LL）：中键长按触发语音输入、双击左键模拟发送键。
///
/// ## 中键策略（为什么不是「先拦后重放」）
/// 需求是「短按保留浏览器自动滚动」。而自动滚动是浏览器在**中键按下瞬间**进入的模式，
/// 如果先把按下拦住、判定是短按后再补发一对 down+up，浏览器看到的是「瞬间按下又抬起」，
/// 自动滚动会被立刻取消——也就是说「缓冲重放」实现不了这个需求。
/// 因此这里采用**按下直接放行**：
///   · 短按（&lt; 阈值）→ 系统事件原样流过，浏览器自动滚动、链接新标签完全不受影响；
///   · 长按（≥ 阈值）→ 按住期间录音，松开时**吞掉抬起**，避免误开新标签。
///     代价：浏览器可能停留在「自动滚动已武装」状态，下一次点击会自动解除（自愈）。
///   · 想要彻底不让中键干扰浏览器时，打开「完全接管中键」开关，按下/抬起都吞掉
///    （等价 Scribe 的 suppress 行为）。
///
/// ## 双击左键 → 发送
/// 只在「武装窗口」内生效（由控制器在文字注入成功后打开，默认 4 秒，
/// 且要求前台窗口与注入时一致）。窗口外一个左键事件都不碰。
/// 第二次按下与抬起都被吞掉，目标程序看不到这次点击，只看到我们注入的发送键。
///
/// ## 注入事件过滤
/// 带 LLMHF_INJECTED 的事件一律放行。这条同时保护两处：手机触控板注入的左键
///（MouseRelayClient）与 TextInjector 自己的 LeftClick，避免自激。
/// </summary>
internal sealed class LowLevelMouseGestureSource : IDisposable
{
    private const int WH_MOUSE_LL = 14;
    private const int WM_MBUTTONDOWN = 0x0207;
    private const int WM_MBUTTONUP = 0x0208;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_LBUTTONUP = 0x0202;
    private const uint LLMHF_INJECTED = 0x00000001;
    private const uint LLMHF_LOWER_IL_INJECTED = 0x00000002;

    private readonly Action<VoiceGesture> _emit;
    private readonly Action<string> _log;
    private readonly object _stateLock = new();

    private Thread? _thread;
    private uint _threadId;
    private IntPtr _hookId = IntPtr.Zero;
    private HookProc? _hookProc; // 必须持有引用，否则委托被 GC 后钩子回调直接崩
    private volatile bool _disposed;

    // 中键状态
    private bool _middleDown;
    private long _middleDownTicks;
    private bool _longPressStarted;
    private System.Threading.Timer? _longPressTimer;

    // 左键双击状态
    private long _lastLeftDownTicks;
    private bool _swallowLeftUp;

    public LowLevelMouseGestureSource(Action<VoiceGesture> emit, Action<string> log)
    {
        _emit = emit;
        _log = log;
    }

    /// <summary>中键长按阈值（毫秒）。低于它的按下视为普通中键点击。</summary>
    public int HoldThresholdMs { get; set; } = 300;

    /// <summary>Toggle 模式：中键按下/抬起全部吞掉，短按即开始/结束录音。</summary>
    public bool ToggleMode { get; set; }

    /// <summary>完全接管中键：即使 Hold 模式也吞掉按下，浏览器自动滚动会失效。</summary>
    public bool TakeOverMiddleClick { get; set; }

    /// <summary>双击左键是否已被允许（由控制器提供的「武装窗口 + 前台窗口一致」判定）。</summary>
    public Func<bool>? IsSendArmed { get; set; }

    public bool IsInstalled => _hookId != IntPtr.Zero;

    /// <summary>安装钩子（幂等）。已在运行则直接返回。</summary>
    public void Install()
    {
        if (_disposed || (_thread is { IsAlive: true } && _hookId != IntPtr.Zero))
        {
            return;
        }
        Uninstall();

        var ready = new ManualResetEventSlim(false);
        _thread = new Thread(() => HookThread(ready))
        {
            IsBackground = true,
            Name = "VoiceInputMouseHook",
            // 低级钩子要求回调尽快返回：给专用线程较高优先级，减少被抢占导致的系统超时摘钩
            Priority = ThreadPriority.Highest,
        };
        _thread.Start();
        // 最多等 3 秒：钩子装不上不影响托盘其它功能
        ready.Wait(TimeSpan.FromSeconds(3));
    }

    /// <summary>卸载钩子（幂等）。</summary>
    public void Uninstall()
    {
        var thread = _thread;
        if (thread is null)
        {
            return;
        }
        try
        {
            if (_threadId != 0)
            {
                PostThreadMessage(_threadId, 0x0012 /* WM_QUIT */, IntPtr.Zero, IntPtr.Zero);
            }
            thread.Join(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // 退出路径忽略
        }
        _thread = null;
        _threadId = 0;
        _hookId = IntPtr.Zero;
        lock (_stateLock)
        {
            _middleDown = false;
            _longPressStarted = false;
            _longPressTimer?.Dispose();
            _longPressTimer = null;
            _swallowLeftUp = false;
            _lastLeftDownTicks = 0;
        }
    }

    /// <summary>存活检查：线程死掉或句柄丢失时重新安装（由托盘既有 ticker 定期调用）。</summary>
    public void EnsureAlive()
    {
        if (_disposed)
        {
            return;
        }
        if (_thread is null || !_thread.IsAlive || _hookId == IntPtr.Zero)
        {
            _log("鼠标钩子已失效，重新安装");
            Install();
        }
    }

    public void Dispose()
    {
        _disposed = true;
        Uninstall();
    }

    private void HookThread(ManualResetEventSlim ready)
    {
        try
        {
            _threadId = GetCurrentThreadId();
            _hookProc = HookCallback;
            _hookId = SetWindowsHookEx(WH_MOUSE_LL, _hookProc, GetModuleHandle(null), 0);
            if (_hookId == IntPtr.Zero)
            {
                _log($"鼠标钩子安装失败，Win32 错误码 {Marshal.GetLastWin32Error()}");
            }
        }
        catch (Exception ex)
        {
            _log($"鼠标钩子线程异常：{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            ready.Set();
        }

        // 低级钩子要求所在线程持续抽消息，否则系统会摘钩
        while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            TranslateMessage(ref msg);
            DispatchMessage(ref msg);
        }

        if (_hookId != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_hookId);
            _hookId = IntPtr.Zero;
        }
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode < 0)
        {
            return CallNextHookEx(_hookId, nCode, wParam, lParam);
        }
        try
        {
            var msg = (int)wParam;
            var isButton = msg is WM_MBUTTONDOWN or WM_MBUTTONUP or WM_LBUTTONDOWN or WM_LBUTTONUP;

            // 注入事件一律放行：手机触控板注入的左键、TextInjector 的 LeftClick 都走这里。
            // 注意这里的判据是「本进程自己的 injector 打标记」以外的所有注入事件——
            // 2026-12-06 实测：本机部分鼠标/触控板驱动也是以注入方式上报按钮的，
            // 所以不能只看这个标志就丢弃，而是先记进诊断计数，让「收不到事件」
            // 与「收到了但被判为注入」在日志里能分开。
            var info = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
            var injected = (info.Flags & (LLMHF_INJECTED | LLMHF_LOWER_IL_INJECTED)) != 0;

            if (isButton)
            {
                RecordButtonEvent(msg, injected);
            }

            if (injected)
            {
                return CallNextHookEx(_hookId, nCode, wParam, lParam);
            }

            switch (msg)
            {
                case WM_MBUTTONDOWN:
                    return OnMiddleDown(nCode, wParam, lParam);
                case WM_MBUTTONUP:
                    return OnMiddleUp(nCode, wParam, lParam);
                case WM_LBUTTONDOWN:
                    return OnLeftDown(nCode, wParam, lParam);
                case WM_LBUTTONUP:
                    return OnLeftUp(nCode, wParam, lParam);
                default:
                    return CallNextHookEx(_hookId, nCode, wParam, lParam);
            }
        }
        catch
        {
            // 钩子回调绝不能抛：抛出去会让系统直接摘钩
            return CallNextHookEx(_hookId, nCode, wParam, lParam);
        }
    }

    // ===== 诊断计数（2026-12-06 加入）=====
    // 「长按没反应」有两种完全不同的原因，日志里必须能分开：
    //   · 钩子一个事件都没收到  → 被别的程序（如 Scribe）先吞了，或钩子被系统摘除
    //   · 收到了但判成注入事件  → 本机鼠标/触控板驱动以注入通道上报
    private long _evtButton;
    private long _evtMiddle;
    private long _evtInjected;
    private long _evtSwallowed;
    private DateTime _lastHookReportUtc = DateTime.MinValue;
    private int _lastReportedButtons;

    /// <summary>累计统计快照，供托盘日志与「诊断」菜单使用。</summary>
    public (long Buttons, long Middle, long Injected, long Swallowed) Diagnostics =>
        (Interlocked.Read(ref _evtButton), Interlocked.Read(ref _evtMiddle),
         Interlocked.Read(ref _evtInjected), Interlocked.Read(ref _evtSwallowed));

    /// <summary>按钮事件计数 + 周期性自报（每收到首个事件与之后每 20 个记一次，避免刷屏）。</summary>
    private void RecordButtonEvent(int msg, bool injected)
    {
        Interlocked.Increment(ref _evtButton);
        if (msg is WM_MBUTTONDOWN or WM_MBUTTONUP)
        {
            Interlocked.Increment(ref _evtMiddle);
        }
        if (injected)
        {
            Interlocked.Increment(ref _evtInjected);
        }

        var total = (int)Interlocked.Read(ref _evtButton);
        // 首个事件必记（证明钩子活着）；之后每 20 个记一次
        if (total == 1 || total % 20 == 0)
        {
            _log($"[鼠标钩子] 收到事件={total} 中键={Interlocked.Read(ref _evtMiddle)} "
                + $"注入={Interlocked.Read(ref _evtInjected)}");
        }
    }

    /// <summary>
    /// 健康自检（由托盘 ticker 定期调用）：判断「钩子装了但一个事件都收不到」。
    ///
    /// 这是 2026-12-06 实际踩到的故障：Scribe 也装了 WH_MOUSE_LL 且 suppress=true，
    /// 它先把中键事件吞掉，排在后面的钩子**永远收不到**，表现就是「长按毫无反应」。
    /// 低级钩子之间无法抢占优先级，所以只能检测 + 明确告知用户，
    /// 而不是让功能静默失效。
    /// </summary>
    public void ReportIfSilent()
    {
        if (_disposed || !IsInstalled)
        {
            return;
        }
        var now = DateTime.UtcNow;
        if ((now - _lastHookReportUtc).TotalSeconds < 30)
        {
            return;
        }
        _lastHookReportUtc = now;

        var buttons = (int)Interlocked.Read(ref _evtButton);
        if (buttons == _lastReportedButtons)
        {
            // 30 秒内没有任何新按钮事件：可能是用户没动鼠标，也可能被吞了。
            // 只记一行「静默」提示，累计三次以上才升级为告警，避免误报打扰。
            _silentWindows++;
            if (_silentWindows == 3)
            {
                _log("[鼠标钩子] 已连续 90 秒未收到任何鼠标按钮事件；"
                    + "若你确实在点鼠标，说明事件被其他程序（如 Scribe）优先吞掉");
            }
        }
        else
        {
            _silentWindows = 0;
            _lastReportedButtons = buttons;
        }
    }

    /// <summary>连续「无事件」的 30 秒窗口数（用于静默检测）。</summary>
    private int _silentWindows;

    /// <summary>
    /// 中键按下：**一律先吞掉**，不交给系统。
    ///
    /// 为什么改成「先吞」（2026-12-07 用户实测反馈）：
    /// 上一版是「按下直接放行」，结果长按时浏览器先弹出自动滚动图标（那个上下箭头），
    /// 用户看到的反馈是「在滚动」而不是「在听我说话」，而且按住期间页面还会跟着鼠标滚。
    /// 现在改为：按下先扣住 → 300 ms 内抬起=短按（补发一次原生点击）→ 超过=长按（开始录音，
    /// 永远不补发）。这样长按既没有滚动图标、也不会滚页面。
    /// 代价：短按的自动滚动可能不如原生（补发的 down+up 间隔很短），
    /// 但链接新标签等 auxclick 行为不受影响；真需要原生自动滚动可开「完全接管中键」=关。
    /// </summary>
    private IntPtr OnMiddleDown(int nCode, IntPtr wParam, IntPtr lParam)
    {
        // 中键按下一律吞掉，统计一次「本程序拦截了多少事件」（诊断用）
        Interlocked.Increment(ref _evtSwallowed);
        lock (_stateLock)
        {
            _middleDown = true;
            _middleDownTicks = Environment.TickCount64;
            _longPressStarted = false;
            _longPressTimer?.Dispose();
            if (!ToggleMode)
            {
                _longPressTimer = new System.Threading.Timer(_ => OnLongPressElapsed(), null,
                    Math.Max(50, HoldThresholdMs), Timeout.Infinite);
            }
        }
        return new IntPtr(1);
    }

    /// <summary>阈值到点：仍按住则宣布「长按开始」，Hold 模式从这里进入录音。</summary>
    private void OnLongPressElapsed()
    {
        bool started;
        lock (_stateLock)
        {
            if (!_middleDown || _longPressStarted)
            {
                return;
            }
            _longPressStarted = true;
            started = true;
        }
        if (started)
        {
            _emit(new VoiceGesture(VoiceGestureKind.MiddleLongPressStart, TimeSpan.FromMilliseconds(HoldThresholdMs)));
        }
    }

    private IntPtr OnMiddleUp(int nCode, IntPtr wParam, IntPtr lParam)
    {
        bool wasLong;
        bool toggle = ToggleMode;
        TimeSpan held;
        lock (_stateLock)
        {
            _middleDown = false;
            _longPressTimer?.Dispose();
            _longPressTimer = null;
            wasLong = _longPressStarted;
            _longPressStarted = false;
            held = TimeSpan.FromMilliseconds(Math.Max(0, Environment.TickCount64 - _middleDownTicks));
        }

        if (toggle)
        {
            // Toggle 模式：每次完整点击都算一次「开始/结束」命令
            _emit(new VoiceGesture(VoiceGestureKind.MiddleShortPress, held));
            return new IntPtr(1);
        }
        if (wasLong)
        {
            // 长按结束：抬起也吞掉，系统完全不知道有过这次中键
            _emit(new VoiceGesture(VoiceGestureKind.MiddlePressEnd, held));
            return new IntPtr(1);
        }
        if (!TakeOverMiddleClick)
        {
            // 短按：补发一次原生中键点击，保持浏览器等程序的原有行为。
            // 不能在这里同步 SendInput（会造成钩子重入），丢到线程池稍后补发。
            ReplayMiddleClick();
        }
        return new IntPtr(1);
    }

    /// <summary>短按补发：异步发一对中键 down+up，并打上「本程序补发」标记。</summary>
    private void ReplayMiddleClick()
    {
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                SendMouse(MOUSEEVENTF_MIDDLEDOWN);
                Thread.Sleep(15);
                SendMouse(MOUSEEVENTF_MIDDLEUP);
            }
            catch
            {
                // 补发失败只影响「短按的原生行为」，不影响语音
            }
        });
    }

    private static void SendMouse(uint flags)
    {
        var inputs = new INPUT[1];
        inputs[0].Type = INPUT_MOUSE;
        inputs[0].Union.Mouse = new MOUSEINPUT
        {
            Flags = flags,
            ExtraInfo = (IntPtr)ReplayMark,
        };
        SendInput(1, inputs, Marshal.SizeOf<INPUT>());
    }

    private IntPtr OnLeftDown(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (IsSendArmed is null || !IsSendArmed())
        {
            lock (_stateLock)
            {
                _lastLeftDownTicks = 0;
                _swallowLeftUp = false;
            }
            return CallNextHookEx(_hookId, nCode, wParam, lParam);
        }

        var now = Environment.TickCount64;
        var doubleClickMs = Math.Max(200, GetDoubleClickTime());
        bool isSecond;
        lock (_stateLock)
        {
            isSecond = _lastLeftDownTicks != 0 && now - _lastLeftDownTicks <= doubleClickMs;
            if (isSecond)
            {
                _swallowLeftUp = true;
                _lastLeftDownTicks = 0; // 三连击不再重复触发
            }
            else
            {
                _lastLeftDownTicks = now;
            }
        }

        // 第二次按下直接吞掉：目标程序看不到这次点击，只看到随后注入的发送键
        return isSecond ? new IntPtr(1) : CallNextHookEx(_hookId, nCode, wParam, lParam);
    }

    private IntPtr OnLeftUp(int nCode, IntPtr wParam, IntPtr lParam)
    {
        bool swallow;
        lock (_stateLock)
        {
            swallow = _swallowLeftUp;
            _swallowLeftUp = false;
        }
        if (!swallow)
        {
            return CallNextHookEx(_hookId, nCode, wParam, lParam);
        }
        _emit(new VoiceGesture(VoiceGestureKind.DoubleLeftClick, TimeSpan.Zero));
        return new IntPtr(1);
    }

    // ===== Win32 =====

    private delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSLLHOOKSTRUCT
    {
        public POINT Point;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr Hwnd;
        public uint Message;
        public IntPtr WParam;
        public IntPtr LParam;
        public uint Time;
        public int PointX;
        public int PointY;
        public uint Private;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern int GetMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern bool PostThreadMessage(uint idThread, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    [DllImport("user32.dll")]
    private static extern uint GetDoubleClickTime();

    // ===== 短按补发（中键点击）=====
    private const uint INPUT_MOUSE = 0;
    private const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
    private const uint MOUSEEVENTF_MIDDLEUP = 0x0040;

    /// <summary>补发事件的 dwExtraInfo 标记：钩子据此识别「这是本程序补发的」。</summary>
    private const int ReplayMark = 0x50435631; // "PCV1"

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int Dx;
        public int Dy;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct INPUTUNION
    {
        [FieldOffset(0)] public MOUSEINPUT Mouse;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint Type;
        public INPUTUNION Union;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);
}
