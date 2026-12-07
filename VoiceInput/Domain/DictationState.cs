namespace PengchuanTray.VoiceInput.Domain;

/// <summary>
/// 语音输入的状态机取值。
///
/// 只有三个稳定状态：空闲 → 录音 → 识别 → 回到空闲。
/// 「注入」不是独立状态：它发生在识别成功后的同一段逻辑里（耗时只有几毫秒），
/// 单独建模只会多一个永远看不到的中间态。
/// </summary>
internal enum DictationState
{
    /// <summary>空闲：不占麦克风、不占模型。</summary>
    Idle,

    /// <summary>录音中：麦克风已开，正在累积采样。</summary>
    Recording,

    /// <summary>识别中：麦克风已关，正在解码（含 VAD 裁静音）。</summary>
    Decoding,
}

/// <summary>
/// 一段采集完成的音频（已重采样为 16 kHz 单声道 float，sherpa-onnx 的输入约定）。
/// </summary>
/// <param name="Samples">归一化到 [-1, 1] 的采样。</param>
/// <param name="SampleRate">采样率，固定 16000。</param>
/// <param name="PeakDbFs">整段峰值（dBFS，负值），用于判「根本没说话」。</param>
/// <param name="NearSilent">是否近乎全静音：为真时直接放弃识别，省掉一次解码。</param>
internal readonly record struct CapturedAudio(
    float[] Samples,
    int SampleRate,
    double PeakDbFs,
    bool NearSilent)
{
    /// <summary>录音时长。</summary>
    public TimeSpan Duration => TimeSpan.FromSeconds(SampleRate <= 0 ? 0 : Samples.Length / (double)SampleRate);
}

/// <summary>手势来源发出的事件类型。</summary>
internal enum VoiceGestureKind
{
    /// <summary>中键按住已超过阈值：开始录音（Hold 模式在按住期间录）。</summary>
    MiddleLongPressStart,

    /// <summary>中键松开：结束录音并出字。</summary>
    MiddlePressEnd,

    /// <summary>中键短按（未达阈值）：Toggle 模式下用作开始/结束；Hold 模式下已放行给原应用，不会到这里。</summary>
    MiddleShortPress,

    /// <summary>双击左键：模拟发送键（Enter）。</summary>
    DoubleLeftClick,
}

/// <summary>一次手势事件。</summary>
/// <param name="Kind">事件类型。</param>
/// <param name="Held">本次按住时长（短按/松开时有意义）。</param>
internal readonly record struct VoiceGesture(VoiceGestureKind Kind, TimeSpan Held);
