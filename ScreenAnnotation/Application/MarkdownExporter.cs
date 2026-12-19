using System.Text;
using PengchuanTray.ScreenAnnotation.Domain;

namespace PengchuanTray.ScreenAnnotation.Application;

/// <summary>「说明.md / 批注合集.md」文本生成（模板见 UI 规范 §⑥ 与移植方案）。</summary>
internal static class MarkdownExporter
{
    /// <summary>生成单个素材的「说明.md」。linkPrefix 用于批量合集里给图片链接加「素材编号/」前缀。</summary>
    public static string BuildDocument(AnnotationDocument doc, string linkPrefix = "")
    {
        var sb = new StringBuilder();
        sb.AppendLine("# 屏幕批注说明");
        sb.AppendLine();
        sb.AppendLine($"- 时间：{doc.CreatedAt:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"- 来源：{doc.SourceLabel}（物理像素 {doc.PixelWidth}×{doc.PixelHeight}）");
        sb.AppendLine($"- 标记数：{doc.Marks.Count}");
        if (doc.Marks.Count == 0)
        {
            sb.AppendLine();
            sb.AppendLine("（本次截图未添加标记）");
            return sb.ToString();
        }
        foreach (var mark in doc.Marks)
        {
            var cropName = string.IsNullOrWhiteSpace(mark.CropPath) ? $"mark-{mark.Index:00}.png" : mark.CropPath!;
            sb.AppendLine();
            sb.AppendLine($"## 标记 {mark.Index}");
            sb.AppendLine($"![标记 {mark.Index}]({linkPrefix}{cropName})");
            sb.AppendLine($"说明：{Flatten(mark.Note)}");
        }
        return sb.ToString();
    }

    /// <summary>根目录「批注合集.md」：把全部素材的说明汇总到一份文件（顺序与传入一致）。</summary>
    public static string BuildBatch(IReadOnlyList<AnnotationDocument> docs)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# 批注合集");
        sb.AppendLine();
        sb.AppendLine($"- 生成时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"- 素材数：{docs.Count}");
        for (var i = 0; i < docs.Count; i++)
        {
            var doc = docs[i];
            sb.AppendLine();
            sb.AppendLine($"## 素材 {i + 1}（{doc.Id}）");
            sb.AppendLine();
            sb.AppendLine($"- 时间：{doc.CreatedAt:yyyy-MM-dd HH:mm:ss}");
            sb.AppendLine($"- 来源：{doc.SourceLabel}（物理像素 {doc.PixelWidth}×{doc.PixelHeight}）");
            foreach (var mark in doc.Marks)
            {
                var cropName = string.IsNullOrWhiteSpace(mark.CropPath) ? $"mark-{mark.Index:00}.png" : mark.CropPath!;
                sb.AppendLine();
                sb.AppendLine($"### 标记 {mark.Index}");
                sb.AppendLine($"![标记 {mark.Index}]({doc.Id}/{cropName})");
                sb.AppendLine($"说明：{Flatten(mark.Note)}");
            }
        }
        return sb.ToString();
    }

    /// <summary>说明文字落进 Markdown 单行：换行压成空格，避免破坏列表结构。</summary>
    private static string Flatten(string? note)
    {
        if (string.IsNullOrEmpty(note))
        {
            return "（无）";
        }
        return note.Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ').Trim();
    }
}
