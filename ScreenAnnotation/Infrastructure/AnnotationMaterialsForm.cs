using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using PengchuanTray.ScreenAnnotation.Application;
using PengchuanTray.ScreenAnnotation.Domain;

namespace PengchuanTray.ScreenAnnotation.Infrastructure;

/// <summary>
/// 素材列表窗（UI 规范 v1 §⑥⑦ 补全）：托盘菜单/浮动托盘的「+」或「预览」打开；左侧按时间倒序列出全部素材，
/// 右侧预览当前素材（原图 + 标记说明列表 + 底部「复制图片」「复制说明」「打包 zip」「删除该条」）；
/// 行或预览区右键菜单（预览／复制图片／复制说明／打包 zip／删除该张／清空全部）；行内按住拖出即 DoDragDrop(FileDrop)。
/// 清空沿用底部确认气泡（「确认清空？」→「清空」）。只创建一次（隐藏复用），显示时刷新；浅色外观。
/// </summary>
internal sealed class AnnotationMaterialsForm : Form
{
    private const int WindowWidth = 600;
    private const int WindowHeight = 520;
    private const int ListWidth = 200;
    private const int RowHeight = 56;
    private const int ThumbW = 120;
    private const int ThumbH = 68;
    private const int HeaderHeight = 28;
    private const int FooterHeight = 40;
    private const int PreviewMinHeight = 120;
    private const int ActionButtonW = 80;
    private const int ActionButtonH = 28;
    private const int DragThresholdSq = 6 * 6;

    private readonly AnnotationStore _store;
    private readonly Action<string> _onOpenSavedDir;
    private readonly Action _onCleared;
    private readonly Action<string, string>? _notify;
    private readonly Action? _onChanged;
    private readonly Action<string>? _log;
    private readonly Font _font = AnnotationTheme.PixelFont(AnnotationTheme.FontUi, 13f);
    private readonly Font _fontSmall = AnnotationTheme.PixelFont(AnnotationTheme.FontUi, 12f);
    private readonly Font _fontTitle = AnnotationTheme.PixelFont(AnnotationTheme.FontUi, 14f, FontStyle.Bold);

    private readonly List<AnnotationDocument> _docs = new();
    private int _selected = -1;
    private int _scrollRows;
    private readonly List<(int Index, RectangleF Rect)> _rows = new();
    private RectangleF _folderRect;
    private RectangleF _clearRect;
    private RectangleF _clearConfirmRect;
    private RectangleF _copyImgRect;
    private RectangleF _copyNoteRect;
    private RectangleF _zipRect;
    private RectangleF _deleteRect;
    private bool _clearConfirm;
    // 行内拖出：按下时记起点，拖动超过阈值才启动 DoDragDrop（拖出给桌面/聊天窗）
    private int _dragIndex = -1;
    private Point _dragStart;

    private static readonly Color BgColor = Color.FromArgb(247, 249, 252);
    private static readonly Color CardColor = Color.White;
    private static readonly Color TextColor = Color.FromArgb(30, 36, 44);
    private static readonly Color SubColor = Color.FromArgb(110, 122, 138);
    private static readonly Color Accent = Color.FromArgb(46, 160, 110);

    public AnnotationMaterialsForm(
        AnnotationStore store,
        Action<string> onOpenSavedDir,
        Action onCleared,
        Action<string, string>? notify = null,
        Action? onChanged = null,
        Action<string>? log = null)
    {
        _store = store;
        _onOpenSavedDir = onOpenSavedDir;
        _onCleared = onCleared;
        _notify = notify;
        _onChanged = onChanged;
        _log = log;

        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        Text = "批注素材";
        BackColor = BgColor;
        KeyPreview = true;
        DoubleBuffered = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
        Size = new Size(WindowWidth, WindowHeight);
        MinimumSize = new Size(320, 360);
    }

    /// <summary>刷新素材列表；selectId 命中时选中该条，否则保留原选中（失效则选第一条）。</summary>
    public void RefreshList(string? selectId = null)
    {
        var keepId = !string.IsNullOrEmpty(selectId)
            ? selectId
            : (_selected >= 0 && _selected < _docs.Count ? _docs[_selected].Id : null);
        _docs.Clear();
        _docs.AddRange(_store.List());
        _selected = _docs.Count == 0 ? -1 : Math.Max(0, _docs.FindIndex(d => d.Id == keepId));
        if (_selected < 0 && _docs.Count > 0)
        {
            _selected = 0;
        }
        var visible = Math.Max(1, (int)((ClientSize.Height - HeaderHeight - FooterHeight - 12) / (double)RowHeight));
        _scrollRows = _selected >= visible ? _selected - visible + 1 : 0;
        _clearConfirm = false;
        Invalidate();
    }

