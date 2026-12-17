using System.Diagnostics;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace DpiSpike;

/// <summary>
/// 全屏遮罩窗体 + 自动框选测试。
/// 路由 A：所在线程为 PerMonitorV2，客户区坐标=物理像素（coordScale=物理/逻辑、physScale=1）；
/// 路由 B：所在线程为 Unaware，客户区坐标=逻辑像素（coordScale=1、physScale=物理/逻辑），
///         物理像素截图与落点核对由独立 PerMonitorV2 线程完成。
/// 自动化流程（约 3 秒，无需人工操作）：
///   Shown → 移动真实指针到基准起点 → 按下左键 → 沿基准路径移动 3 次 → 松开 → 记录输入坐标
///   → 截图 1（遮罩可见，核对标记/选区/导出）→ 隐藏 → 截图 2（真实桌面，核对物理分辨率）→ 写 JSON → 关闭。
/// </summary>
internal sealed class OverlayForm : Form
{
    // 基准几何以 150% 下的逻辑屏幕 1280x800 为参考，坐标一律经 coordScale 换算到本窗体客户区坐标系
    private static readonly Point[] BasePath =
    {
        new(256, 176), new(400, 240), new(560, 300), new(704, 384),
    };
    private const int BaseMarkerOriginX = 100;
    private const int BaseMarkerOriginY = 100;
    private const int BaseMarkerRightMargin = 140;
    private const int BaseMarkerBottomMargin = 140;
    private const int BaseMarkerSize = 40;

