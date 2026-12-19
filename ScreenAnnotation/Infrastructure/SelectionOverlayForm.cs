using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace PengchuanTray.ScreenAnnotation.Infrastructure;

/// <summary>框选结果。</summary>
internal enum SelectionOutcome
{
    Cancel,
    Region,
    FullScreen
}

/// <summary>
/// 框选覆盖层（UI 规范 v1 §②）：覆盖整个虚拟屏、无边框、TopMost、不进任务栏；
/// 显示冻结的全屏截图，左键拖出选区，松开后可拖边框/角手柄调整、拖内部移动；
/// Enter 或双击 = 全屏，Esc = 取消不落盘。坐标一律是物理像素（虚拟屏坐标系）。
/// 只在批注线程上创建与显示。
/// </summary>
internal sealed class SelectionOverlayForm : Form
{
    private const int HandleSize = 8;
    private const int EdgeGrip = 6;
    private const int MinSelectSize = 8;
    private const int HintFontPx = 13;      // ≈9.5pt
    private const int SizeFontPx = 12;      // ≈9pt
    private const int HintHeight = 30;

    private enum DragMode { None, New, Move, N, S, E, W, NW, NE, SW, SE }

    private readonly Bitmap _shot;
    private readonly Rectangle _virtualBounds;
    private readonly bool _scrollMode;
    private readonly Font _hintFont;
    private readonly Font _sizeFont;

    private Rectangle _sel;
    private bool _hasSelection;
    private bool _dragging;
    private DragMode _mode = DragMode.None;
    private Point _dragOrigin;
    private Rectangle _dragBase;
    private Point _mousePos;

