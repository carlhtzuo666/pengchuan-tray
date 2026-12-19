using System.Drawing.Imaging;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using PengchuanTray.ScreenAnnotation.Application;
using PengchuanTray.ScreenAnnotation.Domain;

namespace PengchuanTray.ScreenAnnotation.Infrastructure;

/// <summary>
/// 批注素材落盘：&lt;saveDir&gt;\&lt;id&gt;\{original.png|long.png, mark-01.png…, 说明.md, metadata.json}，
/// 根目录另有汇总的「批注合集.md」。素材只保存在本机，不上传（FR-61）。
/// </summary>
internal sealed class AnnotationStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private readonly AppSettings _settings;

    public AnnotationStore(AppSettings settings)
    {
        _settings = settings;
    }

    /// <summary>素材根目录（设置里可改；默认 数据目录\screen-annotations）。</summary>
    public string RootDir => _settings.ResolvedScreenAnnotationDir;

    /// <summary>素材子目录的绝对路径。</summary>
    public string DocumentDir(string id) => Path.Combine(RootDir, id);

    /// <summary>保存一次批注会话并刷新合集。失败时抛异常，由调用方转成「批注素材保存失败」气泡。</summary>
    public string Save(AnnotationDocument doc, Bitmap original)
    {
        Directory.CreateDirectory(RootDir);
        var dir = Path.Combine(RootDir, doc.Id);
        Directory.CreateDirectory(dir);
        original.Save(Path.Combine(dir, doc.OriginalPath), ImageFormat.Png);
        foreach (var mark in doc.Marks)
        {
            var name = $"mark-{mark.Index:00}.png";
            using (var crop = AnnotationRenderer.RenderMarkCrop(original, mark))
            {
                crop.Save(Path.Combine(dir, name), ImageFormat.Png);
            }
            mark.CropPath = name;
        }
        File.WriteAllText(Path.Combine(dir, "说明.md"), MarkdownExporter.BuildDocument(doc), Utf8NoBom);
        File.WriteAllText(Path.Combine(dir, "metadata.json"), JsonSerializer.Serialize(doc, JsonOptions), Utf8NoBom);
        WriteBatchManifest();
        return dir;
    }

    /// <summary>列出全部素材（最新在前）；损坏的 metadata 跳过，不影响其它素材。</summary>
    public List<AnnotationDocument> List()
    {
        var result = new List<AnnotationDocument>();
        try
        {
            if (!Directory.Exists(RootDir))
            {
                return result;
            }
            foreach (var dir in Directory.GetDirectories(RootDir))
            {
                var meta = Path.Combine(dir, "metadata.json");
                if (!File.Exists(meta))
                {
                    continue;
                }
                try
                {
                    var doc = JsonSerializer.Deserialize<AnnotationDocument>(File.ReadAllText(meta, Encoding.UTF8), JsonOptions);
                    if (doc is null)
                    {
                        continue;
                    }
                    if (string.IsNullOrWhiteSpace(doc.Id))
                    {
                        doc.Id = Path.GetFileName(dir);
                    }
                    result.Add(doc);
                }
                catch
                {
                    // 损坏的素材目录跳过
                }
            }
        }
        catch
        {
            // 根目录不可读时按空列表处理
        }
        return result.OrderByDescending(d => d.CreatedAt).ToList();
    }

    public AnnotationDocument? Get(string id) => List().FirstOrDefault(d => d.Id == id);

    /// <summary>删除一张素材（按 id 删除整个子目录）。</summary>
    public void Delete(string id)
    {
        var dir = DocumentDir(id);
        if (Directory.Exists(dir))
        {
            Directory.Delete(dir, true);
        }
        WriteBatchManifest();
    }

    /// <summary>清空全部素材（根目录下的全部内容，包括无 metadata 的残留）。</summary>
    public void Clear()
    {
        if (Directory.Exists(RootDir))
        {
            Directory.Delete(RootDir, true);
        }
        Directory.CreateDirectory(RootDir);
        WriteBatchManifest();
    }

    /// <summary>
    /// 按设置清理旧素材：ScreenAnnotationAutoCleanDays 为 7 / 30 时删除早于该天数的素材，0 表示不清理。
    /// 返回删除条数。
    /// </summary>
    public int ApplyAutoClean()
    {
        var days = _settings.ScreenAnnotationAutoCleanDays;
        if (days <= 0)
        {
            return 0;
        }
        var cutoff = DateTime.Now.AddDays(-days);
        var removed = 0;
        foreach (var doc in List())
        {
            if (doc.CreatedAt >= cutoff)
            {
                continue;
            }
            try
            {
                Directory.Delete(DocumentDir(doc.Id), true);
                removed++;
            }
            catch
            {
                // 单个目录被占用则跳过，下次再清
            }
        }
        if (removed > 0)
        {
            WriteBatchManifest();
        }
        return removed;
    }

    /// <summary>重新生成根目录「批注合集.md」；没有素材时删除该文件。</summary>
    public void WriteBatchManifest()
    {
        try
        {
            var root = RootDir;
            Directory.CreateDirectory(root);
            var path = Path.Combine(root, "批注合集.md");
            var docs = List();
            if (docs.Count == 0)
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
                return;
            }
            File.WriteAllText(path, MarkdownExporter.BuildBatch(docs), Utf8NoBom);
        }
        catch
        {
            // 合集刷新失败不影响单条素材已落盘
        }
    }

    /// <summary>生成新的素材编号：yyyyMMdd-HHmmss-xxxx（后四位随机十六进制，避免同秒冲突）。</summary>
    public static string NewId() => $"{DateTime.Now:yyyyMMdd-HHmmss}-{Random.Shared.Next(0x10000):x4}";
}
