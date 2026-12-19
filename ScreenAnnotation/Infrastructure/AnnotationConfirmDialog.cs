using System.Drawing;
using System.Windows.Forms;

namespace PengchuanTray.ScreenAnnotation.Infrastructure;

/// <summary>
/// 批注素材确认框（UI 规范 v1 §⑥）：标题/正文/确认文案与规范逐字一致；
/// 确认按钮红色文字（删除/清空类操作），取消为普通按钮。只做一次询问，不保存状态。
/// </summary>
internal sealed class AnnotationConfirmDialog : Form
{
    private readonly Font _font = new("Microsoft YaHei UI", 9.5f);
    private readonly Font _fontTitle = new("Microsoft YaHei UI", 10.5f, FontStyle.Bold);

    private AnnotationConfirmDialog(string title, string body, string confirmText, string cancelText, bool danger)
    {
        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterScreen;
        Text = title;
        BackColor = Color.White;
        ClientSize = new Size(420, 176);
        KeyPreview = true;

        var titleLabel = new Label
        {
            Text = title,
            Font = _fontTitle,
            ForeColor = Color.FromArgb(30, 36, 44),
            AutoSize = true,
            Location = new Point(20, 16)
        };
        Controls.Add(titleLabel);
        var bodyLabel = new Label
        {
            Text = body,
            Font = _font,
            ForeColor = Color.FromArgb(60, 70, 84),
            AutoSize = false,
            Location = new Point(20, 52),
            Size = new Size(380, 68)
        };
        Controls.Add(bodyLabel);

        var confirm = new Button
        {
            Text = confirmText,
            Font = _font,
            Location = new Point(208, 130),
            Size = new Size(96, 32),
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.White,
            ForeColor = danger ? AnnotationTheme.Red : AnnotationTheme.Green,
            DialogResult = DialogResult.OK
        };
        confirm.FlatAppearance.BorderColor = Color.FromArgb(208, 216, 226);
        Controls.Add(confirm);
        var cancel = new Button
        {
            Text = cancelText,
            Font = _font,
            Location = new Point(312, 130),
            Size = new Size(88, 32),
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.White,
            ForeColor = Color.FromArgb(60, 70, 84),
            DialogResult = DialogResult.Cancel
        };
        cancel.FlatAppearance.BorderColor = Color.FromArgb(208, 216, 226);
        Controls.Add(cancel);
        AcceptButton = confirm;
        CancelButton = cancel;
    }

    /// <summary>弹出确认框；用户点确认返回 true，取消/Esc/关闭返回 false。</summary>
    public static bool Ask(IWin32Window? owner, string title, string body, string confirmText, bool danger = true)
    {
        using var dialog = new AnnotationConfirmDialog(title, body, confirmText, "取消", danger) { TopMost = true };
        return (owner is null ? dialog.ShowDialog() : dialog.ShowDialog(owner)) == DialogResult.OK;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _font.Dispose();
            _fontTitle.Dispose();
        }
        base.Dispose(disposing);
    }
}
