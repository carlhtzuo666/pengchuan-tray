namespace PengchuanTray.VoiceInput.Domain;

/// <summary>
/// 麦克风采集端口。实现负责：打开默认录音设备、累积采样、停录时重采样成
/// 16 kHz 单声道 float 并算峰值。领域层不关心 WASAPI / NAudio。
/// </summary>
internal interface IAudioSource : IDisposable
{
    /// <summary>本机是否支持采集（非 Windows 一律 false）。</summary>
    bool IsSupported { get; }

    /// <summary>是否正在录音。</summary>
    bool IsRecording { get; }

    /// <summary>开始录音。已在录音时为空操作（幂等）。</summary>
    /// <exception cref="InvalidOperationException">设备不可用/被独占。</exception>
    void Start();

    /// <summary>
    /// 停止录音并返回结果。未在录音时返回空采样（<see cref="CapturedAudio.NearSilent"/> 为真）。
    /// </summary>
    CapturedAudio Stop();
}

/// <summary>
/// 静音裁剪端口（Silero VAD）。实现负责去掉首尾静音，缩短解码时长。
/// 必须 fail-open：模型缺失或异常时原样返回输入，绝不能因为 VAD 让识别失败。
/// </summary>
internal interface IVadGate
{
    /// <summary>是否可用（模型存在且加载成功）。</summary>
    bool IsAvailable { get; }

    /// <summary>裁掉首尾静音；没有检出语音时返回空数组。</summary>
    float[] Trim(float[] samples, int sampleRate);
}

/// <summary>
/// 语音识别端口。实现持有 sherpa-onnx 的 OfflineRecognizer（SenseVoice）。
/// </summary>
internal interface ISpeechRecognizer : IDisposable
{
    /// <summary>模型是否已加载。</summary>
    bool IsReady { get; }

    /// <summary>
    /// 转写一段 16 kHz 单声道音频。
    /// 返回空串表示「没识别出内容」，不抛异常。
    /// </summary>
    Task<string> TranscribeAsync(float[] samples, int sampleRate, CancellationToken ct);

    /// <summary>释放模型内存（空闲超时后调用，下次识别会自动重载）。</summary>
    void Release();
}

/// <summary>
/// 文字注入端口。实现只是把既有 <c>TextInjector</c> 包一层，
/// 让用例层不直接依赖静态注入实现（AGENTS §5 依赖倒置）。
/// </summary>
internal interface ITextSink
{
    /// <summary>当前平台是否支持注入。</summary>
    bool IsAvailable { get; }

    /// <summary>把文字键入当前焦点输入框。</summary>
    bool Type(string text);

    /// <summary>按一次发送键（Enter / Ctrl+Enter / Shift+Enter）。</summary>
    bool SendKey();

    /// <summary>当前前台窗口句柄，用于「武装窗口」校验；0 表示取不到。</summary>
    nint ForegroundWindow();

    /// <summary>前台窗口的可读描述（只用于日志）。</summary>
    string DescribeForeground();
}

/// <summary>
/// 模型仓库端口：解析模型目录、判断文件是否齐备、下载/导入。
/// </summary>
internal interface IModelStore
{
    /// <summary>实际生效的模型目录（绝对路径）。</summary>
    string ModelDirectory { get; }

    /// <summary>模型文件是否齐备可用。</summary>
    bool IsReady { get; }

    /// <summary>缺失的文件名列表（用于提示「模型未就绪」）。</summary>
    IReadOnlyList<string> MissingFiles { get; }

    /// <summary>
    /// 确保模型就绪：已就绪直接返回；未就绪时按需下载并解压。
    /// 返回是否成功就绪。
    /// </summary>
    Task<bool> EnsureAsync(IProgress<double>? progress, CancellationToken ct);
}
