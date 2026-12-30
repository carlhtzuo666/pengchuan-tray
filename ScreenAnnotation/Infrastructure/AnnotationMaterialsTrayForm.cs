using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using PengchuanTray.ScreenAnnotation.Domain;

namespace PengchuanTray.ScreenAnnotation.Infrastructure;

/// <summary>
/// 批注素材浮动托盘（UI 规范 v1 §⑥）：收起态 260×48（左下「批注素材 N」+ 最近 2 张缩略图 48×32 + 加号 + 展开箭头），
/// 展开态 320×360（标题/加号/固定/收起 + 页码与翻页 24×24 + 两列 120×75 缩略图（下方标注「标记 N」）+ 底部
/// 复制图片/复制说明/打包 zip）。可拖动整窗、可固定置顶、可右键（预览／复制图片／复制说明／通过贴传发到手机／
/// 上传到云端／删除该张／清空全部），缩略图按住拖出即 DoDragDrop(FileDrop) 到资源管理器或聊天窗。
/// 本窗体在托盘 UI 线程创建，尺寸常量即逻辑像素（主进程 DPI 无关模式由系统缩放）；删除/清空后通过回调通知宿主刷新其它窗口。
/// R6 二期批次1：发手机/上传云端只通过注入回调触发，发送逻辑在独立 AnnotationShare 模块，不写进 ScreenAnnotation 核心。
/// </summary>
internal sealed class AnnotationMaterialsTrayForm : Form
{
    private const int CollapsedW = 260;
    private const int CollapsedH = 48;
    private const int ExpandedW = 320;
    private const int ExpandedH = 360;
    private const int PageSize = 4;
    private const int EdgeMargin = 16;
    private const int DragThresholdSq = 6 * 6;

    private readonly AnnotationStore _store;
    private readonly Action<AnnotationDocument?> _openList;
    private readonly Action<string, string>? _notify;
    private readonly Action<string>? _log;
    private readonly Action? _onChanged;
    private readonly Action<AnnotationDocument>? _sendToPhone;
    private readonly Action<AnnotationDocument>? _uploadToCloud;
    private readonly Func<bool>? _isPhoneConnected;

    private readonly Font _font = AnnotationTheme.PixelFont(AnnotationTheme.FontUi, 12f);
    private readonly Font _fontSmall = AnnotationTheme.PixelFont(AnnotationTheme.FontUi, 11f);
    private readonly Font _fontBold = AnnotationTheme.PixelFont(AnnotationTheme.FontUi, 12f, FontStyle.Bold);

    private readonly List<AnnotationDocument> _docs = new();
    private readonly List<(int Index, RectangleF Rect)> _thumbRects = new();
    private RectangleF _toggleRect;
    private RectangleF _plusRect;
    private RectangleF _pinRect;
    private RectangleF _prevRect;
    private RectangleF _pageRect;
    private RectangleF _nextRect;
    private RectangleF _copyImgRect;
    private RectangleF _copyNoteRect;
    private RectangleF _zipRect;

    private bool _expanded;
    private bool _pinned = true;
    private bool _showWithoutActivation;
    private int _page;
    private int _selected;

    /// <summary>保存后自动弹出时不抢前台焦点（手动打开仍正常激活）。</summary>
    protected override bool ShowWithoutActivation => _showWithoutActivation;

    // 窗口拖动 / 缩略图拖出：按下时记录起点，移动超过阈值才真正开始
    private bool _movingWindow;
    private Point _moveOffset;
    private int _dragIndex = -1;
    private Point _dragStart;

    private static readonly Color BgColor = AnnotationTheme.PanelDark;
    private static readonly Color BorderColor = Color.FromArgb(70, 82, 98);
    private static readonly Color ButtonColor = Color.FromArgb(236, 240, 246);
    private static readonly Color ButtonText = Color.FromArgb(30, 36, 44);
    private static readonly Color SubColor = Color.FromArgb(170, 180, 192);

    public AnnotationMaterialsTrayForm(
        AnnotationStore store,
        Action<AnnotationDocument?> openList,
        Action<string, string>? notify = null,
        Action<string>? log = null,
        Action? onChanged = null,
        Action<AnnotationDocument>? sendToPhone = null,
        Action<AnnotationDocument>? uploadToCloud = null,
        Func<bool>? isPhoneConnected = null)
    {
        _store = store;
        _openList = openList;
        _notify = notify;
        _log = log;
        _onChanged = onChanged;
        _sendToPhone = sendToPhone;
        _uploadToCloud = uploadToCloud;
        _isPhoneConnected = isPhoneConnected;

        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        Text = "批注素材托盘";
        BackColor = BgColor;
        KeyPreview = true;
        DoubleBuffered = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
        Size = new Size(CollapsedW, CollapsedH);
        RefreshDocs();
    }

