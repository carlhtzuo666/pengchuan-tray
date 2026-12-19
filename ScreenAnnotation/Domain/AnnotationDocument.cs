namespace PengchuanTray.ScreenAnnotation.Domain;

/// <summary>
/// 一次批注会话的文档模型（metadata.json 的序列化形态）。
/// 素材目录结构：&lt;id&gt;\{original.png 或 long.png, mark-01.png…, 说明.md, metadata.json}。
/// </summary>
internal sealed class AnnotationDocument
{
    /// <summary>素材编号：yyyyMMdd-HHmmss-xxxx（同时是子目录名）。</summary>
    public string Id { get; set; } = string.Empty;

    public DateTime CreatedAt { get; set; } = DateTime.Now;

    /// <summary>素材种类：Screenshot 或 LongScreenshot。</summary>
    public string SourceKind { get; set; } = "Screenshot";

    /// <summary>说明里展示的来源称呼：区域截图 / 全屏截图 / 长截图。</summary>
    public string SourceLabel { get; set; } = "区域截图";

    public int PixelWidth { get; set; }

    public int PixelHeight { get; set; }

    /// <summary>原图相对文件名（original.png / long.png）。</summary>
    public string OriginalPath { get; set; } = "original.png";

    public List<AnnotationMark> Marks { get; set; } = new();
}
