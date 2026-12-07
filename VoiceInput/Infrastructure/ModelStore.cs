using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using PengchuanTray.VoiceInput.Domain;

namespace PengchuanTray.VoiceInput.Infrastructure;

/// <summary>
/// 模型仓库：解析目录、校验文件、按需下载解压、本地导入。
///
/// ## 只有一个下载源：自有 CDN（2026-12-07 用户决定）
/// 曾经同时支持「国内镜像 hf-mirror」兜底，已按要求删除：
/// 镜像上只有 2025-09-09「粤语增强」版，中英混说准确率明显劣于官方 2024-07-17
/// （实测：`function / async / unit` 被识别成「方UCTION / ASYNK / UNIQUE」），
/// 而且单流速度也不理想 —— 与其让用户拿到一个更差的模型，不如明确失败并给出指引。
///
/// 现在：只从 `voiceModelBaseUrl`（默认 `https://share.ailinkfree.com/t/models/`）
/// 下载整包 `sensevoice.tar.bz2` 与 `silero_vad.onnx`。
/// 下载失败时的正确做法是：检查 CDN 上是否已上传、或用「导入本地模型目录」。
///
/// 下载一律**并行分段**：单连接被限速到 0.02~0.5 MB/s，8 段并行实测可到 1.4~5.5 MB/s。
///
/// 模型不放安装包：228 MB 权重放进程序既拖慢分发也没必要，
/// 默认落在 D 盘（全局 §17），不可写时回落到应用数据目录。
/// </summary>
internal sealed class ModelStore : IModelStore
{
    /// <summary>CDN 上的整包文件名（tar.bz2，含 model.int8.onnx + tokens.txt）。</summary>
    private const string BundleFileName = "sensevoice.tar.bz2";

    /// <summary>CDN 上的 Silero VAD 文件名。</summary>
    private const string VadFileName = "silero_vad.onnx";

    /// <summary>识别必需的模型文件（相对模型目录）。</summary>
    private static readonly string[] RequiredFiles = { "model.int8.onnx", "tokens.txt" };

    private readonly string _root;
    private readonly string _modelDirectory;
    private readonly string _baseUrl;
    private readonly Action<string> _log;

    public ModelStore(string root, Action<string> log)
        : this(root, null, log)
    {
    }

    /// <param name="root">模型根目录（其下建 sensevoice-small\ 与 silero_vad.onnx）。</param>
    /// <param name="baseUrl">自有 CDN 前缀（以 / 结尾）；空则无法下载，只能本地导入。</param>
    public ModelStore(string root, string? baseUrl, Action<string> log)
    {
        _root = root;
        _modelDirectory = Path.Combine(root, "sensevoice-small");
        _baseUrl = string.IsNullOrWhiteSpace(baseUrl)
            ? string.Empty
            : (baseUrl.TrimEnd('/') + "/");
        _log = log;
    }

    public string ModelDirectory => _modelDirectory;

    /// <summary>Silero VAD 模型路径（与具体识别模型解耦）。缺失时只是不做静音裁剪。</summary>
    public string VadModelPath => Path.Combine(_root, VadFileName);

    public bool IsReady => MissingFiles.Count == 0;

    public IReadOnlyList<string> MissingFiles
    {
        get
        {
            var missing = new List<string>();
            foreach (var name in RequiredFiles)
            {
                var path = Path.Combine(_modelDirectory, name);
                // 模型文件不可能只有几 KB；过小的文件视为下载中断的残片
                if (!File.Exists(path) || new FileInfo(path).Length < 1024)
                {
                    missing.Add(name);
                }
            }
            return missing;
        }
    }

    /// <summary>判断某个目录是否直接就是一个可用的模型目录（用于「导入本地模型」）。</summary>
    public static bool LooksLikeModelFolder(string directory) =>
        RequiredFiles.All(name => File.Exists(Path.Combine(directory, name)));

    public async Task<bool> EnsureAsync(IProgress<double>? progress, CancellationToken ct)
    {
        if (IsReady)
        {
            await EnsureVadAsync(progress is null ? null : Sub(progress, 0.9, 0.1), ct).ConfigureAwait(false);
            return true;
        }

        if (_baseUrl.Length == 0)
        {
            _log("未配置语音模型下载源（voiceModelBaseUrl 为空）：请填写自有 CDN 地址，"
                + "或手动把 model.int8.onnx 与 tokens.txt 放进模型目录");
            return false;
        }

        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_modelDirectory);

