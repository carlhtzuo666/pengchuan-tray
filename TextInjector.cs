using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace PengchuanTray;

/// <summary>
/// 本地键盘注入：用 Windows 官方 <c>SendInput</c> 模拟真实按键。
///
/// 为什么自己写 P/Invoke 而不引第三方库（InputSimulatorPlus 等）：
/// 本项目只需三个能力（Unicode 键入、Ctrl+V、回车），裸 P/Invoke 约百行且零依赖，
/// 对单文件发布的 MSIX 包体与依赖管理最友好；换任何库底层仍是 SendInput，
/// 安全软件看到的特征完全相同，引库没有收益。
///
/// 注入目标是「当前键盘焦点的输入框」，不是鼠标坐标——SendInput 走键盘通道。
/// 因此调用方必须先让目标输入框获得焦点，否则文字会打进别的窗口。
/// </summary>
internal static class TextInjector
{
    private const uint INPUT_KEYBOARD = 1;
    private const uint INPUT_MOUSE = 0;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint KEYEVENTF_UNICODE = 0x0004;

    // 鼠标事件标志（功能2：手机端触控板驱动电脑光标）
    // MOUSEEVENTF_MOVE 仅与 ABSOLUTE 组合使用（归一化绝对定位兜底）；
    // 绝不单独用相对位移——它受指针加速曲线放大，实测 dx=10 会跳 480 像素。
    private const uint MOUSEEVENTF_MOVE = 0x0001;
    private const uint MOUSEEVENTF_ABSOLUTE = 0x8000;
    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;
    private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    private const uint MOUSEEVENTF_WHEEL = 0x0800;

    private const ushort VK_RETURN = 0x0D;
    private const ushort VK_LCONTROL = 0xA2;
    private const ushort VK_LSHIFT = 0xA0;
    private const ushort VK_V = 0x56;
    private const ushort VK_BACK = 0x08;

