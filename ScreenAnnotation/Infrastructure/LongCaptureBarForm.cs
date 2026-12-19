using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace PengchuanTray.ScreenAnnotation.Infrastructure;

/// <summary>
/// 长截图控制条（UI 规范 v1 §② 长截图 · 实验）：贴选区下方居中 12px、随选区宽度；
/// 不抢前台焦点（WS_EX_NOACTIVATE），这样用户能直接在被截的窗口里滚动页面。
/// 状态文字由宿主在拼接后通过 SetStatus 更新。
/// </summary>
internal sealed class LongCaptureBarForm : Form
{
    public const int BarWidth = 320;
    public const int BarHeight = 40;
    private const int BtnW = 56;
    private const int BtnH = 28;
    private const int BtnGap = 6;
    private const int Margin = 8;

    private readonly Font _font;
    private readonly RectangleF _cancelRect;
    private readonly RectangleF _doneRect;
    private readonly Action _onDone;
    private readonly Action _onCancel;
    private string _status = "请滚动页面开始长截图";
    private bool _busy;
    private bool _disposed;

    public LongCaptureBarForm(Rectangle anchor, Rectangle virtualBounds, Action onDone, Action onCancel)
    {
        _onDone = onDone;
        _onCancel = onCancel;
        _font = AnnotationTheme.PixelFont(AnnotationTheme.FontUi, 12f);
        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        BackColor = AnnotationTheme.PanelDark;
        Text = "长截图";
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.Opaque, true);

        var w = BarWidth;
        var h = BarHeight;
        var x = Math.Clamp(anchor.X + (anchor.Width - w) / 2, virtualBounds.Left + Margin, Math.Max(virtualBounds.Left + Margin, virtualBounds.Right - Margin - w));
        var y = anchor.Bottom + 12;
        if (y + h > virtualBounds.Bottom - Margin)
        {
            y = anchor.Top - 12 - h; // 下方放不下 → 选区上方
        }
        if (y < virtualBounds.Top + Margin)
        {
            y = anchor.Top + 8; // 上下都放不下 → 贴选区顶部
        }
        Bounds = new Rectangle(x, y, w, h);
        _cancelRect = new RectangleF(w - Margin - BtnW - BtnGap - BtnW, (h - BtnH) / 2f, BtnW, BtnH);
        _doneRect = new RectangleF(w - Margin - BtnW, (h - BtnH) / 2f, BtnW, BtnH);
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x08000000 | 0x00000080; // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW
            return cp;
        }
    }

    /// <summary>更新状态文字（拼接中/已拼接帧数）。</summary>
    public void SetStatus(string text, bool busy = false)
    {
        if (_disposed)
        {
            return;
        }
        _status = text;
        _busy = busy;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
        AnnotationTheme.FillRound(g, new RectangleF(0, 0, ClientSize.Width, ClientSize.Height), 8f, AnnotationTheme.PanelDark92);
        using (var border = new Pen(Color.FromArgb(70, 130, 200, 255), 1f))
        {
            using var path = AnnotationTheme.RoundPath(new RectangleF(0.5f, 0.5f, ClientSize.Width - 1f, ClientSize.Height - 1f), 8f);
            g.DrawPath(border, path);
        }
        var textRect = new RectangleF(12f, 0, _cancelRect.X - 16f, ClientSize.Height);
        AnnotationTheme.DrawTextLeft(g, _status, _font, _busy ? AnnotationTheme.Yellow : Color.White, textRect);
        AnnotationTheme.DrawRound(g, _cancelRect, 6f, Color.FromArgb(120, 132, 146), 1f);
        AnnotationTheme.DrawTextCentered(g, "取消", _font, Color.FromArgb(220, 230, 240), _cancelRect);
        AnnotationTheme.DrawCapsule(g, _doneRect, true, "完成", _font);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left)
        {
            return;
        }
        if (_doneRect.Contains(e.Location))
        {
            _onDone();
        }
        else if (_cancelRect.Contains(e.Location))
        {
            _onCancel();
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        Cursor = _doneRect.Contains(e.Location) || _cancelRect.Contains(e.Location) ? Cursors.Hand : Cursors.Default;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            _font.Dispose();
        }
        base.Dispose(disposing);
    }
}
