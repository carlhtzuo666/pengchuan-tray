using System.Runtime.InteropServices;
using PengchuanTray.VoiceInput.Domain;

namespace PengchuanTray.VoiceInput.Infrastructure;

/// <summary>
/// 键盘触发（MSIX 安全版）：<c>RegisterHotKey</c> + <c>GetAsyncKeyState</c> 轮询。
///
/// ## 为什么不用 WH_KEYBOARD_LL（2026-12-06 实测，必读）
/// MSIX 打包应用运行在 AppContainer 隔离中，**全局低级钩子会被系统静默拒绝回调**：
/// <c>SetWindowsHookEx</c> 返回非零句柄（看起来成功），但回调一次都不会被调用。
/// 独立进程（非 MSIX）里同一份代码完全正常，因此这不是代码 bug 而是环境限制。
/// 唯一能让 LL 钩子在打包应用里工作的方法是声明 <c>uiAccess="true"</c> 并签名安装到
/// Program Files，对本项目过重，且 Store 审核也很难通过。
///
/// ## 本方案
/// - **RegisterHotKey**：注册系统级热键用于「按下」通知。系统热键不依赖钩子链，
///   不会被 Scribe 之类的程序抢占，也不需要 UIAccess。
/// - **GetAsyncKeyState 轮询**：热键只能通知「按下」，无法通知「松开」，
///   所以按下后用 40ms 间隔轮询按键是否仍处于按下状态，松开即结束录音。
///   40ms 对「按住说话」完全够用；只在按住期间轮询，空闲时零开销（不违反 §16）。
///
/// ## 与鼠标钩子的关系
/// 鼠标钩子在 MSIX 里同样受限，因此**中键触发在打包版里不可用**；
/// 键盘热键是打包环境下唯一可靠的触发方式。
/// </summary>
internal sealed class HotkeyTrigger : IDisposable
{
    private const int WM_HOTKEY = 0x0312;
    private const uint MOD_NOREPEAT = 0x4000;
    private const int VK_LBUTTON = 0x01;

    private readonly int _virtualKey;
    private readonly Action<VoiceGesture> _emit;
    private readonly Action<string> _log;
    private readonly object _stateLock = new();

    private HotkeyWindow? _window;
    private System.Threading.Timer? _pollTimer;
    private System.Threading.Timer? _longPressTimer;
    private bool _keyDown;
    private long _keyDownTicks;
    private bool _longPressStarted;
    private volatile bool _disposed;

    public HotkeyTrigger(int virtualKey, Action<VoiceGesture> emit, Action<string> log)
    {
        _virtualKey = virtualKey;
        _emit = emit;
        _log = log;
    }

    /// <summary>长按阈值（毫秒）。</summary>
    public int HoldThresholdMs { get; set; } = 300;

    /// <summary>Toggle 模式：按一下开始、再按一下结束。</summary>
    public bool ToggleMode { get; set; }

    public bool IsInstalled => _window is { IsRegistered: true };

    /// <summary>累计收到的热键次数（诊断用）。</summary>
    public long HotkeyCount => Interlocked.Read(ref _hotkeyCount);

    private long _hotkeyCount;

    public void Install()
    {
        if (_disposed || _window is not null)
        {
            return;
        }
        try
        {
            var window = new HotkeyWindow(OnHotkey);
            var ok = window.Register(_virtualKey, MOD_NOREPEAT);
            if (!ok)
            {
                var err = Marshal.GetLastWin32Error();
                _log($"注册热键失败 VK=0x{_virtualKey:X2} 错误码={err}"
                    + (err == 1409 ? "（该键已被其它程序占用，请换一个键）" : ""));
                window.Dispose();
                return;
            }
            _window = window;
            _log($"键盘热键已注册（VK=0x{_virtualKey:X2}，打包版可用的触发通道）");
        }
        catch (Exception ex)
        {
            _log($"注册热键异常：{ex.GetType().Name}: {ex.Message}");
        }
    }

    public void Uninstall()
    {
        var window = _window;
        _window = null;
        try { window?.Dispose(); } catch { /* 退出路径忽略 */ }

        lock (_stateLock)
        {
            _pollTimer?.Dispose();
            _pollTimer = null;
            _longPressTimer?.Dispose();
            _longPressTimer = null;
            _keyDown = false;
            _longPressStarted = false;
        }
    }

    public void EnsureAlive()
    {
        if (_disposed || IsInstalled)
        {
            return;
        }
        _log("键盘热键已失效，重新注册");
        Install();
    }

