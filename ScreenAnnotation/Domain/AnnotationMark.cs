using System.Drawing;

namespace PengchuanTray.ScreenAnnotation.Domain;

/// <summary>
/// 一个标记：一次落笔（一笔/一个矩形/一个箭头）及其说明文字与导出裁剪图。
/// 一笔即一个标记，不再按位置聚合（UI 规范 §④）。
/// </summary>
internal sealed class AnnotationMark
{
    /// <summary>从 1 开始的序号（面板徽标、说明文字、裁剪图文件名都用它）。</summary>
    public int Index { get; set; }

    public List<AnnotationShape> Shapes { get; set; } = new();

    public string Note { get; set; } = string.Empty;

    /// <summary>裁剪图相对素材目录的文件名，如 mark-01.png；未落盘前为 null。</summary>
    public string? CropPath { get; set; }

    public AnnotationMark Clone() => new()
    {
        Index = Index,
        Shapes = Shapes.Select(s => s.Clone()).ToList(),
        Note = Note,
        CropPath = CropPath
    };

    /// <summary>本标记全部笔迹的并集包围盒（文档坐标）；无笔迹返回空矩形。</summary>
    public RectangleF Bounds()
    {
        var hasAny = false;
        var result = RectangleF.Empty;
        foreach (var shape in Shapes)
        {
            var b = shape.Bounds();
            if (b.Width == 0 && b.Height == 0 && b.X == 0 && b.Y == 0)
            {
                continue;
            }
            result = hasAny ? RectangleF.Union(result, b) : b;
            hasAny = true;
        }
        return result;
    }
}