        try
        {
            _log($"语音模型下载源：{_baseUrl}");

            var bundle = Path.Combine(_root, "_dl", BundleFileName);
            Directory.CreateDirectory(Path.GetDirectoryName(bundle)!);
            await DownloadAsync(_baseUrl + BundleFileName, bundle,
                progress is null ? null : Sub(progress, 0, 0.9), ct).ConfigureAwait(false);

            var extractDir = Path.Combine(_root, "_dl", "extract");
            if (Directory.Exists(extractDir))
            {
                Directory.Delete(extractDir, true);
            }
            Directory.CreateDirectory(extractDir);

            if (!RunTar(bundle, extractDir))
            {
                _log("模型解压失败：本机缺少可用的 tar.exe，请手动解压后把 "
                    + "model.int8.onnx 与 tokens.txt 放进模型目录");
                return false;
            }

            foreach (var name in RequiredFiles)
            {
                var found = Directory.EnumerateFiles(extractDir, name, SearchOption.AllDirectories)
                    .FirstOrDefault();
                if (found is null)
                {
                    _log($"模型包内未找到 {name}，请检查 CDN 上的 {BundleFileName} 是否完整");
                    return false;
                }
                File.Copy(found, Path.Combine(_modelDirectory, name), true);
            }
            try { Directory.Delete(extractDir, true); } catch { /* 清理失败不影响使用 */ }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log($"语音模型下载失败：{ex.GetType().Name}: {ex.Message}"
                + "（请检查 CDN 上是否已上传模型，或改用本地导入）");
            return false;
        }

        if (!IsReady)
        {
            _log($"模型文件仍不完整：{string.Join('、', MissingFiles)}");
            return false;
        }

