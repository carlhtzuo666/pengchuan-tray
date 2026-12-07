using PengchuanTray.VoiceInput.Domain;
using SherpaOnnx;

namespace PengchuanTray.VoiceInput.Infrastructure;

/// <summary>
/// Silero VAD 裁静音。作用有两个：
///   1. 缩短解码时长（实测 8.4 s 录音裁到 4.1 s，解码 384 ms 而不是 ~800 ms）；
///   2. 抑制 Whisper 系的「静音幻觉」，SenseVoice 同样受益于更干净的输入。
///
/// 必须 fail-open：模型缺失、加载失败、运行异常一律**原样返回输入**。
/// 语音输入的主链路不能因为一个可选优化而失败。
/// </summary>
internal sealed class SileroVadGate : IVadGate
{
    /// <summary>Silero VAD 的窗口固定 512 样本（16 kHz 下 32 ms），由模型结构决定。</summary>
    private const int WindowSize = 512;

    private readonly string _modelPath;
    private readonly object _gate = new();
    private VoiceActivityDetector? _vad;
    private bool _failed;

    public SileroVadGate(string modelPath)
    {
        _modelPath = modelPath;
    }

    public bool IsAvailable => !_failed && File.Exists(_modelPath);

    public float[] Trim(float[] samples, int sampleRate)
    {
        if (!IsAvailable || samples.Length == 0 || sampleRate <= 0)
        {
            return samples;
        }

        lock (_gate)
        {
            try
            {
                _vad ??= Create();
                _vad.Reset();

                for (var offset = 0; offset < samples.Length; offset += WindowSize)
                {
                    var count = Math.Min(WindowSize, samples.Length - offset);
                    if (count == WindowSize)
                    {
                        _vad.AcceptWaveform(samples.AsSpan(offset, count).ToArray());
                    }
                    else
                    {
                        // 尾块补零到整窗：Silero 只接受固定窗口
                        var tail = new float[WindowSize];
                        Array.Copy(samples, offset, tail, 0, count);
                        _vad.AcceptWaveform(tail);
                    }
                }
                // Flush 把「还没等到静音结尾」的最后一段语音吐出来
                _vad.Flush();

                var kept = new List<float>(samples.Length);
                while (!_vad.IsEmpty())
                {
                    var segment = _vad.Front();
                    var seg = segment.Samples;
                    if (seg is { Length: > 0 })
                    {
                        kept.AddRange(seg);
                    }
                    _vad.Pop();
                }

                return kept.Count == 0 ? Array.Empty<float>() : kept.ToArray();
            }
            catch
            {
                // 一次失败就永久降级，避免每次录音都重复抛异常
                _failed = true;
                return samples;
            }
        }
    }

    private VoiceActivityDetector Create()
    {
        var config = new VadModelConfig
        {
            SampleRate = 16_000,
            NumThreads = 1,
            Provider = "cpu",
            Debug = 0,
            SileroVad = new SileroVadModelConfig
            {
                Model = _modelPath,
                Threshold = 0.5f,
                MinSilenceDuration = 0.25f,
                MinSpeechDuration = 0.25f,
                WindowSize = WindowSize,
                MaxSpeechDuration = 20f,
            },
        };
        // 缓冲区给到 120 秒：超过单次录音上限（60 秒）两倍，避免长录音被截断
        return new VoiceActivityDetector(config, 120f);
    }
}