    // 物理扫描码：部分应用（Chromium/Electron、游戏、远程桌面）只看扫描码或
    // 用 GetAsyncKeyState 校验修饰键状态，只给 VK 不给扫描码会被当成无效组合键。
    private const ushort SCAN_RETURN = 0x1C;
    private const ushort SCAN_LCONTROL = 0x1D;
    private const ushort SCAN_LSHIFT = 0x2A;
    private const ushort SCAN_V = 0x2F;
    private const ushort SCAN_BACK = 0x0E;

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    /// <summary>
    /// 联合体按 x64 最大成员（MOUSEINPUT）占 32 字节；
    /// 这里显式声明大小，保证 INPUT 结构与系统 ABI 一致（4 + 4 对齐 + 32 = 40 字节），
    /// 否则 cbSize 不符会让 SendInput 直接返回 0 失败。
    /// </summary>
    /// <summary>
    /// 鼠标事件结构：dx/dy 为相对位移；dwFlags 决定是移动还是按键。
    /// 三个 int 字段对应 Win32 MOUSEINPUT 的 dx/dy/mouseData，顺序与 ABI 一致。
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Explicit, Size = 32)]
    private struct INPUTUNION
    {
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public MOUSEINPUT mi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public INPUTUNION u;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    /// <summary>读取当前光标位置（与 SetCursorPos 同一坐标系，见 MoveMouse 注释）</summary>
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetCursorPos(out POINT lpPoint);

    /// <summary>设置光标绝对位置：绕过鼠标加速曲线，位移严格等于像素</summary>
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetCursorPos(int x, int y);

    /// <summary>
    /// 临时切换调用线程的 DPI 感知上下文，返回原值（用完必须还原）。
    /// 注入必须在 unaware 上下文里做，原因见 MoveMouse 注释。
    /// </summary>
    [DllImport("user32.dll")]
    private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr dpiContext);

    /// <summary>DPI_AWARENESS_CONTEXT_UNAWARE = -1：与 Windows 输入系统同一坐标空间</summary>
    private static readonly IntPtr DPI_AWARENESS_CONTEXT_UNAWARE = new(-1);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(IntPtr hWnd, System.Text.StringBuilder text, int count);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(IntPtr hWnd, System.Text.StringBuilder text, int count);

    /// <summary>本机是否具备键盘注入能力（当前仅 Windows 完整实现）</summary>
    internal static bool IsSupported => OperatingSystem.IsWindows();

    /// <summary>
    /// 当前前台窗口句柄。语音输入的「双击左键发送」用它做武装窗口校验：
    /// 只有前台窗口仍是文字注入时的那个，双击才被当作发送，否则一个左键都不拦。
    /// </summary>
    internal static nint ForegroundWindow() => GetForegroundWindow();

    /// <summary>
    /// 当前前台窗口的「类名 | 标题」，仅用于排障日志。
    /// 注入打偏时靠它判断焦点当时到底在哪个窗口（不记录输入内容，无隐私风险）。
    /// </summary>
    internal static string DescribeForegroundWindow()
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero)
        {
            return "(无前台窗口)";
        }
        var cls = new System.Text.StringBuilder(256);
        GetClassNameW(hwnd, cls, cls.Capacity);
        var title = new System.Text.StringBuilder(256);
        GetWindowTextW(hwnd, title, title.Capacity);
        var t = title.ToString();
        if (t.Length > 40)
        {
            t = t.Substring(0, 40) + "…";
        }
        return $"{cls} | {t}";
    }

    /// <summary>
    /// 演示遥控：注入一个语义键（2026-11-30）。
    ///
    /// 用 SendInput 走键盘通道，因此**目标是当前焦点窗口**——用户需先把 PPT/Keynote
    /// 窗口切到前台。返回值只表示 SendInput 是否被系统接受，不表示目标程序真的响应
    ///（参见 PITFALLS TC-023 附录：SendInput 会"返回成功但被静默忽略"）。
    /// </summary>
    internal static bool PressPresentationKey(string semantic)
    {
        ushort vk;
        ushort scan;
        switch (semantic)
        {
            case "next":   // 下一页 / 右方向键
                vk = 0x27; scan = 0x4D; break;
            case "prev":   // 上一页 / 左方向键
                vk = 0x25; scan = 0x4B; break;
            case "start":  // 从头放映
                vk = 0x74; scan = 0x3F; break; // F5
            case "black":  // 黑屏（PowerPoint 的 B 键）
                vk = 0x42; scan = 0x30; break; // 'B'
            case "exit":   // 结束放映
                vk = 0x1B; scan = 0x01; break; // ESC
            case "space":
                vk = 0x20; scan = 0x39; break;
            default:
                return false;
        }
        return Send(
            KeyboardKey(vk, scan, false),
            KeyboardKey(vk, scan, true));
    }

    /// <summary>发送一次回车：等价用户按下 Enter（用于「手机点发送 → 电脑把内容发出去」）</summary>
    internal static bool PressEnter()
    {
        return Send(
            KeyboardKey(VK_RETURN, SCAN_RETURN, false),
            KeyboardKey(VK_RETURN, SCAN_RETURN, true));
    }

    /// <summary>
    /// 发送一次 Ctrl+Enter：部分聊天工具（企业微信、Teams 等）把 Ctrl+Enter 当「发送」，
    /// 而普通 Enter 是换行。语音输入的「双击左键发送」允许用户选这一档。
    /// </summary>
    internal static bool PressCtrlEnter()
    {
        return Send(
            KeyboardKey(VK_LCONTROL, SCAN_LCONTROL, false),
            KeyboardKey(VK_RETURN, SCAN_RETURN, false),
            KeyboardKey(VK_RETURN, SCAN_RETURN, true),
            KeyboardKey(VK_LCONTROL, SCAN_LCONTROL, true));
    }

    /// <summary>
    /// 发送一次 Shift+Enter：文本内部换行专用。
    ///
    /// 为什么文本内换行不能用普通 Enter：聊天类输入框（AI 对话框、微信、Teams 等）
    /// 把 Enter 当作「发送」，用普通 Enter 插换行会把没写完的草稿直接发出去
    /// （真机复现：手机打个换行，电脑端内容被发掉了）。
    /// Shift+Enter 是这些输入框通用的「换行不发送」组合键；
    /// 在记事本/多行文本框里也等同于换行；在单行输入框里则什么都不做，
    /// 比普通 Enter 触发默认提交（发送/搜索）更安全。
    /// </summary>
    internal static bool PressShiftEnter()
    {
        return Send(
            KeyboardKey(VK_LSHIFT, SCAN_LSHIFT, false),
            KeyboardKey(VK_RETURN, SCAN_RETURN, false),
            KeyboardKey(VK_RETURN, SCAN_RETURN, true),
            KeyboardKey(VK_LSHIFT, SCAN_LSHIFT, true));
    }

    /// <summary>
    /// 连发 N 次退格：实时边打边传模式下，手机端删掉字符时电脑端要同步删。
    /// </summary>
    internal static bool PressBackspace(int count)
    {
        if (count <= 0)
        {
            return true;
        }
        var events = new INPUT[count * 2];
        for (var i = 0; i < count; i++)
        {
            events[i * 2] = KeyboardKey(VK_BACK, SCAN_BACK, false);
            events[i * 2 + 1] = KeyboardKey(VK_BACK, SCAN_BACK, true);
        }
        return Send(events);
    }

    /// <summary>发送 Ctrl+V：把剪贴板内容粘贴到焦点输入框</summary>
    internal static bool PressCtrlV()
    {
        return Send(
            KeyboardKey(VK_LCONTROL, SCAN_LCONTROL, false),
            KeyboardKey(VK_V, SCAN_V, false),
            KeyboardKey(VK_V, SCAN_V, true),
            KeyboardKey(VK_LCONTROL, SCAN_LCONTROL, true));
    }

    /// <summary>
    /// 逐字符键入任意 Unicode 文本（含中文，绕过输入法直接送字符事件）。
    /// 每字符间隔很小但不能为零，否则部分应用（浏览器、Electron）会丢字符。
    ///
    /// 换行特殊处理（两轮真机踩坑后定稿）：
    /// 1) 手机端 TextArea 的换行是 U+000A（LF），直接当 Unicode 字符键入会被
    ///    Windows 编辑控件丢弃（第一版：换行挤在一行不上屏）；
    /// 2) 改发普通 Enter 又会在聊天类输入框里被当成「发送」（第二版：换行把草稿发出去）。
    /// 最终一律发 Shift+Enter——聊天框的通用「换行不发送」键，
    /// 记事本/多行框里等同换行，单行框里无副作用。
    /// CRLF 与 LFCR 两种组合只算一次换行，避免多出空行。
    /// </summary>
    internal static bool TypeText(string text, int delayMs = 4)
    {
        if (string.IsNullOrEmpty(text))
        {
            return true;
        }
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            bool sent;
            if (ch == '\r' || ch == '\n')
            {
                // CRLF / LFCR 都只算一次换行
                if (i + 1 < text.Length &&
                    ((ch == '\r' && text[i + 1] == '\n') || (ch == '\n' && text[i + 1] == '\r')))
                {
                    i++;
                }
                // 必须 Shift+Enter：普通 Enter 在聊天框里是「发送」，会把草稿直接发出去
                sent = PressShiftEnter();
            }
            else
            {
                sent = Send(
                    KeyboardUnicode(ch, false),
                    KeyboardUnicode(ch, true));
            }
            if (!sent)
            {
                return false;
            }
            if (delayMs > 0)
            {
                Thread.Sleep(delayMs);
            }
        }
        return true;
    }

    private static INPUT KeyboardKey(ushort vk, ushort scan, bool keyUp)
    {
        return new INPUT
        {
            type = INPUT_KEYBOARD,
            u = new INPUTUNION
            {
                ki = new KEYBDINPUT
                {
                    wVk = vk,
                    wScan = scan,
                    dwFlags = keyUp ? KEYEVENTF_KEYUP : 0,
                    time = 0,
                    dwExtraInfo = IntPtr.Zero
                }
            }
        };
    }

    private static INPUT KeyboardUnicode(char ch, bool keyUp)
    {
        return new INPUT
        {
            type = INPUT_KEYBOARD,
            u = new INPUTUNION
            {
                ki = new KEYBDINPUT
                {
                    wVk = 0,
                    wScan = ch,
                    dwFlags = KEYEVENTF_UNICODE | (keyUp ? KEYEVENTF_KEYUP : 0),
                    time = 0,
                    dwExtraInfo = IntPtr.Zero
                }
            }
        };
    }

    // ---------------- 鼠标注入（功能2：手机触控板驱动电脑光标） ----------------

    /// <summary>
    /// 相对移动光标：dx/dy 为像素增量，与笔记本触控板语义一致。
    ///
    /// **必须用绝对定位（GetCursorPos + SetCursorPos），不能用 MOUSEEVENTF_MOVE 相对位移。**
    /// 原因（真机实测 2026-11-16）：MOUSEEVENTF_MOVE 的 dx/dy 是「鼠标设备单位」，
    /// 会被 Windows 的指针速度设置与加速曲线（MouseSpeed / MouseThreshold1/2）二次放大——
    /// 实测发 dx=10 时光标实际跳了 480 像素（约 48 倍），一连串指令立刻把光标甩到屏幕边缘
    /// 并卡死在那里，用户体感就是「触控板完全失效」。
    /// 绝对定位绕过加速曲线，位移严格等于像素增量，且被屏幕边界正确裁剪。
    ///
    /// 坐标系一致性：GetCursorPos 与 SetCursorPos 在同一进程内使用同一套坐标
    ///（随进程 DPI 感知模式而定），所以「读当前位置 + 加增量 + 写回」不会跨 DPI 比例错位。
    /// </summary>
    internal static bool MoveMouse(int dx, int dy)
    {
        if (dx == 0 && dy == 0)
        {
            return true;
        }
        // 必须在 DPI-unaware 上下文里完成「读位置→算目标→注入→读回校验」整段。
        //
        // 为什么在这里做而不是只靠进程级设置（真机实测，2026-11-16）：
        //  · 本程序以 `dotnet PengchuanTray.dll` 启动时，app.manifest 属于 dotnet.exe
        //    宿主，清单里的 dpiAwareness=unaware 完全不生效；
        //  · ApplicationConfiguration.Initialize() 内部会按项目默认把 DPI 设成
        //    PerMonitorV2，于是 GetSystemMetrics 报物理尺寸 1920x1200、
        //    SetCursorPos 却按逻辑坐标解释 → 返回 False、光标纹丝不动；
        //  · 中继回调跑在后台线程，进程启动时对主线程做的设置管不到它。
        // 因此每个线程在真正注入前自己钉一次上下文，最稳。
        var prev = SetThreadDpiAwarenessContext(DPI_AWARENESS_CONTEXT_UNAWARE);
        try
        {
            return MoveMouseInUnawareContext(dx, dy);
        }
        finally
        {
            if (prev != IntPtr.Zero)
            {
                SetThreadDpiAwarenessContext(prev);
            }
        }
    }

    private static bool MoveMouseInUnawareContext(int dx, int dy)
    {
        if (!GetCursorPos(out var p))
        {
            LastMouseError = $"GetCursorPos 失败 err={Marshal.GetLastWin32Error()}";
            return false;
        }

        var width = GetSystemMetrics(0);
        var height = GetSystemMetrics(1);
        var targetX = Math.Clamp(p.X + dx, 0, Math.Max(0, width - 1));
        var targetY = Math.Clamp(p.Y + dy, 0, Math.Max(0, height - 1));

        // 主路径：绝对定位（绕过加速曲线，位移严格等于像素）
        var setOk = SetCursorPos(targetX, targetY);
        GetCursorPos(out var afterSet);
        if (Math.Abs(afterSet.X - targetX) <= 2 && Math.Abs(afterSet.Y - targetY) <= 2)
        {
            return true;
        }

        // 兜底：SendInput 归一化绝对定位（走输入队列，与真实鼠标同一通路）
        var nx = (int)(targetX * 65535.0 / Math.Max(1, width - 1));
        var ny = (int)(targetY * 65535.0 / Math.Max(1, height - 1));
        var inputOk = Send(MouseEvent(nx, ny, MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE, 0));
        GetCursorPos(out var afterInput);
        if (Math.Abs(afterInput.X - targetX) <= 2 && Math.Abs(afterInput.Y - targetY) <= 2)
        {
            return true;
        }

        LastMouseError = $"移动失败 SetCursorPos={setOk} SendInput={inputOk} " +
                         $"目标=({targetX},{targetY}) 读回=({afterSet.X},{afterSet.Y})/({afterInput.X},{afterInput.Y}) " +
                         $"起点=({p.X},{p.Y}) 屏幕={width}x{height} err={Marshal.GetLastWin32Error()}";
        return false;
    }




    /// <summary>上一次鼠标注入失败的原因（供托盘落日志排查）</summary>
    internal static string LastMouseError = string.Empty;

    /// <summary>
    /// 读当前光标位置（供日志用）。刻意不用 WinForms 的 Cursor.Position：
    /// 本进程是 PerMonitorV2，WinForms 会按窗口 DPI 二次换算，而 Win32 GetCursorPos
    /// 返回的是物理像素——两者混用会得到互相矛盾的坐标（实测日志里读出 1560,648
    /// 而真实位置是 800,500），排查时极具误导性。
    /// </summary>
    internal static string QueryCursorForLog()
    {
        return GetCursorPos(out var p) ? $"{p.X},{p.Y}" : "读取失败";
    }

    /// <summary>在光标当前位置单击左键（手机端双击触控板按钮触发）</summary>
    internal static bool LeftClick()
    {
        return Send(
            MouseEvent(0, 0, MOUSEEVENTF_LEFTDOWN, 0),
            MouseEvent(0, 0, MOUSEEVENTF_LEFTUP, 0));
    }

    /// <summary>按下左键不松开（手机遥控页长按拖动开始，2026-12-16）</summary>
    internal static bool LeftDown()
    {
        return Send(MouseEvent(0, 0, MOUSEEVENTF_LEFTDOWN, 0));
    }

    /// <summary>松开左键（手机遥控页长按拖动结束，2026-12-16）</summary>
    internal static bool LeftUp()
    {
        return Send(MouseEvent(0, 0, MOUSEEVENTF_LEFTUP, 0));
    }

    /// <summary>在光标当前位置单击右键（手机遥控页新增，2026-12-16）</summary>
    internal static bool RightClick()
    {
        return Send(
            MouseEvent(0, 0, MOUSEEVENTF_RIGHTDOWN, 0),
            MouseEvent(0, 0, MOUSEEVENTF_RIGHTUP, 0));
    }

    /// <summary>
    /// 手机遥控：按语义键名 + 修饰键组合注入（2026-12-16）。
    /// 语义键名与手机端约定一致，且只允许白名单内的键与修饰键；
    /// 非法键名返回 false，绝不把任意 VK 透传给 SendInput。
    /// </summary>
    internal static bool PressRemoteKey(string key, string modsCsv)
    {
        if (!TryMapRemoteKey(key, out var vk, out var scan))
        {
            return false;
        }
        var modifiers = new List<(ushort Vk, ushort Scan)>();
        if (!string.IsNullOrEmpty(modsCsv))
        {
            foreach (var raw in modsCsv.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                var mod = raw.Trim().ToLowerInvariant();
                switch (mod)
                {
                    case "ctrl": modifiers.Add((0xA2, 0x1D)); break;
                    case "shift": modifiers.Add((0xA0, 0x2A)); break;
                    case "alt": modifiers.Add((0xA4, 0x38)); break;
                    case "win": modifiers.Add((0x5B, 0x5B)); break;
                    default: return false;
                }
            }
        }
        var events = new List<INPUT>();
        foreach (var m in modifiers)
        {
            events.Add(KeyboardKey(m.Vk, m.Scan, false));
        }
        events.Add(KeyboardKey(vk, scan, false));
        events.Add(KeyboardKey(vk, scan, true));
        for (var i = modifiers.Count - 1; i >= 0; i--)
        {
            events.Add(KeyboardKey(modifiers[i].Vk, modifiers[i].Scan, true));
        }
        return Send(events.ToArray());
    }

    /// <summary>
    /// 网页遥控按键白名单（FR-59，2026-12-25）：复用手机遥控同一份语义键映射，避免两处白名单漂移。
    /// </summary>
    internal static bool IsAllowedRemoteKey(string key)
        => !string.IsNullOrEmpty(key) && TryMapRemoteKey(key, out _, out _);

    /// <summary>语义键名 → Windows 虚拟键码 + 扫描码（白名单）</summary>
    private static bool TryMapRemoteKey(string key, out ushort vk, out ushort scan)
    {
        vk = 0;
        scan = 0;
        switch (key)
        {
            case "enter": vk = 0x0D; scan = 0x1C; return true;
            case "esc": vk = 0x1B; scan = 0x01; return true;
            case "tab": vk = 0x09; scan = 0x0F; return true;
            case "space": vk = 0x20; scan = 0x39; return true;
            case "backspace": vk = 0x08; scan = 0x0E; return true;
            case "delete": vk = 0x2E; scan = 0x53; return true;
            case "up": vk = 0x26; scan = 0x48; return true;
            case "down": vk = 0x28; scan = 0x50; return true;
            case "left": vk = 0x25; scan = 0x4B; return true;
            case "right": vk = 0x27; scan = 0x4D; return true;
            case "home": vk = 0x24; scan = 0x47; return true;
            case "end": vk = 0x23; scan = 0x4F; return true;
            case "pageup": vk = 0x21; scan = 0x49; return true;
            case "pagedown": vk = 0x22; scan = 0x51; return true;
            case "f5": vk = 0x74; scan = 0x3F; return true;
            case "a": vk = 0x41; scan = 0x1E; return true;
            case "c": vk = 0x43; scan = 0x2E; return true;
            case "v": vk = 0x56; scan = 0x2F; return true;
            case "x": vk = 0x58; scan = 0x2D; return true;
            case "z": vk = 0x5A; scan = 0x2C; return true;
            case "p": vk = 0x50; scan = 0x19; return true;
            case "s": vk = 0x53; scan = 0x1F; return true;
            case "win": vk = 0x5B; scan = 0x5B; return true;
            // 媒体键：手机遥控页「更多」里的音量与播放控制（2026-12-16）
            case "volumedown": vk = 0xAE; scan = 0x2E; return true;
            case "volumeup": vk = 0xAF; scan = 0x30; return true;
            case "playpause": vk = 0xB3; scan = 0x22; return true;
            default: return false;
        }
    }

    /// <summary>滚轮滚动（正数向上）。预留扩展，暂未接 UI</summary>
    internal static bool ScrollWheel(int delta)
    {
        if (delta == 0)
        {
            return true;
        }
        return Send(MouseEvent(0, 0, MOUSEEVENTF_WHEEL, unchecked((uint)delta)));
    }

    private static INPUT MouseEvent(int dx, int dy, uint flags, uint mouseData)
    {
        return new INPUT
        {
            type = INPUT_MOUSE,
            u = new INPUTUNION
            {
                mi = new MOUSEINPUT
                {
                    dx = dx,
                    dy = dy,
                    mouseData = mouseData,
                    dwFlags = flags,
                    time = 0,
                    dwExtraInfo = IntPtr.Zero
                }
            }
        };
    }

    private static bool Send(params INPUT[] inputs)
    {
        if (inputs.Length == 0)
        {
            return true;
        }
        var sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
        return sent == inputs.Length;
    }
}
