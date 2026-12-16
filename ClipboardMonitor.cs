using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace PengchuanTray;

/// <summary>
/// Windows 剪贴板监听（电脑 → 手机自动同步，2026-12-16 新增）。
///
/// 用 Win32 的 AddClipboardFormatListener 挂在隐藏的 NativeWindow 上：
/// 每次系统剪贴板内容变化，Windows 会向该窗口投递 WM_CLIPBOARDUPDATE 消息。
/// 选择消息通知而不是 GetClipboardSequenceNumber 定时轮询，是为了遵守
/// 全局规范 §16「事件驱动，禁止周期性拉起/轮询」——空闲时零 CPU。
///
/// 线程约束：必须在创建托盘 UI 线程（有消息泵）的线程上构造；ClipboardChanged
/// 回调也在该 UI 线程触发，调用方随后自行切到后台线程做 HTTP/中继发送，
/// 绝不能在回调里同步等待网络（否则会卡住消息泵，历史事故已证明）。
/// </summary>
internal sealed class ClipboardMonitor : NativeWindow, IDisposable
{
    /// <summary>Windows 剪贴板内容变化通知消息（WinUser.h WM_CLIPBOARDUPDATE）</summary>
    private const int WmClipboardUpdate = 0x031D;

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);

    /// <summary>剪贴板内容变化（系统或其它程序写入，也包括本进程写入；调用方负责过滤回环）</summary>
    public event Action? ClipboardChanged;

    /// <summary>是否已成功注册剪贴板通知监听</summary>
    public bool IsListening { get; private set; }

    private bool _disposed;

    public ClipboardMonitor()
    {
        // 隐藏窗口只用于接收消息，不显示、不进任务栏
        CreateHandle(new CreateParams
        {
            Caption = "PengchuanTrayClipboardMonitor",
            Style = 0
        });
        IsListening = AddClipboardFormatListener(Handle);
    }

    /// <summary>接收系统广播消息；WM_CLIPBOARDUPDATE 时通知上层</summary>
    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WmClipboardUpdate)
        {
            try
            {
                ClipboardChanged?.Invoke();
            }
            catch
            {
                // 上层回调异常不能打断窗口消息循环，否则整条通知链会静默死掉
            }
        }
        base.WndProc(ref m);
    }

    /// <summary>注销监听并销毁隐藏窗口（退出时调用）</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        if (IsListening)
        {
            try
            {
                RemoveClipboardFormatListener(Handle);
            }
            catch
            {
                // 窗口已销毁时注销失败可忽略
            }
            IsListening = false;
        }
        if (Handle != IntPtr.Zero)
        {
            DestroyHandle();
        }
    }
}
