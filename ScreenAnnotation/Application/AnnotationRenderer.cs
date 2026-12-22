using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using PengchuanTray.ScreenAnnotation.Domain;

namespace PengchuanTray.ScreenAnnotation.Application;

/// <summary>
/// 图元渲染器：屏幕覆盖层、导出裁剪图、面板缩略图共用同一份绘制逻辑，保证所见即所得。
/// 线宽、箭头头部尺寸按「目标画布像素」计，缩小时不会跟着文档坐标一起缩没。
/// </summary>
internal static class AnnotationRenderer
{
    /// <summary>线宽（目标画布像素）：规范中的 3px。</summary>
    public const float StrokeWidth = 3f;

    /// <summary>箭头头部长度（目标画布像素）。</summary>
    public const float ArrowHeadLength = 14f;

    /// <summary>箭头头部与箭杆的夹角（度）。</summary>
    public const float ArrowHeadAngleDeg = 28f;

    /// <summary>裁剪图外扩的内边距（规范 §⑨：8–16px，取 12px）。</summary>
    public const int CropPadding = 12;

    /// <summary>画一个图元。offset 为文档原点映射到目标画布的平移，scale 为文档→目标缩放。</summary>
    public static void DrawShape(Graphics g, AnnotationShape shape, float offsetX, float offsetY, float scale)
    {
        var pts = shape.PointList();
        if (pts.Count == 0)
        {
            return;
        }
        var color = AnnotationPalette.ToColor(shape.Color);
        var mapped = new List<PointF>(pts.Count);
        foreach (var p in pts)
        {
            mapped.Add(new PointF(offsetX + p.X * scale, offsetY + p.Y * scale));
        }
        using var pen = new Pen(color, StrokeWidth)
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
            LineJoin = LineJoin.Round
        };
        switch (shape.Kind)
        {
            case AnnotationShapeKind.Rect:
                if (mapped.Count < 2)
                {
                    return;
                }
                var r = Normalize(mapped[0], mapped[^1]);
                g.DrawRectangle(pen, r.X, r.Y, r.Width, r.Height);
                break;
            case AnnotationShapeKind.Arrow:
                if (mapped.Count < 2)
                {
                    return;
                }
                DrawArrow(g, pen, mapped[0], mapped[^1]);
                break;
            default:
                if (mapped.Count == 1)
                {
                    // 单点（极短笔画）：画一个圆点，保证可见
                    using var brush = new SolidBrush(color);
                    g.FillEllipse(brush, mapped[0].X - StrokeWidth / 2, mapped[0].Y - StrokeWidth / 2, StrokeWidth, StrokeWidth);
                }
                else if (mapped.Count == 2)
                {
                    g.DrawLine(pen, mapped[0], mapped[1]);
                }
                else
                {
                    g.DrawLines(pen, mapped.ToArray());
                }
                break;
        }
    }

    /// <summary>画一组图元（同一个标记的笔迹）。</summary>
    public static void DrawShapes(Graphics g, IEnumerable<AnnotationShape> shapes, float offsetX, float offsetY, float scale)
    {
        foreach (var shape in shapes)
        {
            DrawShape(g, shape, offsetX, offsetY, scale);
        }
    }

    /// <summary>合成批注图：原尺寸底图叠加全部标记（不含覆盖层工具条），供完成后的自动注入使用。</summary>
    public static Bitmap RenderComposite(Bitmap source, IEnumerable<AnnotationMark> marks)
    {
        var bmp = new Bitmap(source.Width, source.Height, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.NearestNeighbor;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        // 必须按像素矩形 1:1 贴底图，不能用 DrawImageUnscaled：后者按「物理尺寸」（像素/DPI）绘制。
        // 原图由批注线程（PMv2，144 DPI）产出，合成在托盘 UI 线程（DPI-Unaware，新位图默认 96 DPI）执行，
        // 会被缩成 2/3（1920x1200 → 1280x800），右下留透明灰边，而标记仍按原文档坐标绘制，
        // 相对内容往右下偏移。显式像素矩形不依赖位图 DPI 元数据。
        g.DrawImage(source, new Rectangle(0, 0, source.Width, source.Height), 0, 0, source.Width, source.Height, GraphicsUnit.Pixel);
        foreach (var mark in marks)
        {
            DrawShapes(g, mark.Shapes, 0f, 0f, 1f);
        }
        return bmp;
    }

    /// <summary>把一个标记（原图裁剪区 + 该标记笔迹）渲染成独立位图，供导出与缩略图使用。</summary>
    public static Bitmap RenderMarkCrop(Bitmap source, AnnotationMark mark, int padding = CropPadding)
    {
        var crop = ComputeCropRect(source, mark, padding);
        var bmp = new Bitmap(crop.Width, crop.Height, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.NearestNeighbor;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        g.DrawImage(source, new Rectangle(0, 0, crop.Width, crop.Height), crop.X, crop.Y, crop.Width, crop.Height, GraphicsUnit.Pixel);
        DrawShapes(g, mark.Shapes, -crop.X, -crop.Y, 1f);
        return bmp;
    }

    /// <summary>计算标记的裁剪矩形（原图坐标，含内边距并夹在原图范围内）。</summary>
    public static Rectangle ComputeCropRect(Bitmap source, AnnotationMark mark, int padding)
    {
        var bounds = mark.Bounds();
        Rectangle crop;
        if (bounds.Width <= 0 && bounds.Height <= 0)
        {
            // 纯语音标记（还没有笔迹）：裁原图中心一块，避免出现 0 尺寸图片
            var w = Math.Min(source.Width, 240);
            var h = Math.Min(source.Height, 160);
            crop = new Rectangle((source.Width - w) / 2, (source.Height - h) / 2, w, h);
        }
        else
        {
            crop = Rectangle.Round(RectangleF.Inflate(bounds, padding, padding));
            crop = Rectangle.Intersect(crop, new Rectangle(0, 0, source.Width, source.Height));
        }
        if (crop.Width <= 0 || crop.Height <= 0)
        {
            crop = new Rectangle(0, 0, source.Width, source.Height);
        }
        return crop;
    }

    private static void DrawArrow(Graphics g, Pen pen, PointF start, PointF end)
    {
        float dx = end.X - start.X;
        float dy = end.Y - start.Y;
        var len = MathF.Sqrt(dx * dx + dy * dy);
        if (len < 1f)
        {
            return;
        }
        g.DrawLine(pen, start, end);
        var head = Math.Clamp(len * 0.5f, 6f, ArrowHeadLength);
        var baseAngle = MathF.Atan2(dy, dx);
        var spread = ArrowHeadAngleDeg * MathF.PI / 180f;
        foreach (var sign in new[] { -1f, 1f })
        {
            var a = baseAngle + MathF.PI + sign * spread;
            g.DrawLine(pen, end, new PointF(end.X + head * MathF.Cos(a), end.Y + head * MathF.Sin(a)));
        }
    }

    private static RectangleF Normalize(PointF a, PointF b)
    {
        var x = Math.Min(a.X, b.X);
        var y = Math.Min(a.Y, b.Y);
        return new RectangleF(x, y, Math.Abs(b.X - a.X), Math.Abs(b.Y - a.Y));
    }
}