    /// <summary>
    /// 显示托盘（首次贴屏幕右下角距右/下各 16px）；已显示时只刷新。
    /// collapse=true 用于保存后自动弹出，强制收起态；autoPopup=true 同时不抢焦点、不置顶锁定。
    /// </summary>
    public void ShowTray(bool collapse = false, bool autoPopup = false)
    {
        RefreshDocs();
        if (collapse && _expanded)
        {
            SetExpanded(false);
        }
        if (autoPopup)
        {
            _pinned = false;
            TopMost = false;
            _showWithoutActivation = true;
        }
        else
        {
            _showWithoutActivation = false;
            TopMost = _pinned;
        }
        if (!Visible)
        {
            PlaceAtCorner();
            Show();
        }
        else if (!autoPopup)
        {
            BringToFront();
        }
        Invalidate();
    }

    /// <summary>重新读素材列表并夹紧选中项/页码。</summary>
    public void RefreshDocs()
    {
        var keepId = _selected >= 0 && _selected < _docs.Count ? _docs[_selected].Id : null;
        _docs.Clear();
        _docs.AddRange(_store.List());
        var keepIndex = keepId is null ? -1 : _docs.FindIndex(d => d.Id == keepId);
        if (keepIndex >= 0)
        {
            _selected = keepIndex;
        }
        else
        {
            _selected = Math.Clamp(_selected, 0, Math.Max(0, _docs.Count - 1));
        }
        _page = Math.Clamp(_selected / PageSize, 0, PageCount - 1);
        Invalidate();
    }

    private int PageCount => Math.Max(1, (_docs.Count + PageSize - 1) / PageSize);

    private void PlaceAtCorner()
    {
        var wa = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
        Location = new Point(wa.Right - Width - EdgeMargin, wa.Bottom - Height - EdgeMargin);
    }

    private void SetExpanded(bool expanded)
    {
        if (_expanded == expanded)
        {
            return;
        }
        _expanded = expanded;
        var w = expanded ? ExpandedW : CollapsedW;
        var h = expanded ? ExpandedH : CollapsedH;
        // 保持右下角锚点：展开向上长、收起贴回右下
        var right = Right;
        var bottom = Bottom;
        Bounds = new Rectangle(right - w, bottom - h, w, h);
        var wa = Screen.FromRectangle(Bounds).WorkingArea;
        Left = Math.Clamp(Left, wa.Left, Math.Max(wa.Left, wa.Right - Width));
        Top = Math.Clamp(Top, wa.Top, Math.Max(wa.Top, wa.Bottom - Height));
        Invalidate();
    }

    private void LayoutTray()
    {
        _thumbRects.Clear();
        if (!_expanded)
        {
            _plusRect = new RectangleF(204f, 12f, 24f, 24f);
            _toggleRect = new RectangleF(232f, 0f, 28f, CollapsedH);
            var count = Math.Min(2, _docs.Count);
            for (var i = 0; i < count; i++)
            {
                _thumbRects.Add((i, new RectangleF(100f + i * 52f, 8f, 48f, 32f)));
            }
            return;
        }
        _plusRect = new RectangleF(130f, 8f, 24f, 24f);
        _pinRect = new RectangleF(158f, 8f, 56f, 24f);
        _toggleRect = new RectangleF(264f, 8f, 46f, 24f);
        _prevRect = new RectangleF(172f, 38f, 24f, 24f);
        _pageRect = new RectangleF(200f, 38f, 44f, 24f);
        _nextRect = new RectangleF(248f, 38f, 24f, 24f);
        for (var i = 0; i < PageSize; i++)
        {
            var index = _page * PageSize + i;
            if (index >= _docs.Count)
            {
                break;
            }
            var col = i % 2;
            var row = i / 2;
            var x = 24f + col * 144f;
            var y = 68f + row * 101f;
            _thumbRects.Add((index, new RectangleF(x, y, 120f, 95f)));
        }
        _copyImgRect = new RectangleF(20f, 322f, 88f, 28f);
        _copyNoteRect = new RectangleF(116f, 322f, 88f, 28f);
        _zipRect = new RectangleF(212f, 322f, 88f, 28f);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
        LayoutTray();
        g.Clear(BgColor);
        using (var pen = new Pen(BorderColor, 1f))
        {
            g.DrawRectangle(pen, 0f, 0f, Width - 1f, Height - 1f);
        }
        if (!_expanded)
        {
            PaintCollapsed(g);
        }
        else
        {
            PaintExpanded(g);
        }
    }

