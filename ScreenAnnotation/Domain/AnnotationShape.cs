using System.Drawing;

namespace PengchuanTray.ScreenAnnotation.Domain;

/// <summary>图元种类（序列化用的字符串常量）。</summary>
internal static class AnnotationShapeKind
{
    public const string Stroke = "stroke";
    public const string Rect = "rect";
    public const string Arrow = "arrow";
}

/// <summary>
/// 单个图元。坐标一律是源图物理像素（与显示器物理分辨率同尺度），
/// 便于导出裁剪图时按 1:1 渲染。笔画按点序列，矩形按两对角点，箭头按头尾两点。
/// </summary>
internal sealed class AnnotationShape
{
    public string Kind { get; set; } = AnnotationShapeKind.Stroke;

    public string Color { get; set; } = AnnotationPalette.Red;

    /// <summary>扁平点坐标：x0, y0, x1, y1, ...</summary>
    public double[] Points { get; set; } = Array.Empty<double>();

    public string? Text { get; set; }

    public AnnotationShape Clone() => new()
    {
        Kind = Kind,
        Color = Color,
        Points = (double[])Points.Clone(),
        Text = Text
    };

    /// <summary>由点序列构造图元（拷贝坐标，不持有外部集合）。</summary>
    public static AnnotationShape Create(string kind, string color, IEnumerable<PointF> points)
    {
        var list = points.ToList();
        var flat = new double[list.Count * 2];
        for (var i = 0; i < list.Count; i++)
        {
            flat[i * 2] = list[i].X;
            flat[i * 2 + 1] = list[i].Y;
        }
        return new AnnotationShape { Kind = kind, Color = color, Points = flat };
    }

    /// <summary>把扁平数组还原成点列表。</summary>
    public List<PointF> PointList()
    {
        var pts = new List<PointF>(Points.Length / 2);
        for (var i = 0; i + 1 < Points.Length; i += 2)
        {
            pts.Add(new PointF((float)Points[i], (float)Points[i + 1]));
        }
        return pts;
    }

    /// <summary>图元包围盒（文档坐标）；无边时返回空矩形。</summary>
    public RectangleF Bounds()
    {
        var pts = PointList();
        if (pts.Count == 0)
        {
            return RectangleF.Empty;
        }
        float minX = pts[0].X, maxX = pts[0].X, minY = pts[0].Y, maxY = pts[0].Y;
        for (var i = 1; i < pts.Count; i++)
        {
            minX = Math.Min(minX, pts[i].X);
            maxX = Math.Max(maxX, pts[i].X);
            minY = Math.Min(minY, pts[i].Y);
            maxY = Math.Max(maxY, pts[i].Y);
        }
        return new RectangleF(minX, minY, maxX - minX, maxY - minY);
    }
}