    private static readonly Color ColorMarkerA = Color.FromArgb(255, 0, 255);
    private static readonly Color ColorMarkerB = Color.FromArgb(0, 255, 0);
    private static readonly Color ColorSelection = Color.FromArgb(255, 255, 0);
    private static readonly Color ColorFormBack = Color.FromArgb(24, 24, 28);

    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 40 };
    private readonly Dictionary<string, object?> _result;
    private readonly Dictionary<string, object?> _formInfo = new();
    private readonly bool _aware;
    private readonly double _coordScale;
    private readonly double _physScale;
    private readonly int _pixelW;
    private readonly int _pixelH;
    private readonly string _outDir;
    private readonly string _tag;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly List<Dictionary<string, object?>> _mouseEvents = new();
    private readonly List<Dictionary<string, object?>> _syntheticSteps = new();
    private readonly List<string> _log = new();
    private readonly Rectangle[] _markerClient = new Rectangle[2];

    private int _step;
    private DateTime _dueAt;
    private bool _dragging;
    private bool _mouseUpSeen;
    private bool _finished;
    private Point _downPoint;
    private Point _upPoint;
    private Point _current;

    public OverlayForm(Dictionary<string, object?> result, bool aware, double coordScale, double physScale,
        int clientW, int clientH, int pixelW, int pixelH, string outDir, string tag)
    {
        _result = result;
        _aware = aware;
        _coordScale = coordScale;
        _physScale = physScale;
        _pixelW = pixelW;
        _pixelH = pixelH;
        _outDir = outDir;
        _tag = tag;

        _result["form"] = _formInfo;
        FormBorderStyle = FormBorderStyle.None;
        AutoScaleMode = AutoScaleMode.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        DoubleBuffered = true;
        KeyPreview = true;
        Cursor = Cursors.Cross;
        BackColor = ColorFormBack;
        Location = new Point(0, 0);
        ClientSize = new Size(clientW, clientH);

        _formInfo["threadContextInCtor"] = Native.ThreadContextText();
        _formInfo["requestedClientSize"] = clientW + "x" + clientH;
        _formInfo["deviceDpi"] = DeviceDpi;
        _formInfo["autoScaleMode"] = AutoScaleMode.ToString();

        _timer.Tick += (_, _) => Tick();
        _log.Add("窗体构造完成，ClientSize=" + ClientSize.Width + "x" + ClientSize.Height);
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        Activate();
        BringToFront();

        _markerClient[0] = ToClient(new Point(BaseMarkerOriginX, BaseMarkerOriginY), new Size(BaseMarkerSize, BaseMarkerSize));
        _markerClient[1] = new Rectangle(
            ClientSize.Width - (int)Math.Round(BaseMarkerRightMargin * _coordScale),
            ClientSize.Height - (int)Math.Round(BaseMarkerBottomMargin * _coordScale),
            (int)Math.Round(BaseMarkerSize * _coordScale),
            (int)Math.Round(BaseMarkerSize * _coordScale));

        nint hwnd = Handle;
        _formInfo["threadContext"] = Native.ThreadContextText();
        _formInfo["clientSize"] = ClientSize.Width + "x" + ClientSize.Height;
        _formInfo["bounds"] = Bounds.X + "," + Bounds.Y + "," + Bounds.Width + "x" + Bounds.Height;
        _formInfo["location"] = Location.X + "," + Location.Y;
        _formInfo["deviceDpi"] = DeviceDpi;
        _formInfo["getDpiForWindow"] = Native.GetDpiForWindow(hwnd);
        using (Graphics g = CreateGraphics()) { _formInfo["graphicsDpiX/Y"] = g.DpiX + "/" + g.DpiY; }
        if (Native.GetWindowRect(hwnd, out Native.Rect wr))
            _formInfo["windowRectFromUiThread"] = wr.Left + "," + wr.Top + "," + (wr.Right - wr.Left) + "x" + (wr.Bottom - wr.Top);
        if (Native.GetClientRect(hwnd, out Native.Rect cr))
            _formInfo["clientRectFromUiThread"] = cr.Left + "," + cr.Top + "," + (cr.Right - cr.Left) + "x" + (cr.Bottom - cr.Top);
        Point origin = PointToScreen(Point.Empty);
        _formInfo["pointToScreenOriginFromUiThread"] = origin.X + "," + origin.Y;
        if (!_aware)
        {
            // 路由 B：独立 aware 线程读窗口矩形，应得到物理像素（1920x1200 起点 0,0）
            _formInfo["windowRectFromAwareThread"] = Program.ExecAware(() =>
            {
                if (Native.GetWindowRect(hwnd, out Native.Rect r)) return r.Left + "," + r.Top + "," + (r.Right - r.Left) + "x" + (r.Bottom - r.Top);
                return "(读取失败)";
            });
        }
        _formInfo["topMost"] = TopMost;
        _formInfo["visible"] = Visible;

        _log.Add("OnShown：ClientSize=" + ClientSize.Width + "x" + ClientSize.Height + "，bounds=" + Bounds + "，线程=" + Native.ThreadContextText());
        _step = 0;
        _dueAt = DateTime.UtcNow.AddMilliseconds(500);
        _timer.Start();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        _timer.Stop();
        base.OnFormClosing(e);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _timer.Stop();
        _timer.Dispose();
        base.OnFormClosed(e);
    }

    // -------- 坐标换算与落点绘制 --------

    private Point ToClient(Point basePoint)
    {
        return new Point((int)Math.Round(basePoint.X * _coordScale), (int)Math.Round(basePoint.Y * _coordScale));
    }

    private Rectangle ToClient(Point basePoint, Size baseSize)
    {
        return new Rectangle(ToClient(basePoint).X, ToClient(basePoint).Y,
            (int)Math.Round(baseSize.Width * _coordScale), (int)Math.Round(baseSize.Height * _coordScale));
    }

    private static Rectangle ScaleRect(Rectangle r, double scale)
    {
        return new Rectangle((int)Math.Round(r.X * scale), (int)Math.Round(r.Y * scale),
            (int)Math.Round(r.Width * scale), (int)Math.Round(r.Height * scale));
    }

    private static Rectangle MakeSel(Point a, Point b)
    {
        int x = Math.Min(a.X, b.X), y = Math.Min(a.Y, b.Y);
        return new Rectangle(x, y, Math.Abs(a.X - b.X), Math.Abs(a.Y - b.Y));
    }

    private Rectangle Selection()
    {
        return _dragging || _mouseUpSeen ? MakeSel(_downPoint, _dragging ? _current : _upPoint) : Rectangle.Empty;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        Graphics g = e.Graphics;
        using (var b = new SolidBrush(ColorMarkerA)) g.FillRectangle(b, _markerClient[0]);
        using (var b = new SolidBrush(ColorMarkerB)) g.FillRectangle(b, _markerClient[1]);
        Rectangle sel = Selection();
        if (sel.Width > 0 && sel.Height > 0)
        {
            using var pen = new Pen(ColorSelection, 3);
            g.DrawRectangle(pen, sel.X, sel.Y, sel.Width, sel.Height);
        }
    }

    // -------- 鼠标事件记录（真实验证输入坐标） --------

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        _downPoint = e.Location;
        _current = e.Location;
        _dragging = true;
        _mouseUpSeen = false;
        RecordMouse("down", e.Location);
        Invalidate();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!_dragging) return;
        _current = e.Location;
        // 只记录有位移的样本，避免刷屏
        if (_mouseEvents.Count == 0 || _mouseEvents[^1]["kind"] as string != "move" || (string?)_mouseEvents[^1]["client"] != e.Location.X + "," + e.Location.Y)
        {
            RecordMouse("move", e.Location);
        }
        Invalidate();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button != MouseButtons.Left) return;
        _upPoint = e.Location;
        _current = e.Location;
        _dragging = false;
        _mouseUpSeen = true;
        RecordMouse("up", e.Location);
        Invalidate();
    }

    private void RecordMouse(string kind, Point client)
    {
        Point screenFromUi = PointToScreen(client);
        _mouseEvents.Add(new Dictionary<string, object?>
        {
            ["kind"] = kind,
            ["t_ms"] = _clock.ElapsedMilliseconds,
            ["client"] = client.X + "," + client.Y,
            ["screenFromPointToScreen"] = screenFromUi.X + "," + screenFromUi.Y,
            ["cursorPhysical"] = _aware ? Native.CursorText() : "(unaware 线程无法直接读出物理坐标)",
        });
    }

    // -------- 自动化状态机 --------

    private void Tick()
    {
        if (_finished || DateTime.UtcNow < _dueAt) return;
        try
        {
            switch (_step)
            {
                case 0:
                    // 移动指针到起点（物理坐标 = 基准点 × coordScale）
                    MoveCursorTo(ToClient(BasePath[0]), "point0");
                    _step = 1;
                    _dueAt = DateTime.UtcNow.AddMilliseconds(220);
                    break;
                case 1:
                    _downPoint = ToClient(BasePath[0]);
                    _current = _downPoint;
                    _dragging = true;
                    Native.mouse_event(Native.LeftDown, 0, 0, 0, 0);
                    Invalidate();
                    _step = 2;
                    _dueAt = DateTime.UtcNow.AddMilliseconds(160);
                    break;
                case 2:
                    MoveCursorTo(ToClient(BasePath[1]), "point1");
                    _step = 3;
                    _dueAt = DateTime.UtcNow.AddMilliseconds(120);
                    break;
                case 3:
                    MoveCursorTo(ToClient(BasePath[2]), "point2");
                    _step = 4;
                    _dueAt = DateTime.UtcNow.AddMilliseconds(120);
                    break;
                case 4:
                    MoveCursorTo(ToClient(BasePath[3]), "point3");
                    _step = 5;
                    _dueAt = DateTime.UtcNow.AddMilliseconds(140);
                    break;
                case 5:
                    Native.mouse_event(Native.LeftUp, 0, 0, 0, 0);
                    _dragging = false;
                    _upPoint = ToClient(BasePath[3]);
                    _current = _upPoint;
                    _mouseUpSeen = true;
                    Invalidate();
                    _step = 6;
                    _dueAt = DateTime.UtcNow.AddMilliseconds(320);
                    break;
                case 6:
                    CollectInputResult();
                    CaptureAndCheck("overlay");
                    _step = 7;
                    _dueAt = DateTime.UtcNow.AddMilliseconds(380);
                    break;
                case 7:
                    Hide();
                    _log.Add("遮罩已隐藏，截图真实桌面");
                    _step = 8;
                    _dueAt = DateTime.UtcNow.AddMilliseconds(550);
                    break;
                case 8:
                    CaptureAndCheck("desktop");
                    Finish();
                    break;
            }
        }
        catch (Exception ex)
        {
            _log.Add("状态机异常 step=" + _step + "：" + ex);
            Finish();
        }
    }

    private void MoveCursorTo(Point target, string name)
    {
        string before = Native.CursorText();
        bool ok = Native.SetCursorPos(target.X, target.Y);
        Native.mouse_event(Native.MouseMove, 0, 0, 0, 0); // 触发一次移动消息，让窗体收到 MouseMove
        string after = Native.CursorText();
        _syntheticSteps.Add(new Dictionary<string, object?>
        {
            ["step"] = name,
            ["targetClient"] = target.X + "," + target.Y,
            ["setCursorPosOk"] = ok,
            ["cursorBefore"] = before,
            ["cursorAfter"] = after,
            ["t_ms"] = _clock.ElapsedMilliseconds,
        });
    }

    // -------- 计算结果 --------

    private static int MaxDev(Point a, Point b)
    {
        return Math.Max(Math.Abs(a.X - b.X), Math.Abs(a.Y - b.Y));
    }

    private static int MaxDevRect(Rectangle a, Rectangle b)
    {
        return Math.Max(Math.Max(Math.Abs(a.X - b.X), Math.Abs(a.Y - b.Y)),
            Math.Max(Math.Abs(a.Width - b.Width), Math.Abs(a.Height - b.Height)));
    }

    private static int? MaxDevRectNullable(Rectangle a, Rectangle? b)
    {
        return b == null ? null : MaxDevRect(a, b.Value);
    }

    private static Point ParsePoint(string? text)
    {
        if (string.IsNullOrEmpty(text)) return Point.Empty;
        string[] parts = text.Split(',');
        if (parts.Length != 2) return Point.Empty;
        return int.TryParse(parts[0], out int x) && int.TryParse(parts[1], out int y) ? new Point(x, y) : Point.Empty;
    }

    private static string RectText(Rectangle r) => r.X + "," + r.Y + "," + r.Width + "," + r.Height;

    private void CollectInputResult()
    {
        Point expDown = ToClient(BasePath[0]);
        Point expUp = ToClient(BasePath[3]);
        Rectangle expSel = MakeSel(expDown, expUp);
        Rectangle sel = Selection();

        _mouseEvents.TryFind("down", out Dictionary<string, object?>? down);
        _mouseEvents.TryFind("up", out Dictionary<string, object?>? up);

        var info = new Dictionary<string, object?>
        {
            ["inputReceived"] = _mouseUpSeen,
            ["expectedDownClient"] = expDown.X + "," + expDown.Y,
            ["expectedUpClient"] = expUp.X + "," + expUp.Y,
            ["actualDownClient"] = down == null ? null : down["client"],
            ["actualUpClient"] = up == null ? null : up["client"],
            ["downDeviationPx"] = down == null ? null : MaxDev(expDown, ParsePoint(down["client"] as string)),
            ["upDeviationPx"] = up == null ? null : MaxDev(expUp, ParsePoint(up["client"] as string)),
            ["expectedSelectionClient"] = RectText(expSel),
            ["actualSelectionClient"] = RectText(sel),
            ["selectionDeviationPx"] = MaxDevRect(expSel, sel),
            ["selectionPhysicalExpected"] = RectText(ScaleRect(expSel, _physScale)),
            ["mouseEvents"] = _mouseEvents,
            ["syntheticSteps"] = _syntheticSteps,
        };
        _result["input"] = info;
    }

    private Bitmap CaptureOnCurrentThread(int w, int h)
    {
        // 在当前线程感知上下文下创建位图并 CopyFromScreen（由调用方决定是 aware 还是 unaware）
        var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using Graphics g = Graphics.FromImage(bmp);
        g.CopyFromScreen(0, 0, 0, 0, new Size(w, h), CopyPixelOperation.SourceCopy);
        return bmp;
    }

    private void CaptureAndCheck(string phase)
    {
        try
        {
            string name = _tag + (phase == "overlay" ? "-overlay-capture.png" : "-desktop-capture.png");
            Bitmap bmp = _aware ? CaptureOnCurrentThread(_pixelW, _pixelH) : Program.ExecAware(() => CaptureOnCurrentThread(_pixelW, _pixelH));
            using (bmp)
            {
                bmp.Save(Path.Combine(_outDir, name), ImageFormat.Png);
                var cap = new Dictionary<string, object?>
                {
                    ["file"] = name,
                    ["width"] = bmp.Width,
                    ["height"] = bmp.Height,
                    ["expectedSize"] = _pixelW + "x" + _pixelH,
                    ["sizeOk"] = bmp.Width == _pixelW && bmp.Height == _pixelH,
                };

                if (phase == "overlay")
                {
                    // 1) 标记方块：期望物理矩形 = 客户区矩形 × physScale
                    var marks = new List<Dictionary<string, object?>>();
                    for (int i = 0; i < 2; i++)
                    {
                        Rectangle expected = ScaleRect(_markerClient[i], _physScale);
                        Color color = i == 0 ? ColorMarkerA : ColorMarkerB;
                        Rectangle? found = ScanColor(bmp, color, 0);
                        int? dev = MaxDevRectNullable(expected, found);
                        int? centerDev = null;
                        if (found != null)
                        {
                            // DWM 缩放下边缘 1px 会被重采样混色，bbox 可能整体内缩 1px；中心点更能代表落点
                            Point expCenter = new(expected.X + expected.Width / 2, expected.Y + expected.Height / 2);
                            Point foundCenter = new(found.Value.X + found.Value.Width / 2, found.Value.Y + found.Value.Height / 2);
                            centerDev = MaxDev(expCenter, foundCenter);
                        }
                        marks.Add(new Dictionary<string, object?>
                        {
                            ["name"] = i == 0 ? "markerA_magenta" : "markerB_green",
                            ["color"] = i == 0 ? "#FF00FF" : "#00FF00",
                            ["clientRect"] = RectText(_markerClient[i]),
                            ["expectedPhysical"] = RectText(expected),
                            ["foundPhysical"] = found == null ? "(未找到)" : RectText(found.Value),
                            ["deviationPx"] = dev,
                            ["centerDeviationPx"] = centerDev,
                        });
                    }
                    cap["markers"] = marks;

                    // 2) 选区：客户区坐标 × physScale 即期望物理矩形
                    Rectangle selClient = Selection();
                    Rectangle selExpectedPhys = ScaleRect(selClient, _physScale);
                    Rectangle? yellow = ScanColor(bmp, ColorSelection, 50);
                    cap["selectionPhysicalExpected"] = RectText(selExpectedPhys);
                    cap["yellowBorderFound"] = yellow == null ? "(未找到)" : RectText(yellow.Value);
                    if (yellow != null)
                    {
                        int dcx = (yellow.Value.X + yellow.Value.Width / 2) - (selExpectedPhys.X + selExpectedPhys.Width / 2);
                        int dcy = (yellow.Value.Y + yellow.Value.Height / 2) - (selExpectedPhys.Y + selExpectedPhys.Height / 2);
                        cap["yellowBorderDeviationPx"] = MaxDevRect(selExpectedPhys, yellow.Value);
                        cap["yellowBorderCenterDeltaPx"] = dcx + "," + dcy;
                    }

                    // 3) 导出选区：按期望物理矩形裁剪
                    Rectangle crop = Rectangle.Intersect(selExpectedPhys, new Rectangle(0, 0, bmp.Width, bmp.Height));
                    if (crop.Width > 0 && crop.Height > 0)
                    {
                        using Bitmap cropped = bmp.Clone(crop, PixelFormat.Format32bppArgb);
                        string cname = _tag + "-selection-crop.png";
                        cropped.Save(Path.Combine(_outDir, cname), ImageFormat.Png);
                        cap["export"] = new Dictionary<string, object?>
                        {
                            ["file"] = cname,
                            ["rectPhysical"] = RectText(crop),
                            ["width"] = cropped.Width,
                            ["height"] = cropped.Height,
                            ["expectedWidth"] = selExpectedPhys.Width,
                            ["expectedHeight"] = selExpectedPhys.Height,
                            ["sizeOk"] = cropped.Width == selExpectedPhys.Width && cropped.Height == selExpectedPhys.Height,
                        };
                    }

                    // 4) 路由 B 附带对照：在 unaware 线程直接 CopyFromScreen 得到的是逻辑尺寸（系统会拉伸）
                    if (!_aware)
                    {
                        try
                        {
                            using Bitmap ub = CaptureOnCurrentThread(ClientSize.Width, ClientSize.Height);
                            string uname = _tag + "-unaware-thread-capture.png";
                            ub.Save(Path.Combine(_outDir, uname), ImageFormat.Png);
                            cap["unawareThreadCapture"] = new Dictionary<string, object?>
                            {
                                ["file"] = uname,
                                ["width"] = ub.Width,
                                ["height"] = ub.Height,
                                ["note"] = "Unaware 线程直接 CopyFromScreen 得到逻辑像素尺寸（被系统按缩放比例虚拟化）",
                            };
                        }
                        catch (Exception ex) { cap["unawareThreadCaptureError"] = ex.Message; }
                    }

                    _result["captureOverlay"] = cap;
                }
                else
                {
                    cap["visibleWindow"] = Visible;
                    _result["captureDesktop"] = cap;
                }
            }
        }
        catch (Exception ex)
        {
            _result[phase == "overlay" ? "captureOverlayError" : "captureDesktopError"] = ex.ToString();
        }
    }

    private static Rectangle? ScanColor(Bitmap bmp, Color target, int tolerance)
    {
        Rectangle r = new(0, 0, bmp.Width, bmp.Height);
        BitmapData data = bmp.LockBits(r, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            int stride = data.Stride;
            byte[] buffer = new byte[stride * bmp.Height];
            Marshal.Copy(data.Scan0, buffer, 0, buffer.Length);
            int minX = int.MaxValue, minY = int.MaxValue, maxX = -1, maxY = -1;
            for (int y = 0; y < bmp.Height; y++)
            {
                int row = y * stride;
                for (int x = 0; x < bmp.Width; x++)
                {
                    int i = row + x * 4;
                    if (Math.Abs(buffer[i] - target.B) <= tolerance
                        && Math.Abs(buffer[i + 1] - target.G) <= tolerance
                        && Math.Abs(buffer[i + 2] - target.R) <= tolerance)
                    {
                        if (x < minX) minX = x;
                        if (x > maxX) maxX = x;
                        if (y < minY) minY = y;
                        if (y > maxY) maxY = y;
                    }
                }
            }
            return maxX < 0 ? null : new Rectangle(minX, minY, maxX - minX + 1, maxY - minY + 1);
        }
        finally
        {
            bmp.UnlockBits(data);
        }
    }

    private Dictionary<string, object?> EvaluatePass()
    {
        var p = new Dictionary<string, object?>();
        var input = _result.TryGet("input") as Dictionary<string, object?>;
        bool inputOk = false;
        if (input != null)
        {
            inputOk = (bool?)input["inputReceived"] == true
                && (int?)input["downDeviationPx"] is int dd && dd <= 1
                && (int?)input["upDeviationPx"] is int ud && ud <= 1
                && (int?)input["selectionDeviationPx"] is int sd && sd <= 1;
        }
        p["inputAligned_le1px"] = inputOk;

        var overlay = _result.TryGet("captureOverlay") as Dictionary<string, object?>;
        var desktop = _result.TryGet("captureDesktop") as Dictionary<string, object?>;
        p["overlayCaptureSizeOk"] = overlay != null && (bool?)overlay["sizeOk"] == true;
        p["desktopCaptureSizeOk"] = desktop != null && (bool?)desktop["sizeOk"] == true;

        int? maxMark = null;
        int? maxMarkCenter = null;
        if (overlay != null && overlay["markers"] is List<Dictionary<string, object?>> marks)
        {
            foreach (var m in marks)
            {
                int? dev = m["deviationPx"] as int?;
                if (dev == null) { maxMark = int.MaxValue; break; }
                if (maxMark == null || dev > maxMark) maxMark = dev;
                int? cdev = m["centerDeviationPx"] as int?;
                if (cdev == null) { maxMarkCenter = int.MaxValue; break; }
                if (maxMarkCenter == null || cdev > maxMarkCenter) maxMarkCenter = cdev;
            }
        }
        p["maxMarkerDeviationPx"] = maxMark;
        p["markersAligned_le1px"] = maxMark != null && maxMark <= 1;
        p["maxMarkerCenterDeviationPx"] = maxMarkCenter;
        p["markersCenterAligned_le1px"] = maxMarkCenter != null && maxMarkCenter <= 1;
        p["yellowBorderDeviationPx"] = overlay?.TryGet("yellowBorderDeviationPx");
        string? centerDelta = overlay?.TryGet("yellowBorderCenterDeltaPx") as string;
        bool centerOk = false;
        if (!string.IsNullOrEmpty(centerDelta))
        {
            string[] parts = centerDelta.Split(',');
            centerOk = parts.Length == 2 && int.TryParse(parts[0], out int dx) && int.TryParse(parts[1], out int dy)
                && Math.Abs(dx) <= 1 && Math.Abs(dy) <= 1;
        }
        p["yellowBorderCenterDeltaPx"] = centerDelta;
        p["yellowBorderCenterAligned_le1px"] = centerOk;
        if (overlay?.TryGet("export") is Dictionary<string, object?> export)
        {
            p["exportSizeOk"] = (bool?)export["sizeOk"] == true;
        }
        else
        {
            p["exportSizeOk"] = false;
        }
        return p;
    }

    private void Finish()
    {
        if (_finished) return;
        _finished = true;
        _timer.Stop();
        _result["completedAt"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff");
        _result["durationMs"] = _clock.ElapsedMilliseconds;
        _result["eventsLog"] = _log;
        _result["pass"] = EvaluatePass();
        Program.WriteResult(_outDir, _tag, _result);
        Close();
    }
}