    private void PaintCollapsed(Graphics g)
    {
        AnnotationTheme.DrawTextLeft(g, $"批注素材 {_docs.Count}", _fontBold, AnnotationTheme.White, new RectangleF(10f, 0f, 90f, CollapsedH));
        foreach (var (index, rect) in _thumbRects)
        {
            DrawThumb(g, rect, index);
        }
        AnnotationTheme.FillRound(g, _plusRect, 4f, Color.FromArgb(46, 52, 62));
        AnnotationTheme.DrawTextCentered(g, "+", _fontBold, AnnotationTheme.White, _plusRect);
        DrawChevron(g, _toggleRect, true);
    }

    private void PaintExpanded(Graphics g)
    {
        AnnotationTheme.DrawTextLeft(g, $"批注素材 {_docs.Count}", _fontBold, AnnotationTheme.White, new RectangleF(12f, 8f, 116f, 24f));
        AnnotationTheme.FillRound(g, _plusRect, 4f, Color.FromArgb(46, 52, 62));
        AnnotationTheme.DrawTextCentered(g, "+", _fontBold, AnnotationTheme.White, _plusRect);
        AnnotationTheme.FillRound(g, _pinRect, 4f, _pinned ? Color.FromArgb(28, 78, 56) : Color.FromArgb(46, 52, 62));
        AnnotationTheme.DrawTextCentered(g, "固定", _fontSmall, _pinned ? AnnotationTheme.Green : SubColor, _pinRect);
        AnnotationTheme.FillRound(g, _toggleRect, 4f, Color.FromArgb(46, 52, 62));
        AnnotationTheme.DrawTextCentered(g, "收起", _fontSmall, AnnotationTheme.White, _toggleRect);

        // 页码与翻页
        var canPrev = _page > 0;
        var canNext = _page < PageCount - 1;
        DrawArrow(g, _prevRect, false, canPrev);
        DrawArrow(g, _nextRect, true, canNext);
        AnnotationTheme.DrawTextCentered(g, $"{_page + 1} / {PageCount}", _fontSmall, SubColor, _pageRect);

        if (_docs.Count == 0)
        {
            AnnotationTheme.DrawTextCentered(g, "还没有批注素材", _fontSmall, SubColor, new RectangleF(20f, 140f, ExpandedW - 40f, 40f));
        }
        foreach (var (index, rect) in _thumbRects)
        {
            if (index < 0 || index >= _docs.Count)
            {
                continue;
            }
            DrawThumb(g, new RectangleF(rect.X, rect.Y, 120f, 75f), index);
            AnnotationTheme.DrawTextLeft(g, $"标记 {_docs[index].Marks.Count}", _fontSmall, SubColor, new RectangleF(rect.X + 2f, rect.Y + 77f, rect.Width, 16f));
            if (index == _selected)
            {
                AnnotationTheme.DrawRound(g, rect, 5f, AnnotationTheme.Green, 2f);
            }
        }

        // 底部兜底导出按钮
        DrawFooterButton(g, _copyImgRect, "复制图片");
        DrawFooterButton(g, _copyNoteRect, "复制说明");
        DrawFooterButton(g, _zipRect, "打包 zip");
    }

    private void DrawFooterButton(Graphics g, RectangleF rect, string text)
    {
        AnnotationTheme.FillRound(g, rect, 5f, ButtonColor);
        AnnotationTheme.DrawTextCentered(g, text, _fontSmall, ButtonText, rect);
    }

