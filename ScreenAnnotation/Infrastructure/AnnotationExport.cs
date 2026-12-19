using System.Collections.Specialized;
using System.Drawing;
using System.IO.Compression;
using System.Text;
using System.Windows.Forms;
using PengchuanTray.ScreenAnnotation.Application;
using PengchuanTray.ScreenAnnotation.Domain;

namespace PengchuanTray.ScreenAnnotation.Infrastructure;

/// <summary>
/// 批注素材导出兜底（UI 规范 v1 §⑥⑦）：复制图片 / 复制说明 / 打包 zip / 拖出文件清单。
/// 只做纯工具动作，不持有窗口状态：剪贴板被占用时短暂重试，仍失败返回 false，由调用方转「复制失败」气泡。
/// </summary>
internal static class AnnotationExport
{
    private const int ClipboardRetryCount = 3;
    private const int ClipboardRetryIntervalMs = 50;

    /// <summary>读一张位图并复制到内存（不占文件锁）；失败返回 null。</summary>
    public static Bitmap? LoadBitmap(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var tmp = new Bitmap(fs);
            return new Bitmap(tmp);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 解析「当前图片」路径：优先指定标记的裁剪图，其次首标记裁剪图，最后原图（未加标记的素材）。
    /// </summary>
    public static string? ResolveImagePath(AnnotationStore store, AnnotationDocument doc, int? markIndex = null)
    {
        var dir = store.DocumentDir(doc.Id);
        if (markIndex.HasValue)
        {
            var mark = doc.Marks.FirstOrDefault(m => m.Index == markIndex.Value);
            var crop = CropPathOf(dir, mark);
            if (crop is not null)
            {
                return crop;
            }
        }
        foreach (var mark in doc.Marks)
        {
            var crop = CropPathOf(dir, mark);
            if (crop is not null)
            {
                return crop;
            }
        }
        var original = Path.Combine(dir, doc.OriginalPath);
        return File.Exists(original) ? original : null;
    }

    /// <summary>取某标记的裁剪图绝对路径；mark.CropPath 未记时按索引约定找 mark-NN.png。</summary>
    public static string? CropPathOf(string dir, AnnotationMark? mark)
    {
        if (mark is null)
        {
            return null;
        }
        var name = string.IsNullOrWhiteSpace(mark.CropPath) ? $"mark-{mark.Index:00}.png" : mark.CropPath!;
        var path = Path.Combine(dir, name);
        return File.Exists(path) ? path : null;
    }

    /// <summary>复制图片（Bitmap 格式）到剪贴板；成功返回 true。</summary>
    public static bool CopyImage(AnnotationStore store, AnnotationDocument doc, int? markIndex = null)
    {
        var path = ResolveImagePath(store, doc, markIndex);
        if (path is null)
        {
            return false;
        }
        using var bmp = LoadBitmap(path);
        if (bmp is null)
        {
            return false;
        }
        return TryClipboard(() => Clipboard.SetImage(bmp));
    }

    /// <summary>素材说明文字：优先读已落盘的 说明.md，缺文件时按文档模型重建。</summary>
    public static string BuildNoteText(AnnotationStore store, AnnotationDocument doc)
    {
        var path = Path.Combine(store.DocumentDir(doc.Id), "说明.md");
        try
        {
            if (File.Exists(path))
            {
                return File.ReadAllText(path);
            }
        }
        catch
        {
            // 读取失败退回模型重建
        }
        return MarkdownExporter.BuildDocument(doc);
    }

    /// <summary>复制说明文字（UnicodeText）到剪贴板；成功返回 true。</summary>
    public static bool CopyNote(AnnotationStore store, AnnotationDocument doc)
    {
        var text = BuildNoteText(store, doc);
        return TryClipboard(() => Clipboard.SetText(text, TextDataFormat.UnicodeText));
    }

    /// <summary>
    /// 打包 zip：把 说明.md、原图、全部 mark-NN.png 压进 &lt;RootDir&gt;\.exports\&lt;id&gt;.zip（D 盘素材目录下）。
    /// 返回 zip 绝对路径；失败返回 null。
    /// </summary>
    public static string? MakeZip(AnnotationStore store, AnnotationDocument doc)
    {
        try
        {
            var dir = store.DocumentDir(doc.Id);
            var exportDir = Path.Combine(store.RootDir, ".exports");
            Directory.CreateDirectory(exportDir);
            var zipPath = Path.Combine(exportDir, doc.Id + ".zip");
            if (File.Exists(zipPath))
            {
                File.Delete(zipPath);
            }
            using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                var notePath = Path.Combine(dir, "说明.md");
                if (File.Exists(notePath))
                {
                    zip.CreateEntryFromFile(notePath, "说明.md", CompressionLevel.Optimal);
                }
                else
                {
                    var entry = zip.CreateEntry("说明.md", CompressionLevel.Optimal);
                    using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
                    writer.Write(MarkdownExporter.BuildDocument(doc));
                }
                var original = Path.Combine(dir, doc.OriginalPath);
                if (File.Exists(original))
                {
                    zip.CreateEntryFromFile(original, doc.OriginalPath, CompressionLevel.NoCompression);
                }
                foreach (var mark in doc.Marks)
                {
                    var name = string.IsNullOrWhiteSpace(mark.CropPath) ? $"mark-{mark.Index:00}.png" : mark.CropPath!;
                    var path = Path.Combine(dir, name);
                    if (File.Exists(path))
                    {
                        zip.CreateEntryFromFile(path, name, CompressionLevel.NoCompression);
                    }
                }
            }
            return zipPath;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>打包 zip 并把 zip 文件写入剪贴板（FileDrop 格式，供只收单文件的窗口粘贴）。</summary>
    public static bool CopyZip(AnnotationStore store, AnnotationDocument doc, out string? zipPath)
    {
        zipPath = MakeZip(store, doc);
        if (zipPath is null)
        {
            return false;
        }
        var path = zipPath;
        return TryClipboard(() => Clipboard.SetFileDropList(new StringCollection { path }));
    }

    /// <summary>拖出给资源管理器/聊天窗的文件清单：说明.md → 各标记裁剪图 → 原图（存在的才带）。</summary>
    public static string[] DragFiles(AnnotationStore store, AnnotationDocument doc)
    {
        var dir = store.DocumentDir(doc.Id);
        var files = new List<string>();
        var note = Path.Combine(dir, "说明.md");
        if (File.Exists(note))
        {
            files.Add(note);
        }
        foreach (var mark in doc.Marks)
        {
            var crop = CropPathOf(dir, mark);
            if (crop is not null)
            {
                files.Add(crop);
            }
        }
        var original = Path.Combine(dir, doc.OriginalPath);
        if (File.Exists(original))
        {
            files.Add(original);
        }
        return files.ToArray();
    }

    /// <summary>构造拖出用的 FileDrop 数据对象；没有任何文件时返回 null。</summary>
    public static DataObject? BuildDragData(AnnotationStore store, AnnotationDocument doc)
    {
        var files = DragFiles(store, doc);
        return files.Length == 0 ? null : new DataObject(DataFormats.FileDrop, files);
    }

    /// <summary>调剪贴板 API，被其他程序占用时短暂重试。</summary>
    private static bool TryClipboard(Action action)
    {
        for (var i = 0; i < ClipboardRetryCount; i++)
        {
            try
            {
                action();
                return true;
            }
            catch (System.Runtime.InteropServices.ExternalException)
            {
                Thread.Sleep(ClipboardRetryIntervalMs);
            }
            catch (ThreadStateException)
            {
                Thread.Sleep(ClipboardRetryIntervalMs);
            }
            catch
            {
                return false;
            }
        }
        return false;
    }
}
