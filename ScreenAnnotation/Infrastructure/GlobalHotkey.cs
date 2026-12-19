using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace PengchuanTray.ScreenAnnotation.Infrastructure;

/// <summary>
/// 全局热键：RegisterHotKey + 消息专用窗口（HWND_MESSAGE），只在批注线程上创建与销毁。
/// 注册失败返回系统错误码，由调用方转成气泡提示；不影响托盘菜单入口。
/// </summary>
internal sealed class GlobalHotkey : IDisposable
{
    /// <summary>热键按下（在注册线程的消息循环里触发）。</summary>
    public event Action? Pressed;

    private sealed class HotkeyWindow : NativeWindow
    {
        public Action? OnHotkey;

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == AnnotationNative.WmHotkey)
            {
                OnHotkey?.Invoke();
                return;
            }
            base.WndProc(ref m);
        }
    }

    private HotkeyWindow? _window;
    private bool _registered;
    private int _id = 1;

    /// <summary>
    /// 按 "Ctrl+Alt+S" 形式注册；已有注册先注销。
    /// 成功 errorCode=0；格式无效 -1；系统拒绝时为 Win32 错误码（如 1409 已被占用）。
    /// </summary>
    public bool Register(string? hotkeyText, int id, out int errorCode)
    {
        errorCode = -1;
        Unregister();
        if (!TryParse(hotkeyText, out var mods, out var vk))
        {
            return false;
        }
        var window = new HotkeyWindow();
        // HWND_MESSAGE = (HWND)-3：只收消息、不进入窗口层级
        window.CreateHandle(new CreateParams { Parent = new IntPtr(-3) });
        window.OnHotkey = () => Pressed?.Invoke();
        if (!AnnotationNative.RegisterHotKey(window.Handle, id, mods | AnnotationNative.ModNoRepeat, vk))
        {
            errorCode = Marshal.GetLastWin32Error();
            window.DestroyHandle();
            return false;
        }
        _window = window;
        _id = id;
        _registered = true;
        errorCode = 0;
        return true;
    }

    /// <summary>注销当前热键（幂等）。</summary>
    public void Unregister()
    {
        if (_window is null)
        {
            return;
        }
        if (_registered)
        {
            AnnotationNative.UnregisterHotKey(_window.Handle, _id);
        }
        _registered = false;
        _window.DestroyHandle();
        _window = null;
    }

    public void Dispose() => Unregister();

    /// <summary>
    /// 解析 "Ctrl+Alt+S" 这类文本：修饰键名不区分大小写，最后一段是单个键名
    /// （字母/数字/F1–F24 等），且必须至少带一个修饰键，避免拦截普通按键。
    /// </summary>
    public static bool TryParse(string? text, out uint modifiers, out uint vk)
    {
        modifiers = 0;
        vk = 0;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }
        var parts = text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length < 2)
        {
            return false;
        }
        for (var i = 0; i < parts.Length - 1; i++)
        {
            switch (parts[i].ToLowerInvariant())
            {
                case "ctrl":
                case "control":
                    modifiers |= AnnotationNative.ModControl;
                    break;
                case "alt":
                    modifiers |= AnnotationNative.ModAlt;
                    break;
                case "shift":
                    modifiers |= AnnotationNative.ModShift;
                    break;
                case "win":
                case "windows":
                    modifiers |= AnnotationNative.ModWin;
                    break;
                default:
                    return false;
            }
        }
        var keyText = parts[^1];
        Keys key;
        if (keyText.Length == 1 && char.IsDigit(keyText[0]))
        {
            key = (Keys)((int)Keys.D0 + (keyText[0] - '0'));
        }
        else if (!Enum.TryParse(keyText, true, out key))
        {
            return false;
        }
        if (key is Keys.None or Keys.ControlKey or Keys.ShiftKey or Keys.Menu or Keys.LWin or Keys.RWin or Keys.Cancel or Keys.Clear)
        {
            return false;
        }
        vk = (uint)key;
        return vk != 0 && modifiers != 0;
    }

    /// <summary>把热键文本规范化成展示形式（如 "ctrl+alt+s" → "Ctrl+Alt+S"），解析失败返回 null。</summary>
    public static string? Normalize(string? text)
    {
        if (!TryParse(text, out _, out var vk))
        {
            return null;
        }
        var parts = text!.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var list = new List<string>();
        for (var i = 0; i < parts.Length - 1; i++)
        {
            var m = parts[i].ToLowerInvariant();
            list.Add(m switch { "ctrl" or "control" => "Ctrl", "alt" => "Alt", "shift" => "Shift", _ => "Win" });
        }
        list.Add(((Keys)vk).ToString());
        return string.Join("+", list);
    }
}