    private void DrawThumb(Graphics g, RectangleF rect, int docIndex)
    {
        AnnotationTheme.FillRound(g, rect, 4f, Color.FromArgb(40, 46, 54));
        if (docIndex < 0 || docIndex >= _docs.Count)
        {
            return;
        }
        var doc = _docs[docIndex];
        var path = AnnotationExport.ResolveImagePath(_store, doc, doc.Marks.Count > 0 ? doc.Marks[0].Index : null);
        if (path is null)
        {
            return;
        }
        using var bmp = AnnotationExport.LoadBitmap(path);
        if (bmp is null)
        {
            return;
        }
        var ratio = Math.Min((rect.Width - 4f) / bmp.Width, (rect.Height - 4f) / bmp.Height);
        var dw = Math.Max(1f, (float)(bmp.Width * ratio));
        var dh = Math.Max(1f, (float)(bmp.Height * ratio));
        g.DrawImage(bmp, rect.X + (rect.Width - dw) / 2f, rect.Y + (rect.Height - dh) / 2f, dw, dh);
    }

    /// <summary>自绘展开箭头（三笔折线）。</summary>
    private void DrawChevron(Graphics g, RectangleF rect, bool down)
    {
        using var pen = new Pen(AnnotationTheme.White, 1.8f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        var cx = rect.X + rect.Width / 2f;
        var cy = rect.Y + rect.Height / 2f;
        var pts = down
            ? new[] { new PointF(cx - 4f, cy - 2f), new PointF(cx, cy + 2f), new PointF(cx + 4f, cy - 2f) }
            : new[] { new PointF(cx - 4f, cy + 2f), new PointF(cx, cy - 2f), new PointF(cx + 4f, cy + 2f) };
        g.DrawLines(pen, pts);
    }

    /// <summary>自绘翻页三角按钮（24×24 圆角底 + 三角）。</summary>
    private void DrawArrow(Graphics g, RectangleF rect, bool right, bool enabled)
    {
        AnnotationTheme.FillRound(g, rect, 4f, Color.FromArgb(46, 52, 62));
        var color = enabled ? AnnotationTheme.White : Color.FromArgb(90, 100, 112);
        using var brush = new SolidBrush(color);
        var cx = rect.X + rect.Width / 2f;
        var cy = rect.Y + rect.Height / 2f;
        var pts = right
            ? new[] { new PointF(cx - 3f, cy - 5f), new PointF(cx + 4f, cy), new PointF(cx - 3f, cy + 5f) }
            : new[] { new PointF(cx + 3f, cy - 5f), new PointF(cx - 4f, cy), new PointF(cx + 3f, cy + 5f) };
        g.FillPolygon(brush, pts);
    }

    private int HitThumb(Point p)
    {
        foreach (var (index, rect) in _thumbRects)
        {
            if (rect.Contains(p.X, p.Y))
            {
                return index;
            }
        }
        return -1;
    }

    private AnnotationDocument? DocAt(int index) => index >= 0 && index < _docs.Count ? _docs[index] : null;

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        LayoutTray();
        var p = e.Location;
        if (e.Button == MouseButtons.Right)
        {
            var hit = HitThumb(p);
            if (hit >= 0)
            {
                _selected = hit;
                Invalidate();
                ShowContextMenu(p, hit);
            }
            else
            {
                ShowContextMenu(p, _expanded ? _selected : -1);
            }
            return;
        }
        if (e.Button != MouseButtons.Left)
        {
            return;
        }
        if (!_expanded)
        {
            if (_plusRect.Contains(p))
            {
                _openList(null);
                return;
            }
            if (_toggleRect.Contains(p))
            {
                SetExpanded(true);
                return;
            }
            var hit = HitThumb(p);
            if (hit >= 0)
            {
                BeginThumbPress(hit, p);
                return;
            }
            BeginWindowMove(p);
            return;
        }
        if (_plusRect.Contains(p))
        {
            _openList(null);
            return;
        }
        if (_pinRect.Contains(p))
        {
            _pinned = !_pinned;
            TopMost = _pinned;
            Invalidate();
            return;
        }
        if (_toggleRect.Contains(p))
        {
            SetExpanded(false);
            return;
        }
        if (_prevRect.Contains(p))
        {
            if (_page > 0)
            {
                _page--;
                _selected = _page * PageSize;
                Invalidate();
            }
            return;
        }
        if (_nextRect.Contains(p))
        {
            if (_page < PageCount - 1)
            {
                _page++;
                _selected = _page * PageSize;
                Invalidate();
            }
            return;
        }
        if (_copyImgRect.Contains(p))
        {
            CopyImageFor(_selected);
            return;
        }
        if (_copyNoteRect.Contains(p))
        {
            CopyNoteFor(_selected);
            return;
        }
        if (_zipRect.Contains(p))
        {
            CopyZipFor(_selected);
            return;
        }
        var thumb = HitThumb(p);
        if (thumb >= 0)
        {
            BeginThumbPress(thumb, p);
            return;
        }
        BeginWindowMove(p);
    }

