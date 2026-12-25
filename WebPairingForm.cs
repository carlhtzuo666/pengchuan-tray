using System.Drawing;
using System.Windows.Forms;
using QRCoder;

namespace PengchuanTray;

/// <summary>
/// FR-59 第二批（2026-12-25）：托盘「手机网页遥控」配对弹窗。
/// 逐字文案与最小布局取自 UI 规范 v1 §11；每次打开/刷新由服务生成新 6 位码并只把
/// 房间号与码放二维码 URL fragment；关窗即由托盘回调作废未使用 pending，已建会话不受影响。
/// </summary>
internal sealed class WebPairingForm : Form
{
    private const string DialogTitle = "手机网页遥控";
    private const string HintText = "用手机浏览器打开网页，输入配对码连接；配对码 5 分钟内有效";
    private const string FooterText = "连接后手机可通过网页向本电脑发送文字、快捷键和文件";
    private const string RefreshText = "刷新配对码";

    private readonly Func<string> _refreshCode;
    private readonly string _siteBase;
    private readonly string _room;
    private readonly Panel _qrPanel;
    private readonly PictureBox _qrBox;
    private readonly TextBox _codeBox;
    private readonly Label _hintLabel;
    private readonly Button _refreshButton;
    private readonly Label _titleLabel;
    private readonly Label _footerLabel;
    private readonly Font _titleFont = new("Segoe UI", 20F, FontStyle.Bold);
    private readonly Font _codeFont = new("Consolas", 31F, FontStyle.Bold);
    private readonly Font _hintFont = new("Noto Sans SC", 10.5F);
    private readonly Font _buttonFont = new("Noto Sans SC", 11F);
    private readonly Font _footerFont = new("Noto Sans SC", 9F);
    private Image? _qrImage;

    internal string CurrentCode { get; private set; } = string.Empty;

    internal WebPairingForm(Func<string> refreshCode, string siteBase, string room)
    {
        _refreshCode = refreshCode ?? throw new ArgumentNullException(nameof(refreshCode));
        _siteBase = siteBase ?? string.Empty;
        _room = room ?? string.Empty;

        Text = DialogTitle;
        Font = _hintFont;
        BackColor = Color.White;
        ForeColor = Color.FromArgb(17, 24, 39);
        ClientSize = new Size(480, 632);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96F, 96F);

        _titleLabel = new Label
        {
            Text = DialogTitle,
            Font = _titleFont,
            ForeColor = Color.FromArgb(17, 24, 39),
            Location = new Point(32, 22),
            Size = new Size(416, 40),
            TextAlign = ContentAlignment.MiddleCenter
        };

        _qrPanel = new Panel
        {
            Location = new Point(70, 72),
            Size = new Size(340, 340),
            BackColor = Color.White,
            BorderStyle = BorderStyle.FixedSingle
        };
        _qrBox = new PictureBox
        {
            Location = new Point(11, 11),
            Size = new Size(316, 316),
            BackColor = Color.White,
            SizeMode = PictureBoxSizeMode.Zoom,
            TabStop = false
        };
        _qrPanel.Controls.Add(_qrBox);

        // 只读文本框让配对码可被选中/复制，不参与 Tab 焦点顺序；6 位码等宽大字居中。
        _codeBox = new TextBox
        {
            Location = new Point(84, 420),
            Size = new Size(312, 58),
            Font = _codeFont,
            ForeColor = Color.FromArgb(17, 24, 39),
            BackColor = Color.White,
            BorderStyle = BorderStyle.None,
            TextAlign = HorizontalAlignment.Center,
            ReadOnly = true,
            TabStop = false,
            MaxLength = 8,
            AccessibleName = "6 位配对码"
        };

        _hintLabel = new Label
        {
            Text = HintText,
            Font = _hintFont,
            ForeColor = Color.FromArgb(107, 114, 128),
            Location = new Point(36, 484),
            Size = new Size(408, 44),
            TextAlign = ContentAlignment.MiddleCenter
        };

        _refreshButton = new Button
        {
            Text = RefreshText,
            Font = _buttonFont,
            Location = new Point(145, 538),
            Size = new Size(190, 40),
            BackColor = Color.FromArgb(243, 244, 246),
            ForeColor = Color.FromArgb(17, 24, 39),
            FlatStyle = FlatStyle.Standard,
            UseVisualStyleBackColor = false,
            TabIndex = 0
        };
        _refreshButton.Click += (_, _) => RefreshPairing();

        _footerLabel = new Label
        {
            Text = FooterText,
            Font = _footerFont,
            ForeColor = Color.FromArgb(156, 163, 175),
            Location = new Point(36, 590),
            Size = new Size(408, 24),
            TextAlign = ContentAlignment.MiddleCenter
        };

        Controls.AddRange(new Control[]
        {
            _titleLabel, _qrPanel, _codeBox, _hintLabel, _refreshButton, _footerLabel
        });

        Shown += (_, _) =>
        {
            _codeBox.Focus();
            _codeBox.SelectAll();
        };

        RefreshPairing();
    }

    /// <summary>刷新配对码：先作废旧码再生成新码，二维码与大字码同源更新。</summary>
    internal void RefreshPairing()
    {
        string code;
        try
        {
            code = _refreshCode();
        }
        catch
        {
            // 不把异常详情（可能含内部状态）展示到窗口；用户可点刷新重试。
            CurrentCode = string.Empty;
            _codeBox.Text = "------";
            _hintLabel.Text = "刷新失败，请点「刷新配对码」重试";
            return;
        }
        CurrentCode = code;
        _codeBox.Text = code;
        _hintLabel.Text = HintText;
        _codeBox.SelectAll();
        TryUpdateQr(code);
    }

    private void TryUpdateQr(string code)
    {
        try
        {
            var url = WebRemoteService.BuildPairingUrl(_siteBase, _room, code);
            using var generator = new QRCodeGenerator();
            using var data = generator.CreateQrCode(url, QRCodeGenerator.ECCLevel.M);
            var png = new PngByteQRCode(data);
            var bytes = png.GetGraphic(12);
            using var ms = new MemoryStream(bytes);
            var next = new Bitmap(ms);
            var old = _qrImage;
            _qrImage = next;
            _qrBox.Image = next;
            old?.Dispose();
        }
        catch
        {
            var old = _qrImage;
            _qrImage = null;
            _qrBox.Image = null;
            old?.Dispose();
            _qrBox.BackColor = Color.FromArgb(249, 250, 251);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _qrImage?.Dispose();
            _qrImage = null;
            _titleFont.Dispose();
            _codeFont.Dispose();
            _hintFont.Dispose();
            _buttonFont.Dispose();
            _footerFont.Dispose();
        }
        base.Dispose(disposing);
    }
}