    public SelectionOverlayForm(Bitmap shot, Rectangle virtualBounds, bool scrollMode)
    {
        _shot = shot;
        _virtualBounds = virtualBounds;
        _scrollMode = scrollMode;
        _hintFont = AnnotationTheme.PixelFont(AnnotationTheme.FontUi, HintFontPx);
        _sizeFont = AnnotationTheme.PixelFont(AnnotationTheme.FontUi, SizeFontPx);

        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        Bounds = virtualBounds;
        TopMost = true;
        ShowInTaskbar = false;
        KeyPreview = true;
        DoubleBuffered = true;
        BackColor = Color.Black;
        Text = scrollMode ? "屏幕批注 - 长截图选区" : "屏幕批注 - 框选";
        Cursor = Cursors.Cross;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.Opaque, true);
    }

    /// <summary>确认后的选区（屏幕物理坐标）；取消时为空。</summary>
    public Rectangle SelectedRect { get; private set; }

    public SelectionOutcome Outcome { get; private set; } = SelectionOutcome.Cancel;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x00000080; // WS_EX_TOOLWINDOW：不出现在 Alt+Tab
            return cp;
        }
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        Activate();
        Focus();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _hintFont.Dispose();
            _sizeFont.Dispose();
        }
        base.Dispose(disposing);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        var w = ClientSize.Width;
        var h = ClientSize.Height;
        g.DrawImageUnscaled(_shot, 0, 0);

        // 遮罩：选区外（没有选区时整屏）
        using (var dim = new SolidBrush(AnnotationTheme.DimOverlay))
        {
            if (_hasSelection)
            {
                g.FillRectangle(dim, 0, 0, w, _sel.Top);
                g.FillRectangle(dim, 0, _sel.Bottom, w, h - _sel.Bottom);
                g.FillRectangle(dim, 0, _sel.Top, _sel.Left, _sel.Height);
                g.FillRectangle(dim, _sel.Right, _sel.Top, w - _sel.Right, _sel.Height);
            }
            else
            {
                g.FillRectangle(dim, 0, 0, w, h);
            }
        }

        // 十字参考线（1px 白 50%，框选开始后消失）
        if (!_hasSelection && !_dragging)
        {
            using var cross = new Pen(AnnotationTheme.Crosshair, 1f);
            g.DrawLine(cross, _mousePos.X, 0, _mousePos.X, h);
            g.DrawLine(cross, 0, _mousePos.Y, w, _mousePos.Y);
        }

        if (_hasSelection && _sel.Width > 0 && _sel.Height > 0)
        {
            using (var border = new Pen(AnnotationTheme.Green, 2f))
            {
                g.DrawRectangle(border, _sel.X, _sel.Y, _sel.Width, _sel.Height);
            }
            using (var white = new SolidBrush(Color.White))
            {
                foreach (var corner in new[]
                         {
                             new Point(_sel.Left, _sel.Top), new Point(_sel.Right, _sel.Top),
                             new Point(_sel.Left, _sel.Bottom), new Point(_sel.Right, _sel.Bottom)
                         })
                {
                    g.FillRectangle(white, corner.X - HandleSize / 2, corner.Y - HandleSize / 2, HandleSize, HandleSize);
                }
            }
            DrawSizeHint(g, w, h);
        }

        DrawHintBar(g, w);
    }

    /// <summary>尺寸提示「W×H px」：白字 9f、黑底 60%、圆角 4；优先在选区右下角外侧 8px，放不下放内侧。</summary>
    private void DrawSizeHint(Graphics g, int w, int h)
    {
        var text = $"{_sel.Width}×{_sel.Height} px";
        var size = g.MeasureString(text, _sizeFont);
        var bw = (int)Math.Ceiling(size.Width) + 12;
        var bh = (int)Math.Ceiling(size.Height) + 6;
        var x = _sel.Right + 8;
        var y = _sel.Bottom + 8;
        if (x + bw > w - 4)
        {
            x = _sel.Right - bw - 8; // 放不下 → 选区内侧
        }
        if (y + bh > h - 4)
        {
            y = _sel.Bottom - bh - 8;
        }
        x = Math.Clamp(x, 4, Math.Max(4, w - bw - 4));
        y = Math.Clamp(y, 4, Math.Max(4, h - bh - 4));
        AnnotationTheme.FillRound(g, new RectangleF(x, y, bw, bh), 4f, Color.FromArgb(153, 0, 0, 0));
        AnnotationTheme.DrawTextCentered(g, text, _sizeFont, Color.White, new RectangleF(x, y, bw, bh));
    }

    /// <summary>顶部提示条：居中、黑底 70%、圆角 6、白字 9.5f。</summary>
    private void DrawHintBar(Graphics g, int w)
    {
        var text = _dragging
            ? "松开完成框选 · Esc=取消"
            : _hasSelection
                ? "拖动边框/内部调整 · 双击选区确认 · Enter=全屏 · Esc=取消"
                : "拖动框选区域 · Enter=全屏 · Esc=取消";
        var size = g.MeasureString(text, _hintFont);
        var bw = (int)Math.Ceiling(size.Width) + 28;
        var x = Math.Max(8, (w - bw) / 2);
        var rect = new RectangleF(x, 24, bw, HintHeight);
        AnnotationTheme.FillRound(g, rect, 6f, Color.FromArgb(178, 0, 0, 0));
        AnnotationTheme.DrawTextCentered(g, text, _hintFont, Color.White, rect);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button == MouseButtons.Right)
        {
            if (_hasSelection && _sel.Contains(e.Location))
            {
                ConfirmRegion();
            }
            return;
        }
        if (e.Button != MouseButtons.Left)
        {
            return;
        }
        var hit = HitTest(e.Location);
        if (_hasSelection && hit != DragMode.None)
        {
            _mode = hit;
            _dragBase = _sel;
            _dragOrigin = e.Location;
            _dragging = true;
            Capture = true;
        }
        else
        {
            _mode = DragMode.New;
            _dragOrigin = e.Location;
            _dragging = true;
            _hasSelection = false;
            _sel = Rectangle.Empty;
            Capture = true;
        }
        Invalidate();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        _mousePos = e.Location;
        if (_dragging)
        {
            UpdateDrag(e.Location);
            _hasSelection = _sel.Width >= 2 && _sel.Height >= 2;
        }
        else
        {
            Cursor = CursorFor(HitTest(e.Location));
        }
        Invalidate();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button != MouseButtons.Left || !_dragging)
        {
            return;
        }
        _dragging = false;
        Capture = false;
        var wasNew = _mode == DragMode.New;
        _mode = DragMode.None;
        if (wasNew && (_sel.Width < MinSelectSize || _sel.Height < MinSelectSize))
        {
            // 太小的拖动视为误触，回到无选区状态
            _hasSelection = false;
            _sel = Rectangle.Empty;
        }
        else if (_hasSelection)
        {
            _sel = Normalize(_sel);
        }
        Invalidate();
    }

    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        base.OnMouseDoubleClick(e);
        if (e.Button != MouseButtons.Left)
        {
            return;
        }
        if (_hasSelection && _sel.Contains(e.Location))
        {
            ConfirmRegion();
        }
        else
        {
            ConfirmFullScreen();
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode == Keys.Escape)
        {
            CancelSelection();
        }
        else if (e.KeyCode == Keys.Enter)
        {
            ConfirmFullScreen();
        }
    }

    private void UpdateDrag(Point p)
    {
        var cw = ClientSize.Width;
        var ch = ClientSize.Height;
        var cx = Math.Clamp(p.X, 0, cw);
        var cy = Math.Clamp(p.Y, 0, ch);
        if (_mode == DragMode.New)
        {
            var ox = Math.Clamp(_dragOrigin.X, 0, cw);
            var oy = Math.Clamp(_dragOrigin.Y, 0, ch);
            _sel = new Rectangle(Math.Min(ox, cx), Math.Min(oy, cy), Math.Abs(cx - ox), Math.Abs(cy - oy));
            return;
        }
        if (_mode == DragMode.Move)
        {
            var dx = Math.Clamp(cx - _dragOrigin.X, -_dragBase.Left, cw - _dragBase.Right);
            var dy = Math.Clamp(cy - _dragOrigin.Y, -_dragBase.Top, ch - _dragBase.Bottom);
            _sel = new Rectangle(_dragBase.X + dx, _dragBase.Y + dy, _dragBase.Width, _dragBase.Height);
            return;
        }
        int l = _dragBase.Left, t = _dragBase.Top, r = _dragBase.Right, b = _dragBase.Bottom;
        var left = _mode is DragMode.W or DragMode.NW or DragMode.SW;
        var right = _mode is DragMode.E or DragMode.NE or DragMode.SE;
        var top = _mode is DragMode.N or DragMode.NW or DragMode.NE;
        var bottom = _mode is DragMode.S or DragMode.SW or DragMode.SE;
        if (left)
        {
            l = Math.Min(cx, r - MinSelectSize);
        }
        if (right)
        {
            r = Math.Max(cx, l + MinSelectSize);
        }
        if (top)
        {
            t = Math.Min(cy, b - MinSelectSize);
        }
        if (bottom)
        {
            b = Math.Max(cy, t + MinSelectSize);
        }
        _sel = Rectangle.FromLTRB(l, t, r, b);
    }

    private DragMode HitTest(Point p)
    {
        if (!_hasSelection)
        {
            return DragMode.None;
        }
        var r = _sel;
        var nearX = p.X >= r.Left - EdgeGrip && p.X <= r.Right + EdgeGrip;
        var nearY = p.Y >= r.Top - EdgeGrip && p.Y <= r.Bottom + EdgeGrip;
        if (!nearX || !nearY)
        {
            return DragMode.None;
        }
        var onLeft = Math.Abs(p.X - r.Left) <= EdgeGrip;
        var onRight = Math.Abs(p.X - r.Right) <= EdgeGrip;
        var onTop = Math.Abs(p.Y - r.Top) <= EdgeGrip;
        var onBottom = Math.Abs(p.Y - r.Bottom) <= EdgeGrip;
        if (onLeft && onTop) return DragMode.NW;
        if (onRight && onTop) return DragMode.NE;
        if (onLeft && onBottom) return DragMode.SW;
        if (onRight && onBottom) return DragMode.SE;
        if (onLeft) return DragMode.W;
        if (onRight) return DragMode.E;
        if (onTop) return DragMode.N;
        if (onBottom) return DragMode.S;
        return r.Contains(p) ? DragMode.Move : DragMode.None;
    }

    private static Cursor CursorFor(DragMode mode) => mode switch
    {
        DragMode.NW or DragMode.SE => Cursors.SizeNWSE,
        DragMode.NE or DragMode.SW => Cursors.SizeNESW,
        DragMode.N or DragMode.S => Cursors.SizeNS,
        DragMode.E or DragMode.W => Cursors.SizeWE,
        DragMode.Move => Cursors.SizeAll,
        _ => Cursors.Cross
    };

    private static Rectangle Normalize(Rectangle r) => Rectangle.FromLTRB(
        Math.Min(r.Left, r.Right), Math.Min(r.Top, r.Bottom), Math.Max(r.Left, r.Right), Math.Max(r.Top, r.Bottom));

    private void ConfirmRegion()
    {
        if (!_hasSelection || _sel.Width < MinSelectSize || _sel.Height < MinSelectSize)
        {
            return;
        }
        SelectedRect = new Rectangle(_virtualBounds.X + _sel.X, _virtualBounds.Y + _sel.Y, _sel.Width, _sel.Height);
        Outcome = SelectionOutcome.Region;
        DialogResult = DialogResult.OK;
        Close();
    }

    private void ConfirmFullScreen()
    {
        SelectedRect = _virtualBounds;
        Outcome = SelectionOutcome.FullScreen;
        DialogResult = DialogResult.OK;
        Close();
    }

    private void CancelSelection()
    {
        Outcome = SelectionOutcome.Cancel;
        DialogResult = DialogResult.Cancel;
        Close();
    }
}
