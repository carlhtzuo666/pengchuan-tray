using System.Diagnostics;

namespace PengchuanTray.LocalSend;

/// <summary>
/// 「发送到附近设备」选择窗口（2026-12-13）。
///
/// 触发方式：资源管理器右键文件 →「用贴传发到附近设备（LocalSend）」，
/// 命令行形如 <c>PengchuanTray.exe --localsend-send "D:\a.txt"</c>。
///
/// 为什么用独立小窗口而不是托盘菜单：
///   右键调用时托盘可能还没启动（或已在跑但不在前台），
///   一个自包含窗口能立刻给出"扫描中 → 设备列表 → 发送结果"的完整反馈。
/// </summary>
internal sealed class LocalSendSendForm : Form
{
    private readonly string[] _paths;
    private readonly ListBox _list = new();
    private readonly Button _refresh = new();
    private readonly Button _send = new();
    private readonly Label _status = new();
    private readonly ProgressBar _bar = new();

    private List<LocalSendPeer> _peers = new();
    private LocalSendSender? _sender;
    private bool _busy;

    public LocalSendSendForm(string[] paths)
    {
        _paths = paths;
        Text = "用贴传发到附近设备（LocalSend）";
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ClientSize = new Size(560, 400);
        Font = new Font("Microsoft YaHei UI", 9F);

        var fileText = paths.Length == 1
            ? Path.GetFileName(paths[0])
            : $"{paths.Length} 个文件";
        var header = new Label
        {
            Text = $"要发送：{fileText}",
            AutoEllipsis = true,
            Location = new Point(16, 14),
            Size = new Size(528, 22),
        };

        var tip = new Label
        {
            Text = "对方装了 LocalSend（手机/平板/电脑）就能收到，同一个 Wi-Fi 下自动发现。",
            ForeColor = Color.FromArgb(110, 110, 110),
            Location = new Point(16, 38),
            Size = new Size(528, 20),
        };

        _list.Location = new Point(16, 64);
        _list.Size = new Size(528, 210);
        _list.IntegralHeight = false;
        _list.DoubleClick += async (_, _) => await SendAsync().ConfigureAwait(false);

        _refresh.Text = "刷新";
        _refresh.Location = new Point(16, 284);
        _refresh.Size = new Size(88, 30);
        _refresh.Click += async (_, _) => await ScanAsync().ConfigureAwait(false);

        _send.Text = "发送";
        _send.Location = new Point(456, 284);
        _send.Size = new Size(88, 30);
        _send.Click += async (_, _) => await SendAsync().ConfigureAwait(false);

        _status.Text = "正在扫描…";
        _status.Location = new Point(112, 290);
        _status.Size = new Size(336, 20);

        _bar.Location = new Point(16, 322);
        _bar.Size = new Size(528, 8);
        _bar.Style = ProgressBarStyle.Marquee;
        _bar.MarqueeAnimationSpeed = 0;

        Controls.AddRange(new Control[] { header, tip, _list, _refresh, _send, _status, _bar });
        // 回车＝发送（常用操作，且便于自动化验证）
        AcceptButton = _send;
        Shown += async (_, _) => await ScanAsync().ConfigureAwait(false);
    }

    private async Task ScanAsync()
    {
        if (_busy)
        {
            return;
        }
        _busy = true;
        SetBusy("正在扫描局域网…");
        try
        {
            _sender ??= new LocalSendSender(_ => { });
            _peers = await _sender.DiscoverAsync().ConfigureAwait(true);
            _list.Items.Clear();
            foreach (var peer in _peers)
            {
                _list.Items.Add(peer.DisplayText);
            }
            if (_peers.Count > 0)
            {
                _list.SelectedIndex = 0;
                SetBusy($"发现 {_peers.Count} 台设备，选择一台后点「发送」");
            }
            else
            {
                SetBusy("没发现设备：确认对方已打开 LocalSend 且在同一 Wi-Fi");
            }
        }
        catch (Exception ex)
        {
            SetBusy($"扫描失败：{ex.GetType().Name}");
        }
        finally
        {
            _busy = false;
        }
    }

    private async Task SendAsync()
    {
        if (_busy)
        {
            return;
        }
        var index = _list.SelectedIndex;
        if (index < 0 || index >= _peers.Count)
        {
            SetBusy("先选一台设备");
            return;
        }

        _busy = true;
        SetBusy("正在发送…");
        try
        {
            _sender ??= new LocalSendSender(_ => { });
            var progress = new Progress<string>(text => _status.Text = text);
            var result = await _sender.SendAsync(_peers[index], _paths, progress).ConfigureAwait(true);
            _bar.Style = ProgressBarStyle.Continuous;
            _bar.Value = 100;
            if (result.Ok)
            {
                MessageBox.Show(this, result.Message, "发送完成",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                Close();
            }
            else
            {
                SetBusy(result.Message);
                MessageBox.Show(this, result.Message, "发送未完成",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
        catch (Exception ex)
        {
            SetBusy($"发送异常：{ex.GetType().Name}");
        }
        finally
        {
            _busy = false;
        }
    }

    private void SetBusy(string text)
    {
        _status.Text = text;
        _bar.Style = _busy ? ProgressBarStyle.Marquee : ProgressBarStyle.Continuous;
        _bar.MarqueeAnimationSpeed = _busy ? 30 : 0;
        _send.Enabled = !_busy;
        _refresh.Enabled = !_busy;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _sender?.Dispose();
        }
        base.Dispose(disposing);
    }
}

/// <summary>命令行入口：<c>--localsend-send &lt;文件…&gt;</c></summary>
internal static class LocalSendSendCommand
{
    public static int Run(string[] paths)
    {
        var files = paths.Where(File.Exists).ToArray();
        if (files.Length == 0)
        {
            MessageBox.Show("没有收到要发送的文件。\n请先选中文件，再用右键菜单「用贴传发到附近设备（LocalSend）」。",
                "贴传", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return 1;
        }

        // WinForms 需要在 STA 线程上跑；Explorer 拉起时不保证 STA
        var result = 1;
        var thread = new Thread(() =>
        {
            Application.EnableVisualStyles();
            using var form = new LocalSendSendForm(files);
            Application.Run(form);
            result = 0;
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        Debug.WriteLine($"localsend-send 结束：{files.Length} 个文件");
        return result;
    }
}