        await EnsureVadAsync(progress is null ? null : Sub(progress, 0.95, 0.05), ct).ConfigureAwait(false);
        progress?.Report(1);
        _log($"语音模型就绪：{_modelDirectory}");
        return true;
    }

    /// <summary>下载 Silero VAD（失败只记日志，不阻断主流程）。</summary>
    private async Task EnsureVadAsync(IProgress<double>? progress, CancellationToken ct)
    {
        if (File.Exists(VadModelPath) && new FileInfo(VadModelPath).Length > 1024)
        {
            progress?.Report(1);
            return;
        }
        if (_baseUrl.Length == 0)
        {
            progress?.Report(1);
            return;
        }
        try
        {
            await DownloadAsync(_baseUrl + VadFileName, VadModelPath, progress, ct).ConfigureAwait(false);
            _log($"Silero VAD 就绪：{VadModelPath}");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // VAD 只是优化：缺失时识别仍可用，只是不做静音裁剪
            _log($"Silero VAD 下载失败（将跳过静音裁剪）：{ex.GetType().Name}: {ex.Message}");
        }
        progress?.Report(1);
    }

    /// <summary>把一个进度映射到 [from, from+span] 区间。</summary>
    private static IProgress<double> Sub(IProgress<double> inner, double from, double span) =>
        new Progress<double>(p => inner.Report(Math.Clamp(from + p * span, 0, 1)));

    /// <summary>
    /// 并行分段下载（2026-12-07 重写）。
    ///
    /// 为什么必须并行：单连接被 CDN 限速到 0.02~0.5 MB/s，228 MB 要几十分钟；
    /// 8 段并行实测聚合 1.4~5.5 MB/s。
    ///
    /// 断点续传粒度是**分片**：每个分片单独落盘为 &lt;目标&gt;.parts\NNN.part，
    /// 已完整的分片下次直接跳过；全部分片到齐后顺序合并。
    /// 服务端不支持 Range 或文件较小时退回单流。
    /// </summary>
    private static async Task DownloadAsync(string url, string destination,
        IProgress<double>? progress, CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("PengchuanTray/0.4.2");

        // 1) 探测总大小与是否支持分段
        long total;
        var supportsRange = false;
        using (var probe = new HttpRequestMessage(HttpMethod.Get, url))
        {
            probe.Headers.Range = new RangeHeaderValue(0, 0);
            using var response = await http.SendAsync(probe, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.PartialContent
                && response.Content.Headers.ContentRange?.Length is long length)
            {
                total = length;
                supportsRange = true;
            }
            else
            {
                response.EnsureSuccessStatusCode();
                total = response.Content.Headers.ContentLength ?? 0;
            }
        }

        if (File.Exists(destination) && total > 0 && new FileInfo(destination).Length == total)
        {
            progress?.Report(1);
            return;
        }

        if (!supportsRange || total <= 0 || total < 8 * 1024 * 1024)
        {
            await DownloadSingleAsync(http, url, destination, progress, ct).ConfigureAwait(false);
            return;
        }

        // 2) 分段并行
        const int chunks = 8;
        var chunkDir = destination + ".parts";
        Directory.CreateDirectory(chunkDir);
        var chunkSize = (long)Math.Ceiling(total / (double)chunks);
        var received = new long[chunks];
        var sync = new object();

        var tasks = new Task[chunks];
        for (var i = 0; i < chunks; i++)
        {
            var index = i;
            var start = index * chunkSize;
            var end = Math.Min(start + chunkSize - 1, total - 1);
            tasks[index] = Task.Run(async () =>
            {
                var partPath = Path.Combine(chunkDir, $"{index:D3}.part");
                var expected = end - start + 1;
                if (File.Exists(partPath) && new FileInfo(partPath).Length == expected)
                {
                    lock (sync) { received[index] = expected; }
                    return;
                }
                await DownloadChunkAsync(http, url, partPath, start, end, ct).ConfigureAwait(false);
                lock (sync) { received[index] = expected; }
            }, ct);
        }

        using var progressCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var reporter = Task.Run(async () =>
        {
            while (!progressCts.Token.IsCancellationRequested)
            {
                long sum;
                lock (sync) { sum = received.Sum(); }
                progress?.Report(Math.Clamp(sum / (double)total, 0, 1));
                try
                {
                    await Task.Delay(300, progressCts.Token).ConfigureAwait(false);
                }
                catch
                {
                    break;
                }
            }
        }, CancellationToken.None);

        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        finally
        {
            progressCts.Cancel();
            try { await reporter.ConfigureAwait(false); } catch { /* 取消即可 */ }
        }

        // 3) 合并（顺序写，保证与原始字节序一致）
        await using (var output = new FileStream(destination, FileMode.Create, FileAccess.Write,
                         FileShare.None, 1 << 20, useAsync: true))
        {
            for (var i = 0; i < chunks; i++)
            {
                var partPath = Path.Combine(chunkDir, $"{i:D3}.part");
                await using var input = new FileStream(partPath, FileMode.Open, FileAccess.Read,
                    FileShare.Read, 1 << 20, useAsync: true);
                await input.CopyToAsync(output, ct).ConfigureAwait(false);
            }
        }

        try { Directory.Delete(chunkDir, true); } catch { /* 清理失败不影响使用 */ }
        progress?.Report(1);
    }

    /// <summary>下载单个分片，失败自动重试（最多 4 次）。</summary>
    private static async Task DownloadChunkAsync(HttpClient http, string url, string partPath,
        long start, long end, CancellationToken ct)
    {
        var expected = end - start + 1;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Range = new RangeHeaderValue(start, end);
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                    .ConfigureAwait(false);
                response.EnsureSuccessStatusCode();

                await using (var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
                await using (var target = new FileStream(partPath, FileMode.Create, FileAccess.Write,
                                 FileShare.None, 81920, useAsync: true))
                {
                    await source.CopyToAsync(target, ct).ConfigureAwait(false);
                }

                var actual = new FileInfo(partPath).Length;
                if (actual == expected)
                {
                    return;
                }
                throw new IOException($"分片长度不符（{actual}/{expected}）");
            }
            catch when (attempt < 4 && !ct.IsCancellationRequested)
            {
                await Task.Delay(500 * attempt, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>单流下载（服务端不支持 Range 或文件很小时的兜底），支持整文件级续传。</summary>
    private static async Task DownloadSingleAsync(HttpClient http, string url, string destination,
        IProgress<double>? progress, CancellationToken ct)
    {
        var existing = File.Exists(destination) ? new FileInfo(destination).Length : 0;
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (existing > 0)
        {
            request.Headers.Range = new RangeHeaderValue(existing, null);
        }
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            progress?.Report(1);
            return;
        }
        response.EnsureSuccessStatusCode();

        var append = existing > 0 && response.StatusCode == HttpStatusCode.PartialContent;
        if (!append)
        {
            existing = 0;
        }
        var total = (response.Content.Headers.ContentLength ?? 0) + existing;

        await using var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var target = new FileStream(destination, append ? FileMode.Append : FileMode.Create,
            FileAccess.Write, FileShare.None, 81920, useAsync: true);

        var buffer = new byte[81920];
        var read = existing;
        while (true)
        {
            var n = await source.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (n <= 0)
            {
                break;
            }
            await target.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
            read += n;
            if (total > 0)
            {
                progress?.Report(Math.Clamp(read / (double)total, 0, 1));
            }
        }
    }

    /// <summary>
    /// 用系统自带 bsdtar 解压 tar.bz2。Windows 10 1803+ 自带 tar.exe，
    /// 不引第三方解压库（bz2 支持需要 libarchive，.NET 内置库不支持）。
    /// </summary>
    private bool RunTar(string archive, string destination)
    {
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = "tar.exe",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
            };
            startInfo.ArgumentList.Add("-xjf");
            startInfo.ArgumentList.Add(archive);
            startInfo.ArgumentList.Add("-C");
            startInfo.ArgumentList.Add(destination);

            using var process = Process.Start(startInfo);
            if (process is null)
            {
                return false;
            }
            var stderr = process.StandardError.ReadToEnd();
            process.WaitForExit(10 * 60 * 1000);
            if (process.ExitCode != 0)
            {
                _log($"tar 解压失败（exit={process.ExitCode}）：{stderr}");
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            _log($"tar 解压异常：{ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }
}
