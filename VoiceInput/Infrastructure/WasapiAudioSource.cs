using NAudio.CoreAudioApi;
using NAudio.Wave;
using PengchuanTray.VoiceInput.Domain;

namespace PengchuanTray.VoiceInput.Infrastructure;

/// <summary>
/// WASAPI 麦克风采集（NAudio 3.1）。职责只有三件事：
/// 打开默认录音设备、把任意设备格式归一成 16 kHz 单声道 float、停录时算峰值。
///
/// 为什么用 <see cref="WasapiRecorderBuilder"/> 而不是旧的 <c>WasapiCapture</c>：
/// 后者在 NAudio 3.1 已标记过时（官方建议迁移），新 API 提供 MMCSS 线程优先级
/// 与更低的采集延迟，对本场景（说完要尽快出字）直接收益。
///
/// 为什么每次录音都新建 recorder 而不是常驻：用户可能中途插拔耳机、
/// 切换默认设备；每次重开（约 100~200 ms）比监听设备变化事件可靠得多。
/// </summary>
internal sealed class WasapiAudioSource : IAudioSource
{
    /// <summary>识别引擎的固定输入采样率（sherpa-onnx / Silero VAD 都按 16 kHz 训练）。</summary>
    private const int TargetSampleRate = 16_000;

    /// <summary>低于该峰值（dBFS）判定「根本没说话」，直接放弃识别，省一次解码。</summary>
    private const double SilenceDbFs = -45.0;

    /// <summary>采集缓冲区长度（毫秒）。20 ms 是 WASAPI 共享模式的常用折中：够低延迟也不易丢帧。</summary>
    private const int BufferMilliseconds = 20;

    private readonly List<float> _mono = new();
    private readonly object _bufferLock = new();
    private readonly ManualResetEventSlim _stopped = new(false);

    private MMDeviceEnumerator? _enumerator;
    private MMDevice? _device;
    private WasapiRecorder? _recorder;
    private WaveFormat? _format;

    public bool IsSupported => OperatingSystem.IsWindows();

    public bool IsRecording => _recorder is not null;

