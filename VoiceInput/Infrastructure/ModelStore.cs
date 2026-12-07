using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using PengchuanTray.VoiceInput.Domain;

namespace PengchuanTray.VoiceInput.Infrastructure;

/// <summary>
/// 模型仓库：解析目录、校验文件、按需下载解压、导入本地目录。
///
/// 下载源只有 GitHub Releases（实测本机 0.55 MB/s，官方包 155 MB 约 5 分钟；
/// HuggingFace 与 hf-mirror 在本机网络返回 401，不可用）。
/// 下载支持断点续传（Range），失败可重试而不用从头再来。
///
/// 模型不放 MSIX 包内：234 MB 的权重塞进安装包既拖慢更新也没必要。
/// 默认落在 D 盘（全局 §17），不可写时回落到应用数据目录。
/// </summary>
internal sealed class ModelStore : IModelStore
{
    /// <summary>官方打包资源（tar.bz2，含 model.int8.onnx + tokens.txt + 示例音频）。</summary>
    private const string BundleUrl =
        "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/sherpa-onnx-sense-voice-zh-en-ja-ko-yue-int8-2024-07-17.tar.bz2";

    /// <summary>Silero VAD 模型（2.3 MB），与主模型分开下载，缺失时只是不做静音裁剪。</summary>
    private const string VadUrl =
        "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/silero_vad.onnx";

    /// <summary>识别必需的模型文件（相对模型目录）。</summary>
    private static readonly string[] RequiredFiles = { "model.int8.onnx", "tokens.txt" };

    private readonly string _root;
    private readonly string _modelDirectory;
    private readonly Action<string> _log;

    public ModelStore(string root, Action<string> log)
    {
        _root = root;
        _modelDirectory = Path.Combine(root, "sensevoice-small");
        _log = log;
    }

    public string ModelDirectory => _modelDirectory;

    /// <summary>Silero VAD 模型路径（放在模型根目录下，与具体识别模型解耦）。</summary>
    public string VadModelPath => Path.Combine(_root, "silero_vad.onnx");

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
            await EnsureVadAsync(progress is null ? null : new Progress<double>(p => progress.Report(0.9 + p * 0.1)), ct)
                .ConfigureAwait(false);
            return true;
        }

        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_modelDirectory);

        var bundle = Path.Combine(_root, "_dl", "sensevoice.tar.bz2");
        Directory.CreateDirectory(Path.GetDirectoryName(bundle)!);

        _log($"开始下载 SenseVoice 模型（{bundle}）");
        await DownloadAsync(BundleUrl, bundle, progress is null ? null : new Progress<double>(p => progress.Report(p * 0.85)), ct)
            .ConfigureAwait(false);

        var extractDir = Path.Combine(_root, "_dl", "extract");
        if (Directory.Exists(extractDir))
        {
            Directory.Delete(extractDir, true);
        }
        Directory.CreateDirectory(extractDir);

        if (!RunTar(bundle, extractDir))
        {
            _log("模型解压失败：本机缺少可用的 tar.exe，请手动解压后导入模型目录");
            return false;
        }

        foreach (var name in RequiredFiles)
        {
            var found = Directory.EnumerateFiles(extractDir, name, SearchOption.AllDirectories).FirstOrDefault();
            if (found is null)
            {
                _log($"模型包内未找到 {name}");
                return false;
            }
            File.Copy(found, Path.Combine(_modelDirectory, name), true);
        }

        try { Directory.Delete(extractDir, true); } catch { /* 清理失败不影响使用 */ }

        progress?.Report(0.95);
        await EnsureVadAsync(progress is null ? null : new Progress<double>(p => progress.Report(0.95 + p * 0.05)), ct)
            .ConfigureAwait(false);
        progress?.Report(1);

        _log($"SenseVoice 模型就绪：{_modelDirectory}");
        return IsReady;
    }

    /// <summary>下载 Silero VAD（失败只记日志，不阻断主流程）。</summary>
    private async Task EnsureVadAsync(IProgress<double>? progress, CancellationToken ct)
    {
        if (File.Exists(VadModelPath) && new FileInfo(VadModelPath).Length > 1024)
        {
            progress?.Report(1);
            return;
        }
        try
        {
            await DownloadAsync(VadUrl, VadModelPath, progress, ct).ConfigureAwait(false);
            _log($"Silero VAD 就绪：{VadModelPath}");
        }
        catch (Exception ex)
        {
            _log($"Silero VAD 下载失败（将跳过静音裁剪）：{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// 带断点续传的下载。目标文件已存在时用 Range 从断点继续；
    /// 服务端不支持 Range（返回 200 而非 206）时自动退回整包重下。
    /// </summary>
    private static async Task DownloadAsync(string url, string destination, IProgress<double>? progress, CancellationToken ct)
    {
        var existing = File.Exists(destination) ? new FileInfo(destination).Length : 0;
        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("PengchuanTray/0.3.0");

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (existing > 0)
        {
            request.Headers.Range = new RangeHeaderValue(existing, null);
        }

        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            progress?.Report(1); // 断点已到文件末尾：本来就已经下完
            return;
        }
        response.EnsureSuccessStatusCode();

        var append = existing > 0 && response.StatusCode == HttpStatusCode.PartialContent;
        if (!append)
        {
            existing = 0; // 服务端忽略了 Range：从头写
        }

        var total = (response.Content.Headers.ContentLength ?? 0) + existing;
        await using var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var target = new FileStream(
            destination,
            append ? FileMode.Append : FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            81920,
            useAsync: true);

        var buffer = new byte[81920];
        var received = existing;
        while (true)
        {
            var read = await source.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read <= 0)
            {
                break;
            }
            await target.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            received += read;
            if (total > 0)
            {
                progress?.Report(Math.Clamp(received / (double)total, 0, 1));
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
