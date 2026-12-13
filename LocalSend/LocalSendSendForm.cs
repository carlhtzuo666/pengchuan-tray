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
    private readonly TextBox _pin = new();
    private readonly Label _pinLabel = new();

    private List<LocalSendPeer> _peers = new();
    private LocalSendSender? _sender;
    private bool _busy;

    private readonly List<string> _favorites;
    private readonly Action<List<string>> _saveFavorites;
    private readonly Button _favorite = new();
    private readonly Button _manual = new();

    private readonly LocalSendCertificate? _identity;

    public LocalSendSendForm(string[] paths, List<string> favorites, Action<List<string>> saveFavorites,
        LocalSendCertificate? identity = null)
    {
        _paths = paths;
        _favorites = favorites;
        _saveFavorites = saveFavorites;
        _identity = identity;
        Text = "用贴传发到附近设备（LocalSend）";
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ClientSize = new Size(560, 372);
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

        _pinLabel.Text = "对方 PIN（对方开了 PIN 保护时填）";
        _pinLabel.ForeColor = Color.FromArgb(110, 110, 110);
        _pinLabel.Location = new Point(16, 282);
        _pinLabel.Size = new Size(220, 20);

        _pin.Location = new Point(240, 279);
        _pin.Size = new Size(120, 26);
        _pin.MaxLength = 8;

        _list.Location = new Point(16, 64);
        _list.Size = new Size(528, 210);
        _list.IntegralHeight = false;
        _list.DoubleClick += async (_, _) => await SendAsync().ConfigureAwait(false);

        _refresh.Text = "刷新";
        _refresh.Location = new Point(16, 312);
        _refresh.Size = new Size(88, 30);
        _refresh.Click += async (_, _) => await ScanAsync().ConfigureAwait(false);

        _favorite.Text = "收藏";
        _favorite.Location = new Point(112, 312);
        _favorite.Size = new Size(70, 30);
        _favorite.Click += (_, _) => AddFavorite().GetAwaiter().GetResult();

        _manual.Text = "手动 IP";
        _manual.Location = new Point(190, 312);
        _manual.Size = new Size(80, 30);
        _manual.Click += (_, _) => AddManualAsync().GetAwaiter().GetResult();

        _send.Text = "发送";
        _send.Location = new Point(456, 312);
        _send.Size = new Size(88, 30);
        _send.Click += async (_, _) => await SendAsync().ConfigureAwait(false);

        _status.Text = "正在扫描…";
        _status.Location = new Point(112, 318);
        _status.Size = new Size(336, 20);

        _bar.Location = new Point(16, 350);
        _bar.Size = new Size(528, 8);
        _bar.Style = ProgressBarStyle.Marquee;
        _bar.MarqueeAnimationSpeed = 0;

        Controls.AddRange(new Control[] { header, tip, _list, _pinLabel, _pin, _refresh, _favorite, _manual, _send, _status, _bar });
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
            _sender ??= new LocalSendSender(_ => { }, _identity);
            _peers = await _sender.DiscoverAsync().ConfigureAwait(true);
            MergeFavorites();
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

    /// <summary>把设置里的收藏设备补进列表（即使当前扫描不到）。</summary>
    private void MergeFavorites()
    {
        foreach (var entry in _favorites)
        {
            var parts = entry.Split('|');
            if (parts.Length < 2)
            {
                continue;
            }
            var alias = parts[0];
            var ip = parts[1];
            var port = parts.Length > 2 && int.TryParse(parts[2], out var p) ? p : LocalSendProtocol.DefaultPort;
            if (_peers.Any(x => x.Address == ip && x.Port == port))
            {
                continue;
            }
            _peers.Add(new LocalSendPeer
            {
                Address = ip,
                Port = port,
                Alias = alias,
                DeviceType = "收藏",
                Fingerprint = $"fav-{ip}-{port}",
            });
        }
    }

    /// <summary>把当前选中设备加入收藏。</summary>
    private async Task AddFavorite()
    {
        var index = _list.SelectedIndex;
        if (index < 0 || index >= _peers.Count)
        {
            SetBusy("先选一台设备再收藏");
            return;
        }
        var peer = _peers[index];
        var entry = $"{peer.Alias}|{peer.Address}|{peer.Port}";
        if (!_favorites.Contains(entry))
        {
            _favorites.Add(entry);
            _saveFavorites(_favorites);
            SetBusy($"已收藏：{peer.Alias}（{peer.Address}:{peer.Port}）");
        }
        else
        {
            SetBusy("该设备已在收藏里");
        }
        await Task.CompletedTask;
    }

    /// <summary>手动输入 IP（扫描不到设备时的兜底）。</summary>
    private async Task AddManualAsync()
    {
        using var dialog = new Form
        {
            Text = "手动添加设备 IP",
            ClientSize = new Size(360, 130),
            FormBorderStyle = FormBorderStyle.FixedDialog,
            StartPosition = FormStartPosition.CenterParent,
            MaximizeBox = false,
            MinimizeBox = false,
            Font = Font,
        };
        var label = new Label { Text = "设备 IP（可选 :端口，默认 53317）", Location = new Point(16, 14), Size = new Size(320, 20) };
        var box = new TextBox { Location = new Point(16, 40), Size = new Size(320, 26) };
        var ok = new Button { Text = "确定", DialogResult = DialogResult.OK, Location = new Point(160, 80), Size = new Size(88, 30) };
        var cancel = new Button { Text = "取消", DialogResult = DialogResult.Cancel, Location = new Point(256, 80), Size = new Size(80, 30) };
        dialog.Controls.AddRange(new Control[] { label, box, ok, cancel });
        dialog.AcceptButton = ok;
        dialog.CancelButton = cancel;
        if (dialog.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }
        var text = box.Text.Trim().Replace('：', ':').Trim(); // 中文输入法常打成全角冒号
        if (text.Length == 0)
        {
            return;
        }
        var parts = text.Split(':');
        if (!System.Net.IPAddress.TryParse(parts[0].Trim(), out var parsed) ||
            parsed.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
        {
            MessageBox.Show(this, "IP 格式不正确，请输入 IPv4 地址，例如 192.168.1.8 或 192.168.1.8:53317",
                "贴传", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        var ip = parts[0].Trim();
        var port = LocalSendProtocol.DefaultPort;
        if (parts.Length > 1)
        {
            if (!int.TryParse(parts[1].Trim(), out var p) || p < 1 || p > 65535)
            {
                MessageBox.Show(this, "端口需为 1-65535 的数字，或留空使用默认 53317",
                    "贴传", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            port = p;
        }
        _peers.Add(new LocalSendPeer
        {
            Address = ip,
            Port = port,
            Alias = ip,
            DeviceType = "手动",
            Fingerprint = $"manual-{ip}-{port}",
        });
        _list.Items.Add($"{ip}  ·  手动  ·  {ip}:{port}");
        _list.SelectedIndex = _list.Items.Count - 1;
        SetBusy($"已添加 {ip}:{port}，可点「发送」");
        await Task.CompletedTask;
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
            _sender ??= new LocalSendSender(_ => { }, _identity);
            var progress = new Progress<string>(text => _status.Text = text);
            var result = await _sender.SendAsync(_peers[index], _paths, progress, _pin.Text.Trim())
                .ConfigureAwait(true);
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
        // 收藏列表从设置读取；保存时写回同一个设置对象（Load/Save 都在 AppSettings 内）
        var settings = AppSettings.Load();

        // 身份证书：与托盘接收端同一张（同一目录同一文件）。
        // 官方 LocalSend 1.19+ 强制 mTLS，没有它连不上官方设备。
        LocalSendCertificate? identity = null;
        try
        {
            identity = new LocalSendCertificate(settings.ResolvedLocalSendSaveDir, _ => { });
        }
        catch
        {
            // 证书生成失败时不阻断窗口：仍可给贴传自有接收端发文件
        }
        var thread = new Thread(() =>
        {
            Application.EnableVisualStyles();
            using var form = new LocalSendSendForm(files, settings.LocalSendFavorites, list =>
            {
                settings.LocalSendFavorites = list;
                settings.Save();
            }, identity);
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