    public void Start()
    {
        if (!IsSupported)
        {
            throw new InvalidOperationException("当前系统不支持麦克风采集");
        }
        if (_recorder is not null)
        {
            return; // 幂等：重复 Start 不重开设备
        }

        lock (_bufferLock)
        {
            _mono.Clear();
        }
        _stopped.Reset();

        _enumerator = new MMDeviceEnumerator();
        // 优先「通信设备」：用户把耳机设为通信设备时，语音输入应该走耳机而不是外放阵列；
        // 没有通信设备再退回多媒体默认设备。
        _device = _enumerator.HasDefaultAudioEndpoint(DataFlow.Capture, Role.Communications)
            ? _enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications)
            : _enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia);

        var recorder = new WasapiRecorderBuilder()
            .WithDevice(_device)
            .WithSharedMode()            // 共享模式：不独占设备，不打断用户正在进行的通话/会议
            .WithEventSync()             // 事件驱动：比轮询省 CPU，延迟也更稳
            .WithBufferLength(BufferMilliseconds)
            .WithMmcssThreadPriority("Audio") // 交给 Windows 音频引擎调度，避免采集线程被普通优先级挤掉
            .Build();

        recorder.DataAvailable += OnDataAvailable;
        recorder.RecordingStopped += OnRecordingStopped;
        _format = recorder.WaveFormat;
        _recorder = recorder;
        recorder.StartRecording();
    }

    public CapturedAudio Stop()
    {
        var recorder = _recorder;
        if (recorder is null)
        {
            return new CapturedAudio(Array.Empty<float>(), TargetSampleRate, -140, true);
        }
        var format = _format;
        try
        {
            recorder.StopRecording();
            // 等 RecordingStopped：不等待会丢掉最后一块缓冲（典型 100~200 ms 尾音）
            _stopped.Wait(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // 设备被拔掉等异常：走下面的「用已收到的采样」路径，不让用户白说一遍
        }
        finally
        {
            recorder.DataAvailable -= OnDataAvailable;
            recorder.RecordingStopped -= OnRecordingStopped;
            try { recorder.Dispose(); } catch { /* 设备已失效时忽略 */ }
            try { _device?.Dispose(); } catch { /* 同上 */ }
            try { _enumerator?.Dispose(); } catch { /* 同上 */ }
            _recorder = null;
            _device = null;
            _enumerator = null;
            _format = null;
        }

        float[] mono;
        lock (_bufferLock)
        {
            mono = _mono.ToArray();
        }

        var resampled = Resample(mono, format?.SampleRate ?? TargetSampleRate, TargetSampleRate);
        var peakDb = PeakDbFs(resampled);
        // 时长太短（<0.25 s）也按静音处理：多半是误触，送进去只会得到空结果或幻觉
        var tooShort = resampled.Length < TargetSampleRate * 0.25;
        var nearSilent = tooShort || peakDb < SilenceDbFs;
        return new CapturedAudio(resampled, TargetSampleRate, peakDb, nearSilent);
    }

    public void Dispose()
    {
        try { _recorder?.Dispose(); } catch { /* 退出路径忽略 */ }
        try { _device?.Dispose(); } catch { /* 同上 */ }
        try { _enumerator?.Dispose(); } catch { /* 同上 */ }
        _recorder = null;
        _device = null;
        _enumerator = null;
        _format = null;
        _stopped.Dispose();
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs e) => _stopped.Set();

    /// <summary>
    /// 设备回调：把原始字节按设备格式转成 float 并下混成单声道。
    /// 必须极快——这里在 WASAPI 的采集线程上跑，任何阻塞都会丢帧。
    ///
    /// ⚠️ 关键坑（2026-12-06 实测踩到）：WASAPI 共享模式的默认设备几乎都报
    /// <c>WAVE_FORMAT_EXTENSIBLE</c>（0xFFFE），而不是裸的 IeeeFloat / Pcm。
    /// 若只按 Encoding 精确匹配，会一个分支都不命中、采样全被丢弃，
    /// 表现为「录音 0.00 秒、峰值 -140 dBFS」而回调明明在正常触发。
    /// 因此这里按 **每样本位宽** 判定，Extensible 与裸格式走同一套解码。
    /// </summary>
    private void OnDataAvailable(ReadOnlySpan<byte> buffer, AudioClientBufferFlags flags, long devicePosition, long qpcPosition)
    {
        var format = _format;
        if (format is null || buffer.Length <= 0)
        {
            return;
        }
        var channels = Math.Max(1, format.Channels);
        var frames = buffer.Length / Math.Max(1, format.BlockAlign);
        if (frames <= 0)
        {
            return;
        }

        // Extensible 的真实子格式在 SubFormat 里，但语音采集只可能落到 float / int 两种，
        // 用位宽分派足够且比解析 GUID 更稳（解析失败会让整段录音静音）。
        var isFloat = format.Encoding == WaveFormatEncoding.IeeeFloat
                      || (format.Encoding == WaveFormatEncoding.Extensible && format.BitsPerSample == 32);
        var isPcm16 = format.Encoding == WaveFormatEncoding.Pcm && format.BitsPerSample == 16;
        var isPcm32 = format.Encoding == WaveFormatEncoding.Pcm && format.BitsPerSample == 32;

        lock (_bufferLock)
        {
            if (isFloat)
            {
                for (var f = 0; f < frames; f++)
                {
                    var sum = 0f;
                    for (var c = 0; c < channels; c++)
                    {
                        sum += BitConverter.ToSingle(buffer.Slice((f * channels + c) * 4, 4));
                    }
                    _mono.Add(sum / channels);
                }
            }
            else if (isPcm16)
            {
                for (var f = 0; f < frames; f++)
                {
                    var sum = 0f;
                    for (var c = 0; c < channels; c++)
                    {
                        sum += BitConverter.ToInt16(buffer.Slice((f * channels + c) * 2, 2)) / 32768f;
                    }
                    _mono.Add(sum / channels);
                }
            }
            else if (isPcm32)
            {
                for (var f = 0; f < frames; f++)
                {
                    var sum = 0f;
                    for (var c = 0; c < channels; c++)
                    {
                        sum += BitConverter.ToInt32(buffer.Slice((f * channels + c) * 4, 4)) / 2147483648f;
                    }
                    _mono.Add(sum / channels);
                }
            }
            else if (format.BitsPerSample == 32)
            {
                // 兜底：未知 32 位编码按 float 处理（语音设备上这是唯一合理猜测）
                for (var f = 0; f < frames; f++)
                {
                    var sum = 0f;
                    for (var c = 0; c < channels; c++)
                    {
                        sum += BitConverter.ToSingle(buffer.Slice((f * channels + c) * 4, 4));
                    }
                    _mono.Add(sum / channels);
                }
            }
            else if (format.BitsPerSample == 16)
            {
                for (var f = 0; f < frames; f++)
                {
                    var sum = 0f;
                    for (var c = 0; c < channels; c++)
                    {
                        sum += BitConverter.ToInt16(buffer.Slice((f * channels + c) * 2, 2)) / 32768f;
                    }
                    _mono.Add(sum / channels);
                }
            }
            // 其余位宽（如 24 位打包）不采：上层会得到「没听到声音」，
            // 比让整条链路崩掉更可控。
        }
    }

    /// <summary>
    /// 盒式重采样：每个输出样本取源区间均值。
    ///
    /// 同时完成两件事——降采样比例换算 + 抗混叠（区间平均本身就是低通）。
    /// 48k→16k 时每个输出样本正好平均 3 个源样本；44.1k 这类非整数比会按小数区间取整覆盖。
    /// 语音识别对相位不敏感，盒式滤波的精度完全够用，不需要引入重采样库。
    /// </summary>
    private static float[] Resample(float[] src, int srcRate, int dstRate)
    {
        if (src.Length == 0)
        {
            return Array.Empty<float>();
        }
        if (srcRate <= 0 || srcRate == dstRate)
        {
            return src;
        }
        var ratio = (double)srcRate / dstRate;
        var outLength = (int)(src.Length / ratio);
        if (outLength <= 0)
        {
            return Array.Empty<float>();
        }
        var dst = new float[outLength];
        for (var i = 0; i < outLength; i++)
        {
            var start = i * ratio;
            var end = start + ratio;
            var from = (int)Math.Floor(start);
            var to = (int)Math.Ceiling(end);
            var sum = 0.0;
            var count = 0;
            for (var s = from; s < to && s < src.Length; s++)
            {
                sum += src[s];
                count++;
            }
            dst[i] = count > 0 ? (float)(sum / count) : 0f;
        }
        return dst;
    }

    /// <summary>峰值转 dBFS；全零返回 -140（避免 log(0)）。</summary>
    private static double PeakDbFs(float[] samples)
    {
        var peak = 0f;
        foreach (var s in samples)
        {
            var abs = Math.Abs(s);
            if (abs > peak)
            {
                peak = abs;
            }
        }
        return peak <= 1e-7f ? -140 : 20 * Math.Log10(peak);
    }
}