    private void BeginThumbPress(int index, Point p)
    {
        _selected = index;
        _dragIndex = index;
        _dragStart = p;
        _movingWindow = false;
        Invalidate();
    }

    private void BeginWindowMove(Point p)
    {
        _movingWindow = true;
        _moveOffset = p;
        _dragIndex = -1;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_movingWindow)
        {
            var screen = PointToScreen(e.Location);
            Location = new Point(screen.X - _moveOffset.X, screen.Y - _moveOffset.Y);
            return;
        }
        if (_dragIndex >= 0 && (Control.MouseButtons & MouseButtons.Left) != 0)
        {
            var dx = e.X - _dragStart.X;
            var dy = e.Y - _dragStart.Y;
            if (dx * dx + dy * dy >= DragThresholdSq)
            {
                var doc = DocAt(_dragIndex);
                _dragIndex = -1;
                if (doc is not null)
                {
                    var data = AnnotationExport.BuildDragData(_store, doc);
                    if (data is not null)
                    {
                        try
                        {
                            DoDragDrop(data, DragDropEffects.Copy);
                        }
                        catch (Exception ex)
                        {
                            _log?.Invoke($"批注素材: 拖出失败 {ex.Message}");
                        }
                    }
                }
                Invalidate();
            }
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        _movingWindow = false;
        _dragIndex = -1;
    }

    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        base.OnMouseDoubleClick(e);
        if (e.Button != MouseButtons.Left)
        {
            return;
        }
        LayoutTray();
        var index = HitThumb(e.Location);
        _dragIndex = -1;
        _movingWindow = false;
        if (index >= 0)
        {
            var doc = DocAt(index);
            if (doc is not null)
            {
                _openList(doc);
            }
        }
    }

    /// <summary>右键菜单（预览／复制图片／复制说明／通过贴传发到手机／上传到云端／删除该张／清空全部）。</summary>
    private void ShowContextMenu(Point location, int docIndex)
    {
        var menu = BuildContextMenu(docIndex);
        menu.Show(this, location);
    }

    /// <summary>构造右键菜单（独立方法便于隔离验证菜单项可见/可点/禁用态，不改变实际菜单行为）。</summary>
    internal ContextMenuStrip BuildContextMenu(int docIndex)
    {
        var doc = DocAt(docIndex);
        var menu = new ContextMenuStrip();
        menu.ShowItemToolTips = true;
        menu.Items.Add(new ToolStripMenuItem("预览", null, (_, _) =>
        {
            if (doc is not null)
            {
                _openList(doc);
            }
        }) { Enabled = doc is not null });
        menu.Items.Add(new ToolStripMenuItem("复制图片", null, (_, _) => CopyImageFor(docIndex)) { Enabled = doc is not null });
        menu.Items.Add(new ToolStripMenuItem("复制说明", null, (_, _) => CopyNoteFor(docIndex)) { Enabled = doc is not null });
        menu.Items.Add(new ToolStripSeparator());

        // R6：发手机/上传云端（禁用态给明确提示，未连接/未配置由注入的发送模块弹气泡说明）
        var phoneReady = _isPhoneConnected?.Invoke() ?? true;
        var sendItem = new ToolStripMenuItem("通过贴传发到手机", null, (_, _) => RequestSendToPhone(doc))
        {
            Enabled = doc is not null && _sendToPhone is not null,
            ToolTipText = doc is null
                ? "先保存一张批注素材"
                : _sendToPhone is null
                    ? "贴传发手机不可用"
                    : phoneReady
                        ? "把素材整包 zip 经贴传局域网通道发到手机"
                        : "未发现手机：点击后仍会重新探测并提示连接方法"
        };
        menu.Items.Add(sendItem);
        var cloudItem = new ToolStripMenuItem("上传到云端", null, (_, _) => RequestUploadToCloud(doc))
        {
            Enabled = doc is not null && _uploadToCloud is not null,
            ToolTipText = doc is null
                ? "先保存一张批注素材"
                : _uploadToCloud is null
                    ? "上传云端不可用"
                    : "把素材整包 zip 上传到云端并生成下载链接（约 1 小时有效）"
        };
        menu.Items.Add(cloudItem);
        menu.Items.Add(new ToolStripSeparator());

        menu.Items.Add("删除该张", null, (_, _) =>
        {
            if (doc is not null)
            {
                ConfirmDelete(doc);
            }
        }).Enabled = doc is not null;
        menu.Items.Add("清空全部", null, (_, _) => ConfirmClearAll()).Enabled = _docs.Count > 0;
        return menu;
    }

    /// <summary>右键「通过贴传发到手机」：只调用注入回调，发送逻辑独立在 AnnotationShare 模块。</summary>
    private void RequestSendToPhone(AnnotationDocument? doc)
    {
        if (doc is null || _sendToPhone is null)
        {
            return;
        }
        try
        {
            _log?.Invoke($"批注素材: 右键通过贴传发到手机 {doc.Id}");
            _sendToPhone(doc);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"批注素材: 触发发到手机失败 {ex.GetType().Name}: {ex.Message}");
            _notify?.Invoke("发送失败", "发到手机未能启动，素材未改动");
        }
    }

    /// <summary>右键「上传到云端」：只调用注入回调，上传逻辑独立在 AnnotationShare 模块。</summary>
    private void RequestUploadToCloud(AnnotationDocument? doc)
    {
        if (doc is null || _uploadToCloud is null)
        {
            return;
        }
        try
        {
            _log?.Invoke($"批注素材: 右键上传到云端 {doc.Id}");
            _uploadToCloud(doc);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"批注素材: 触发上传云端失败 {ex.GetType().Name}: {ex.Message}");
            _notify?.Invoke("上传失败", "上传云端未能启动，素材未改动");
        }
    }

    private void CopyImageFor(int index)
    {
        var doc = DocAt(index);
        if (doc is null)
        {
            return;
        }
        if (AnnotationExport.CopyImage(_store, doc))
        {
            _log?.Invoke($"批注素材: 已复制图片 {doc.Id}");
        }
        else
        {
            NotifyCopyFailed();
        }
    }

    private void CopyNoteFor(int index)
    {
        var doc = DocAt(index);
        if (doc is null)
        {
            return;
        }
        if (AnnotationExport.CopyNote(_store, doc))
        {
            _log?.Invoke($"批注素材: 已复制说明 {doc.Id}");
        }
        else
        {
            NotifyCopyFailed();
        }
    }

    private void CopyZipFor(int index)
    {
        var doc = DocAt(index);
        if (doc is null)
        {
            return;
        }
        if (AnnotationExport.CopyZip(_store, doc, out var zipPath))
        {
            _log?.Invoke($"批注素材: 已打包 zip {zipPath}");
        }
        else
        {
            NotifyCopyFailed();
        }
    }

    private void NotifyCopyFailed()
    {
        if (_notify is not null)
        {
            _notify("复制失败", "剪贴板被其他程序占用，请稍后重试。");
        }
        else
        {
            _log?.Invoke("批注素材: 复制失败（剪贴板被占用）");
        }
    }

    private void ConfirmDelete(AnnotationDocument doc)
    {
        var dir = _store.DocumentDir(doc.Id);
        if (!AnnotationConfirmDialog.Ask(this, "删除该批注素材？", $"将删除 {dir} 及其中全部文件。", "删除"))
        {
            return;
        }
        try
        {
            _store.Delete(doc.Id);
            RefreshDocs();
            _onChanged?.Invoke();
            _log?.Invoke($"批注素材: 已删除 {doc.Id}");
        }
        catch (Exception ex)
        {
            _log?.Invoke($"批注素材: 删除失败 {ex.Message}");
        }
    }

    private void ConfirmClearAll()
    {
        if (_docs.Count == 0)
        {
            return;
        }
        if (!AnnotationConfirmDialog.Ask(this, "清空全部批注素材？", $"共 {_docs.Count} 条素材将被删除，此操作不可恢复。", "清空"))
        {
            return;
        }
        try
        {
            _store.Clear();
            RefreshDocs();
            _onChanged?.Invoke();
            _log?.Invoke("批注素材: 已清空全部");
        }
        catch (Exception ex)
        {
            _log?.Invoke($"批注素材: 清空失败 {ex.Message}");
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _font.Dispose();
            _fontSmall.Dispose();
            _fontBold.Dispose();
        }
        base.Dispose(disposing);
    }
}