    /// <summary>把窗口定位到托盘所在屏幕的右下角（由调用方按托盘矩形计算后传入），夹在屏幕内。</summary>
    public void PlaceAt(Rectangle anchor, Rectangle screenWorkingArea)
    {
        var x = Math.Clamp(anchor.X - Width - 8, screenWorkingArea.Left + 8, Math.Max(screenWorkingArea.Left + 8, screenWorkingArea.Right - Width - 8));
        var y = Math.Clamp(anchor.Y - Height + anchor.Height, screenWorkingArea.Top + 8, Math.Max(screenWorkingArea.Top + 8, screenWorkingArea.Bottom - Height - 8));
        Location = new Point(x, y);
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        RefreshList();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode == Keys.Escape)
        {
            Hide();
        }
    }

    private float PreviewHeight => Math.Max(PreviewMinHeight, ClientSize.Height - HeaderHeight - FooterHeight - 16);

    /// <summary>重新计算列表行、底部按钮与预览区操作按钮的命中矩形。</summary>
    private void LayoutControls()
    {
        _rows.Clear();
        var listH = ClientSize.Height - HeaderHeight - FooterHeight - 12;
        var visible = Math.Max(1, (int)(listH / (double)RowHeight));
        _scrollRows = Math.Clamp(_scrollRows, 0, Math.Max(0, _docs.Count - visible));
        for (var i = 0; i < Math.Min(visible, _docs.Count - _scrollRows); i++)
        {
            var idx = _scrollRows + i;
            _rows.Add((idx, new RectangleF(12f, HeaderHeight + i * RowHeight, ListWidth, RowHeight - 4f)));
        }
        _folderRect = new RectangleF(12f, ClientSize.Height - FooterHeight + 4f, 124f, 30f);
        _clearRect = new RectangleF(146f, ClientSize.Height - FooterHeight + 4f, 96f, 30f);
        _clearConfirmRect = new RectangleF(246f, ClientSize.Height - FooterHeight + 4f, 100f, 30f);

        // 预览区底部操作按钮：复制图片 / 复制说明 / 打包 zip / 删除该条
        var by = ClientSize.Height - FooterHeight - 8f - ActionButtonH - 4f;
        var bx = ListWidth + 29f;
        _copyImgRect = new RectangleF(bx, by, ActionButtonW, ActionButtonH);
        _copyNoteRect = new RectangleF(bx + ActionButtonW + 6f, by, ActionButtonW, ActionButtonH);
        _zipRect = new RectangleF(bx + (ActionButtonW + 6f) * 2, by, ActionButtonW, ActionButtonH);
        _deleteRect = new RectangleF(bx + (ActionButtonW + 6f) * 3, by, ActionButtonW, ActionButtonH);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
        LayoutControls();
        g.Clear(BgColor);
        // 顶部标题
        var title = _docs.Count == 0 ? "批注素材" : $"批注素材 · 共 {_docs.Count} 条";
        AnnotationTheme.DrawTextLeft(g, title, _fontTitle, TextColor, new RectangleF(14f, 4f, ClientSize.Width - 28f, HeaderHeight - 4f));

        // 左侧列表
        var listRect = new RectangleF(8f, HeaderHeight, ListWidth + 8f, ClientSize.Height - HeaderHeight - FooterHeight - 4f);
        using (var card = new SolidBrush(CardColor))
        {
            using var path = AnnotationTheme.RoundPath(listRect, 6f);
            g.FillPath(card, path);
        }
        if (_docs.Count == 0)
        {
            AnnotationTheme.DrawTextLeft(g, "还没有素材", _fontSmall, SubColor, new RectangleF(listRect.X + 12f, listRect.Y + 16f, listRect.Width - 24f, 24f));
        }
        foreach (var (index, rect) in _rows)
        {
            if (index < 0 || index >= _docs.Count)
            {
                continue;
            }
            var doc = _docs[index];
            if (index == _selected)
            {
                AnnotationTheme.FillRound(g, rect, 5f, Color.FromArgb(232, 245, 238));
            }
            using (var thumb = LoadThumb(doc))
            {
                if (thumb is not null)
                {
                    g.DrawImage(thumb, rect.X + 6f, rect.Y + 4f, 84f, 44f);
                }
            }
            var textRect = new RectangleF(rect.X + 96f, rect.Y, rect.Width - 100f, rect.Height);
            AnnotationTheme.DrawTextLeft(g, doc.CreatedAt.ToString("HH:mm:ss"), _fontSmall, TextColor, new RectangleF(textRect.X, textRect.Y + 3f, textRect.Width, 22f));
            AnnotationTheme.DrawTextLeft(g, $"{doc.SourceLabel} · {doc.Marks.Count} 标记", _fontSmall, SubColor, new RectangleF(textRect.X, textRect.Y + 23f, textRect.Width, 22f));
            AnnotationTheme.DrawTextLeft(g, doc.CreatedAt.ToString("MM-dd"), _fontSmall, SubColor, new RectangleF(textRect.X, textRect.Y + 41f, textRect.Width, 18f));
        }

        // 右侧预览
        var previewRect = new RectangleF(ListWidth + 24f, HeaderHeight, Math.Max(10f, ClientSize.Width - ListWidth - 36f), ClientSize.Height - HeaderHeight - FooterHeight - 8f);
        using (var card = new SolidBrush(CardColor))
        {
            using var path = AnnotationTheme.RoundPath(previewRect, 6f);
            g.FillPath(card, path);
        }
        if (_selected >= 0 && _selected < _docs.Count)
        {
            DrawPreview(g, previewRect, _docs[_selected]);
            DrawPreviewActions(g);
        }
        else
        {
            AnnotationTheme.DrawTextLeft(g, "从托盘菜单框选或全屏截一张图，\n开始屏幕批注。", _fontSmall, SubColor, new RectangleF(previewRect.X + 14f, previewRect.Y + 16f, previewRect.Width - 28f, 60f));
        }

        // 底部按钮
        AnnotationTheme.FillRound(g, _folderRect, 6f, Color.FromArgb(236, 240, 246));
        AnnotationTheme.DrawTextCentered(g, "素材文件夹", _fontSmall, TextColor, _folderRect);
        if (_clearConfirm)
        {
            AnnotationTheme.FillRound(g, _clearRect, 6f, Color.FromArgb(253, 235, 235));
            AnnotationTheme.DrawTextCentered(g, "确认清空？", _fontSmall, AnnotationTheme.Red, _clearRect);
            AnnotationTheme.FillRound(g, _clearConfirmRect, 6f, AnnotationTheme.Red);
            AnnotationTheme.DrawTextCentered(g, "清空", _fontSmall, Color.White, _clearConfirmRect);
        }
        else
        {
            AnnotationTheme.DrawTextCentered(g, "清空素材", _fontSmall, AnnotationTheme.Red, _clearRect);
        }
    }

    /// <summary>预览区底部四个操作按钮（仅选中素材时绘制）。</summary>
    private void DrawPreviewActions(Graphics g)
    {
        var normalBg = Color.FromArgb(236, 240, 246);
        AnnotationTheme.FillRound(g, _copyImgRect, 5f, normalBg);
        AnnotationTheme.DrawTextCentered(g, "复制图片", _fontSmall, TextColor, _copyImgRect);
        AnnotationTheme.FillRound(g, _copyNoteRect, 5f, normalBg);
        AnnotationTheme.DrawTextCentered(g, "复制说明", _fontSmall, TextColor, _copyNoteRect);
        AnnotationTheme.FillRound(g, _zipRect, 5f, normalBg);
        AnnotationTheme.DrawTextCentered(g, "打包 zip", _fontSmall, TextColor, _zipRect);
        AnnotationTheme.FillRound(g, _deleteRect, 5f, Color.FromArgb(253, 235, 235));
        AnnotationTheme.DrawTextCentered(g, "删除该条", _fontSmall, AnnotationTheme.Red, _deleteRect);
    }

    private void DrawPreview(Graphics g, RectangleF rect, AnnotationDocument doc)
    {
        var y = rect.Y + 10f;
        AnnotationTheme.DrawTextLeft(g, doc.CreatedAt.ToString("yyyy-MM-dd HH:mm:ss"), _fontTitle, TextColor, new RectangleF(rect.X + 12f, y, rect.Width - 24f, 24f));
        y += 26f;
        AnnotationTheme.DrawTextLeft(g, $"{doc.SourceLabel} · 物理像素 {doc.PixelWidth}×{doc.PixelHeight} · {doc.Marks.Count} 个标记", _fontSmall, SubColor, new RectangleF(rect.X + 12f, y, rect.Width - 24f, 22f));
        y += 26f;
        // 原图小预览（按宽度适配）
        var originalPath = Path.Combine(_store.DocumentDir(doc.Id), doc.OriginalPath);
        var boxW = rect.Width - 24f;
        var boxH = Math.Max(60f, Math.Min(rect.Height * 0.36f, 180f));
        using (var original = AnnotationExport.LoadBitmap(originalPath))
        {
            if (original is not null)
            {
                var ratio = Math.Min(boxW / original.Width, boxH / original.Height);
                var dw = Math.Max(1f, (float)(original.Width * ratio));
                var dh = Math.Max(1f, (float)(original.Height * ratio));
                g.DrawImage(original, rect.X + 12f + (boxW - dw) / 2f, y, dw, dh);
            }
        }
        y += boxH + 10f;
        // 标记说明列表（给底部操作按钮留出空间）
        var noteBottom = rect.Bottom - ActionButtonH - 12f;
        foreach (var mark in doc.Marks)
        {
            if (y + 24f > noteBottom)
            {
                break;
            }
            var note = string.IsNullOrWhiteSpace(mark.Note) ? "（无说明）" : mark.Note.Replace("\r\n", " ").Replace('\n', ' ');
            AnnotationTheme.DrawTextLeft(g, $"标记 {mark.Index}：{note}", _fontSmall, TextColor, new RectangleF(rect.X + 12f, y, rect.Width - 24f, 22f));
            y += 22f;
        }
        if (doc.Marks.Count == 0)
        {
            AnnotationTheme.DrawTextLeft(g, "（本次截图未添加标记）", _fontSmall, SubColor, new RectangleF(rect.X + 12f, y, rect.Width - 24f, 22f));
        }
    }

    private Bitmap? LoadThumb(AnnotationDocument doc)
    {
        try
        {
            var name = doc.Marks.Count > 0 ? doc.Marks[0].CropPath ?? doc.OriginalPath : doc.OriginalPath;
            var path = Path.Combine(_store.DocumentDir(doc.Id), name);
            using var source = AnnotationExport.LoadBitmap(path);
            if (source is null)
            {
                return null;
            }
            var bmp = new Bitmap(84, 44);
            using var g = Graphics.FromImage(bmp);
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.Clear(Color.FromArgb(238, 241, 246));
            var ratio = Math.Min(84f / source.Width, 44f / source.Height);
            var dw = Math.Max(1, (int)(source.Width * ratio));
            var dh = Math.Max(1, (int)(source.Height * ratio));
            g.DrawImage(source, (84 - dw) / 2, (44 - dh) / 2, dw, dh);
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    private AnnotationDocument? SelectedDoc => _selected >= 0 && _selected < _docs.Count ? _docs[_selected] : null;

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        LayoutControls();
        var p = e.Location;
        var hit = HitRow(p);
        if (e.Button == MouseButtons.Right)
        {
            if (hit >= 0)
            {
                _selected = hit;
                Invalidate();
                ShowContextMenu(p);
            }
            else if (_docs.Count > 0 && IsInPreview(p))
            {
                ShowContextMenu(p);
            }
            return;
        }
        if (e.Button != MouseButtons.Left)
        {
            return;
        }
        if (_clearConfirm)
        {
            if (_clearConfirmRect.Contains(p))
            {
                _clearConfirm = false;
                _onCleared();
                RefreshList();
                return;
            }
            if (!_clearRect.Contains(p))
            {
                _clearConfirm = false;
                Invalidate();
                return;
            }
        }
        if (hit >= 0)
        {
            _selected = hit;
            _clearConfirm = false;
            _dragIndex = hit;
            _dragStart = p;
            Invalidate();
            return;
        }
        if (_selected >= 0 && _docs.Count > 0)
        {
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
            if (_deleteRect.Contains(p))
            {
                var doc = SelectedDoc;
                if (doc is not null)
                {
                    ConfirmDelete(doc);
                }
                return;
            }
        }
        if (_folderRect.Contains(p))
        {
            _onOpenSavedDir(_store.RootDir);
            return;
        }
        if (_clearRect.Contains(p))
        {
            if (_docs.Count == 0)
            {
                return;
            }
            _clearConfirm = true;
            Invalidate();
            return;
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_dragIndex < 0 || (Control.MouseButtons & MouseButtons.Left) == 0)
        {
            return;
        }
        var dx = e.X - _dragStart.X;
        var dy = e.Y - _dragStart.Y;
        if (dx * dx + dy * dy < DragThresholdSq)
        {
            return;
        }
        var index = _dragIndex;
        _dragIndex = -1;
        if (index < 0 || index >= _docs.Count)
        {
            return;
        }
        var data = AnnotationExport.BuildDragData(_store, _docs[index]);
        if (data is null)
        {
            return;
        }
        try
        {
            DoDragDrop(data, DragDropEffects.Copy);
            _log?.Invoke($"批注素材: 已拖出 {_docs[index].Id}");
        }
        catch (Exception ex)
        {
            _log?.Invoke($"批注素材: 拖出失败 {ex.Message}");
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        _dragIndex = -1;
    }

    private int HitRow(Point p)
    {
        foreach (var (index, rect) in _rows)
        {
            if (rect.Contains(p))
            {
                return index;
            }
        }
        return -1;
    }

    private bool IsInPreview(Point p)
    {
        var previewRect = new RectangleF(ListWidth + 24f, HeaderHeight, Math.Max(10f, ClientSize.Width - ListWidth - 36f), ClientSize.Height - HeaderHeight - FooterHeight - 8f);
        return previewRect.Contains(p);
    }

    /// <summary>右键菜单（规范 ⑥ 逐字：预览／复制图片／复制说明／删除该张／清空全部；另加 打包 zip 兜底）。</summary>
    private void ShowContextMenu(Point location)
    {
        var doc = SelectedDoc;
        var menu = new ContextMenuStrip();
        menu.Items.Add(new ToolStripMenuItem("预览", null, (_, _) => Invalidate()) { Enabled = doc is not null });
        menu.Items.Add(new ToolStripMenuItem("复制图片", null, (_, _) => CopyImageFor(_selected)) { Enabled = doc is not null });
        menu.Items.Add(new ToolStripMenuItem("复制说明", null, (_, _) => CopyNoteFor(_selected)) { Enabled = doc is not null });
        menu.Items.Add(new ToolStripMenuItem("打包 zip", null, (_, _) => CopyZipFor(_selected)) { Enabled = doc is not null });
        menu.Items.Add(new ToolStripMenuItem("删除该张", null, (_, _) =>
        {
            var target = SelectedDoc;
            if (target is not null)
            {
                ConfirmDelete(target);
            }
        }) { Enabled = doc is not null });
        menu.Items.Add(new ToolStripMenuItem("清空全部", null, (_, _) =>
        {
            if (_docs.Count > 0)
            {
                _clearConfirm = true;
                Invalidate();
            }
        }) { Enabled = _docs.Count > 0 });
        menu.Show(this, location);
    }

    private void CopyImageFor(int index)
    {
        if (index < 0 || index >= _docs.Count)
        {
            return;
        }
        var doc = _docs[index];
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
        if (index < 0 || index >= _docs.Count)
        {
            return;
        }
        var doc = _docs[index];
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
        if (index < 0 || index >= _docs.Count)
        {
            return;
        }
        var doc = _docs[index];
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
            RefreshList();
            _onChanged?.Invoke();
            _log?.Invoke($"批注素材: 已删除 {doc.Id}");
        }
        catch (Exception ex)
        {
            _log?.Invoke($"批注素材: 删除失败 {ex.Message}");
        }
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        if (_docs.Count == 0)
        {
            return;
        }
        var delta = e.Delta > 0 ? -1 : 1;
        _scrollRows = Math.Max(0, _scrollRows + delta);
        Invalidate();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _font.Dispose();
            _fontSmall.Dispose();
            _fontTitle.Dispose();
        }
        base.Dispose(disposing);
    }
}
