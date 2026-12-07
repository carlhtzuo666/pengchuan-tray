using System.Text.RegularExpressions;
using PengchuanTray.VoiceInput.Domain;
using SherpaOnnx;

namespace PengchuanTray.VoiceInput.Infrastructure;

/// <summary>
/// SenseVoice-Small（int8）离线识别。用 sherpa-onnx 的 <c>OfflineRecognizer</c>，
/// 非流式：整段音频一次解码。
///
/// 为什么选 SenseVoice 而不是 Whisper：中文准确率更高（公开评测中文 CER 明显低于
/// Whisper-small 级）、非自回归所以极快（CPU RTF ≈ 0.05~0.1）、自带标点与 ITN，
/// 且支持 zh/en/ja/ko/yue 五语，中英混说场景可用。模型仅 ~234 MB（int8）。
///
/// 模型常驻内存，由 <see cref="Release"/> 在空闲超时后释放（下次识别自动重载）。
/// 解码是同步阻塞调用，统一丢到线程池跑，避免卡住 UI 线程。
/// </summary>
internal sealed class SherpaRecognizer : ISpeechRecognizer
{
    /// <summary>SenseVoice 输出里的语言/情绪/事件标记，如 &lt;|zh|&gt;、&lt;|NEUTRAL|&gt;，必须剥掉。</summary>
    private static readonly Regex TagPattern = new(@"<\|[^|]*\|>", RegexOptions.Compiled);

    private readonly string _modelPath;
    private readonly string _tokensPath;
    private readonly int _threads;
    private readonly SemaphoreSlim _lock = new(1, 1);

    private OfflineRecognizer? _recognizer;
    private string _language = "auto";
    private volatile bool _disposed;

    public SherpaRecognizer(string modelPath, string tokensPath, int threads)
    {
        _modelPath = modelPath;
        _tokensPath = tokensPath;
        _threads = Math.Clamp(threads, 1, 8);
    }

    public bool IsReady => _recognizer is not null;

    /// <summary>识别语言：auto / zh / en（SenseVoice 支持显式指定，短句纯英文时 auto 可能误判）。</summary>
    public void SetLanguage(string language)
    {
        var normalized = string.IsNullOrWhiteSpace(language) ? "auto" : language.Trim().ToLowerInvariant();
        if (normalized == _language)
        {
            return;
        }
        _language = normalized;
        // 语言是创建 recognizer 时的配置项，改语言必须重建
        Release();
    }

    public async Task<string> TranscribeAsync(float[] samples, int sampleRate, CancellationToken ct)
    {
        if (samples.Length == 0)
        {
            return string.Empty;
        }
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var recognizer = _recognizer ??= Create();
            return await Task.Run(() =>
            {
                using var stream = recognizer.CreateStream();
                stream.AcceptWaveform(sampleRate, samples);
                recognizer.Decode(stream);
                return Clean(stream.Result.Text);
            }, ct).ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
        }
    }

    public void Release()
    {
        // 不抢锁：拿不到说明正在解码，让调用方下次再试（控制器是定时触发，天然会重试）
        if (!_lock.Wait(0))
        {
            return;
        }
        try
        {
            _recognizer?.Dispose();
            _recognizer = null;
        }
        finally
        {
            _lock.Release();
        }
    }

    public void Dispose()
    {
        _disposed = true;
        if (!_lock.Wait(TimeSpan.FromSeconds(2)))
        {
            return;
        }
        try
        {
            _recognizer?.Dispose();
            _recognizer = null;
        }
        finally
        {
            _lock.Release();
            _lock.Dispose();
        }
    }

    private OfflineRecognizer Create()
    {
        if (!File.Exists(_modelPath) || !File.Exists(_tokensPath))
        {
            throw new FileNotFoundException($"SenseVoice 模型文件缺失：{_modelPath}");
        }

        var config = new OfflineRecognizerConfig
        {
            FeatConfig = new FeatureConfig
            {
                SampleRate = 16_000,
                FeatureDim = 80,
            },
            ModelConfig = new OfflineModelConfig
            {
                Tokens = _tokensPath,
                NumThreads = _threads,
                Provider = "cpu",
                Debug = 0,
                SenseVoice = new OfflineSenseVoiceModelConfig
                {
                    Model = _modelPath,
                    Language = _language,
                    // 反向文本规范化：把「二零二六年」这类口语数字转成 2026，
                    // 语音输入写文档/聊天时更实用
                    UseInverseTextNormalization = 1,
                },
            },
            DecodingMethod = "greedy_search",
        };
        return new OfflineRecognizer(config);
    }

    /// <summary>剥掉 SenseVoice 的控制标记并规整空白；纯标记输出（如只有 &lt;|nospeech|&gt;）返回空串。</summary>
    private static string Clean(string? raw)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return string.Empty;
        }
        var text = TagPattern.Replace(raw, string.Empty);
        // 全角空格统一成半角，再去掉首尾空白（中文句末标点保留）
        text = text.Replace('\u3000', ' ');
        return text.Trim();
    }
}