    public void Dispose()
    {
        _disposed = true;
        Uninstall();
    }

    /// <summary>热键被按下（系统回调）。只做状态切换，不做任何耗时操作。</summary>
    private void OnHotkey()
    {
        if (_disposed)
        {
            return;
        }
        Interlocked.Increment(ref _hotkeyCount);

        lock (_stateLock)
        {
            if (_keyDown)
            {
                return; // 自动重复：忽略
            }
            _keyDown = true;
            _keyDownTicks = Environment.TickCount64;
            _longPressStarted = false;

            if (ToggleMode)
            {
                _keyDown = false; // Toggle 立刻复位，等下次按下
            }
            else
            {
                // 开始轮询「是否还按着」——热键只通知按下，松开必须自己查
                _pollTimer?.Dispose();
                _pollTimer = new System.Threading.Timer(_ => PollKeyState(), null, 40, 40);
                _longPressTimer?.Dispose();
                _longPressTimer = new System.Threading.Timer(_ => OnLongPressElapsed(), null,
                    Math.Max(50, HoldThresholdMs), Timeout.Infinite);
            }
        }

        if (ToggleMode)
        {
            _log("[语音热键] Toggle 触发");
            _emit(new VoiceGesture(VoiceGestureKind.MiddleShortPress, TimeSpan.Zero));
        }
    }

    private void OnLongPressElapsed()
    {
        bool start;
        lock (_stateLock)
        {
            if (!_keyDown || _longPressStarted)
            {
                return;
            }
            _longPressStarted = true;
            start = true;
        }
        if (start)
        {
            _log("[语音热键] 检测到长按，开始录音");
            _emit(new VoiceGesture(VoiceGestureKind.MiddleLongPressStart,
                TimeSpan.FromMilliseconds(HoldThresholdMs)));
        }
    }

    /// <summary>轮询按键是否仍按下：松开则结束录音并停掉轮询（空闲零开销）。</summary>
    private void PollKeyState()
    {
        if (_disposed)
        {
            return;
        }
        // 高位置位表示当前按下
        var down = (GetAsyncKeyState(_virtualKey) & 0x8000) != 0;
        if (down)
        {
            return;
        }

        bool wasLong;
        TimeSpan held;
        lock (_stateLock)
        {
            if (!_keyDown)
            {
                return;
            }
            _keyDown = false;
            _pollTimer?.Dispose();
            _pollTimer = null;
            _longPressTimer?.Dispose();
            _longPressTimer = null;
            wasLong = _longPressStarted;
            _longPressStarted = false;
            held = TimeSpan.FromMilliseconds(Math.Max(0, Environment.TickCount64 - _keyDownTicks));
        }

        if (wasLong)
        {
            _log($"[语音热键] 松开，结束录音（按住 {held.TotalMilliseconds:F0}ms）");
            _emit(new VoiceGesture(VoiceGestureKind.MiddlePressEnd, held));
        }
    }

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    /// <summary>
    /// 一个只用来接收 WM_HOTKEY 的隐藏消息窗口。
    /// 用 WinForms 的 NativeWindow 省掉手写 WndProc 注册类，够用且不引入依赖。
    /// </summary>
    private sealed class HotkeyWindow : NativeWindow, IDisposable
    {
        private readonly Action _onHotkey;
        private bool _registered;

        public HotkeyWindow(Action onHotkey)
        {
            _onHotkey = onHotkey;
            // 用 message-only 窗口：不可见、不抢焦点
            CreateHandle(new CreateParams
            {
                Caption = "PengchuanVoiceHotkey",
                X = 0, Y = 0, Width = 0, Height = 0,
                Style = 0,
                Parent = new IntPtr(-3), // HWND_MESSAGE
            });
        }

        public bool IsRegistered => _registered;

        public bool Register(int virtualKey, uint modifiers)
        {
            _registered = RegisterHotKey(Handle, 0xB001, modifiers, virtualKey);
            return _registered;
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_HOTKEY)
            {
                try { _onHotkey(); } catch { /* 回调不能抛 */ }
                return;
            }
            base.WndProc(ref m);
        }

        public void Dispose()
        {
            if (_registered)
            {
                try { UnregisterHotKey(Handle, 0xB001); } catch { /* 忽略 */ }
                _registered = false;
            }
            try { DestroyHandle(); } catch { /* 忽略 */ }
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, int vk);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
    }
}
