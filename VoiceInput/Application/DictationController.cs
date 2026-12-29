using PengchuanTray.VoiceInput.Domain;

namespace PengchuanTray.VoiceInput.Application;

/// <summary>一次语音输入的结果，交给界面层决定提示与兜底。</summary>
/// <param name="Ok">文字是否已成功键入焦点输入框。</param>
/// <param name="Text">识别出的文字（失败时也可能有内容，供剪贴板兜底）。</param>
/// <param name="Reason">给用户看的一句话原因/状态。</param>
internal readonly record struct DictationOutcome(bool Ok, string Text, string Reason);

/// <summary>
/// 语音输入用例：编排「手势 → 录音 → 裁静音 → 识别 → 注入 → 武装发送」。
///
/// 这是唯一的变化点：手势来源、麦克风、VAD、识别引擎、注入方式都通过端口注入，
/// 换任何一环都不需要改这里（AGENTS §2 开闭原则）。
///
/// 线程模型：<see cref="OnGesture"/> 只做入队，绝不在调用线程上做阻塞动作 ——
/// 手势来自低级鼠标钩子线程，钩子回调超过系统阈值（默认 300 ms）会被直接摘钩，
/// 而停录要等 WASAPI 收尾、识别要几百毫秒，都必须挪到线程池。
/// </summary>
internal sealed class DictationController : IDisposable
{
    private readonly IAudioSource _audio;
    private readonly IVadGate _vad;
    private readonly ISpeechRecognizer _recognizer;
    private readonly ITextSink _sink;
    private readonly Action<string> _log;
    private readonly object _gate = new();

    private DictationState _state = DictationState.Idle;
    private CancellationTokenSource? _maxDurationCts;
    private CancellationTokenSource? _idleReleaseCts;
    private nint _armedWindow;
    private long _armedUntilTicks;
    private bool _disposed;

    public DictationController(
        IAudioSource audio,
        IVadGate vad,
        ISpeechRecognizer recognizer,
        ITextSink sink,
        Action<string> log)
    {
        _audio = audio;
        _vad = vad;
        _recognizer = recognizer;
        _sink = sink;
        _log = log;
    }

    /// <summary>状态变化（界面据此显示「正在听 / 正在识别」）。</summary>
    public event Action<DictationState>? StateChanged;

    /// <summary>一次语音输入结束（成功或失败都会触发）。</summary>
    public event Action<DictationOutcome>? Completed;

    /// <summary>Toggle 模式：短按即开始/结束，而不是按住说话。</summary>
    public bool ToggleMode { get; set; }

    /// <summary>注入后在末尾补一个空格（与 Scribe 默认行为一致，连续说话不粘连）。</summary>
    public bool AddTrailingSpace { get; set; } = true;

    /// <summary>单次录音上限（秒），防止误触长按无限录。</summary>
    public int MaxSeconds { get; set; } = 60;

    /// <summary>识别模型空闲多少分钟后释放内存；0 = 不释放。</summary>
    public int ReleaseAfterIdleMinutes { get; set; } = 10;

    /// <summary>「双击左键发送」的武装窗口（毫秒）。</summary>
    public int SendArmWindowMs { get; set; } = 5000;

    /// <summary>当前状态（只读快照）。</summary>
    public DictationState State
    {
        get
        {
            lock (_gate)
            {
                return _state;
            }
        }
    }

    /// <summary>
    /// 手势入口。只入队，立即返回 —— 调用方可能是低级鼠标钩子线程，
    /// 任何阻塞都会导致系统摘钩。
    /// </summary>
    public void OnGesture(VoiceGesture gesture)
    {
        if (_disposed)
        {
            return;
        }
        ThreadPool.QueueUserWorkItem(_ => HandleGesture(gesture));
    }

    /// <summary>
    /// 批注覆盖层专用：在覆盖层 UI 线程按鼠标按下/松开的先后顺序执行，避免极短的按住被线程池重排成
    /// “先停后开”导致录音一直持续到上限、转写迟迟不出。会话外语音仍走 OnGesture 的异步队列。
    /// </summary>
    public void OnGestureOrdered(VoiceGesture gesture)
    {
        if (_disposed)
        {
            return;
        }
        HandleGesture(gesture);
    }

    /// <summary>
    /// 双击左键是否应该被当成「发送」：武装窗口未过期，且前台窗口仍是注入时的那个。
    /// 由手势层在每次左键按下时调用；返回 false 时一个事件都不拦。
    /// </summary>
    public bool IsSendArmed()
    {
        lock (_gate)
        {
            if (_armedUntilTicks == 0 || Environment.TickCount64 > _armedUntilTicks)
            {
                _armedUntilTicks = 0;
                return false;
            }
            if (_armedWindow == 0 || _sink.ForegroundWindow() != _armedWindow)
            {
                // 用户已经切走了：立即解除，避免在别的程序里误发发送键
                _armedUntilTicks = 0;
                return false;
            }
            return true;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        lock (_gate)
        {
            _maxDurationCts?.Cancel();
            _maxDurationCts = null;
            _idleReleaseCts?.Cancel();
            _idleReleaseCts = null;
            _armedUntilTicks = 0;
        }
        try { _audio.Dispose(); } catch { /* 退出路径忽略 */ }
        try { _recognizer.Dispose(); } catch { /* 同上 */ }
    }

    private void HandleGesture(VoiceGesture gesture)
    {
        switch (gesture.Kind)
        {
            case VoiceGestureKind.MiddleLongPressStart:
                StartRecording();
                break;

            case VoiceGestureKind.MiddlePressEnd:
                StopAndTranscribe();
                break;

            case VoiceGestureKind.MiddleShortPress:
                // Toggle 模式：正在录就结束，空闲就开始
                if (State == DictationState.Recording)
                {
                    StopAndTranscribe();
                }
                else
                {
                    StartRecording();
                }
                break;

            case VoiceGestureKind.DoubleLeftClick:
                SendKeyNow();
                break;
        }
    }

    private void StartRecording()
    {
        lock (_gate)
        {
            if (_disposed || _state != DictationState.Idle)
            {
                return;
            }
            try
            {
                _audio.Start();
            }
            catch (Exception ex)
            {
                _log($"麦克风打开失败：{ex.GetType().Name}: {ex.Message}");
                RaiseCompleted(new DictationOutcome(false, string.Empty, "麦克风打不开，请检查设备与权限"));
                return;
            }
            _state = DictationState.Recording;
            _maxDurationCts = new CancellationTokenSource();
            var token = _maxDurationCts.Token;
            _ = EnforceMaxDurationAsync(token);
        }
        _log($"开始录音（上限 {MaxSeconds}s）");
        RaiseState(DictationState.Recording);
    }

    private async Task EnforceMaxDurationAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, MaxSeconds)), token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        _log($"录音达到上限 {MaxSeconds}s，自动结束");
        StopAndTranscribe();
    }

    /// <summary>
    /// 停录 + 识别 + 注入。可在任意线程调用（内部切线程池），
    /// 重复调用是安全的（状态机挡掉）。
    /// </summary>
    private void StopAndTranscribe()
    {
        CancellationTokenSource? maxCts;
        lock (_gate)
        {
            if (_disposed || _state != DictationState.Recording)
            {
                return;
            }
            _state = DictationState.Decoding;
            maxCts = _maxDurationCts;
            _maxDurationCts = null;
        }
        maxCts?.Cancel();
        maxCts?.Dispose();
        RaiseState(DictationState.Decoding);

        _ = Task.Run(() => TranscribeAndInjectAsync());
    }

    /// <summary>
    /// 取消当前录音：丢弃已录内容，不识别也不注入（批注会话关闭时清掉未完成的说话）。
    /// 仅在 Recording 状态有效；其余状态直接返回。
    /// </summary>
    public void CancelRecording()
    {
        CancellationTokenSource? maxCts;
        lock (_gate)
        {
            if (_disposed || _state != DictationState.Recording)
            {
                return;
            }
            _state = DictationState.Idle;
            maxCts = _maxDurationCts;
            _maxDurationCts = null;
        }
        maxCts?.Cancel();
        maxCts?.Dispose();
        try
        {
            _audio.Stop(); // 丢弃采样，不进识别
        }
        catch (Exception ex)
        {
            _log($"取消录音收尾异常：{ex.GetType().Name}: {ex.Message}");
        }
        _log("录音已取消（未识别、未注入）");
        RaiseState(DictationState.Idle);
    }

    private async Task TranscribeAndInjectAsync()
    {
        CapturedAudio captured;
        try
        {
            captured = _audio.Stop();
        }
        catch (Exception ex)
        {
            _log($"停录异常：{ex.GetType().Name}: {ex.Message}");
            Finish(new DictationOutcome(false, string.Empty, "录音收尾失败，请重试"));
            return;
        }

        if (captured.NearSilent || captured.Samples.Length == 0)
        {
            _log($"录音近乎静音（峰值 {captured.PeakDbFs:F1} dBFS，{captured.Duration.TotalSeconds:F1}s），跳过识别");
            Finish(new DictationOutcome(false, string.Empty, "没听到声音，请靠近麦克风再说一次"));
            return;
        }

        try
        {
            var trimmed = _vad.Trim(captured.Samples, captured.SampleRate);
            if (trimmed.Length == 0)
            {
                _log("VAD 未检出语音，跳过识别");
                Finish(new DictationOutcome(false, string.Empty, "没听清，请再说一次"));
                return;
            }

            var sw = System.Diagnostics.Stopwatch.StartNew();
            var text = await _recognizer.TranscribeAsync(trimmed, captured.SampleRate, CancellationToken.None)
                .ConfigureAwait(false);
            sw.Stop();

            if (string.IsNullOrWhiteSpace(text))
            {
                _log($"识别结果为空（{captured.Duration.TotalSeconds:F1}s → {trimmed.Length / 16000.0:F1}s，耗时 {sw.ElapsedMilliseconds}ms）");
                Finish(new DictationOutcome(false, string.Empty, "没识别出内容，请再说一次"));
                return;
            }

            var rtf = trimmed.Length / 16000.0 > 0 ? sw.ElapsedMilliseconds / 1000.0 / (trimmed.Length / 16000.0) : 0;
            _log($"识别完成 {text.Length} 字，音频 {captured.Duration.TotalSeconds:F1}s→{trimmed.Length / 16000.0:F1}s，耗时 {sw.ElapsedMilliseconds}ms，RTF {rtf:F2}");

            Inject(text);
        }
        catch (Exception ex)
        {
            _log($"识别失败：{ex.GetType().Name}: {ex.Message}");
            Finish(new DictationOutcome(false, string.Empty, $"识别失败：{ex.Message}"));
        }
    }

    private void Inject(string text)
    {
        if (!_sink.IsAvailable)
        {
            Finish(new DictationOutcome(false, text, "当前平台不支持自动键入，已复制到剪贴板"));
            return;
        }

        var typed = _sink.Type(text);
        if (!typed)
        {
            Finish(new DictationOutcome(false, text, "自动键入被系统拦截，已复制到剪贴板"));
            return;
        }

        if (AddTrailingSpace && !char.IsWhiteSpace(text[^1]))
        {
            _sink.Type(" ");
        }

        // 武装「双击左键发送」：只在注入成功的这个窗口内有效，且要求前台窗口不变
        var hwnd = _sink.ForegroundWindow();
        lock (_gate)
        {
            _armedWindow = hwnd;
            _armedUntilTicks = hwnd == 0 ? 0 : Environment.TickCount64 + Math.Max(500, SendArmWindowMs);
        }

        // 未武装双击发送（如批注会话：hwnd=0，文字已写入当前标记说明）时如实记录去向，不打印「双击左键可发送」误导句式
        var target = _sink.DescribeForeground();
        if (hwnd != 0)
        {
            _log($"已键入 {text.Length} 字 → [{target}]，双击左键可发送（{SendArmWindowMs}ms 内）");
        }
        else if (target == "屏幕批注")
        {
            _log($"已键入 {text.Length} 字 → [{target}]（写入当前标记说明，不触发发送）");
        }
        else
        {
            _log($"已键入 {text.Length} 字 → [{target}]（未武装双击发送，不触发发送）");
        }
        Finish(new DictationOutcome(true, text, "已键入，双击左键可发送"));
    }

    private void SendKeyNow()
    {
        if (!IsSendArmed())
        {
            return; // 武装窗口外/切了窗口：不动作
        }
        // 一次性：发完立即解除，避免三连击重复发送
        lock (_gate)
        {
            _armedUntilTicks = 0;
        }
        DoSendKey();
    }

    /// <summary>
    /// 显式发送（热键触发）：跳过「武装窗口」校验。
    ///
    /// 为什么需要单独一条路径：双击左键发送依赖全局鼠标钩子，而 MSIX 打包版
    /// 的 AppContainer 会静默丢弃 WH_MOUSE_LL 回调（2026-12-06 实测），
    /// 打包版里一个左键事件都收不到，双击发送永远不可能成立。
    /// 热键（RegisterHotKey）在打包版里是可靠的，因此给它一条不依赖武装窗口的入口。
    /// </summary>
    public void SendKeyExplicitly()
    {
        lock (_gate)
        {
            _armedUntilTicks = 0;
        }
        DoSendKey();
    }

    private void DoSendKey()
    {
        var ok = _sink.SendKey();
        _log(ok ? "发送键已发送" : "发送键被系统拦截");
        RaiseCompleted(new DictationOutcome(ok, string.Empty, ok ? "已发送" : "发送键被系统拦截"));
    }

    /// <summary>收尾：回到空闲、通知界面、重置空闲释放计时。</summary>
    private void Finish(DictationOutcome outcome)
    {
        lock (_gate)
        {
            _state = DictationState.Idle;
        }
        RaiseState(DictationState.Idle);
        RaiseCompleted(outcome);
        ScheduleIdleRelease();
    }

    /// <summary>空闲到点释放识别模型内存（常驻约 300 MB，不释放会一直被占着）。</summary>
    private void ScheduleIdleRelease()
    {
        if (ReleaseAfterIdleMinutes <= 0)
        {
            return;
        }
        CancellationTokenSource cts;
        lock (_gate)
        {
            _idleReleaseCts?.Cancel();
            _idleReleaseCts?.Dispose();
            _idleReleaseCts = cts = new CancellationTokenSource();
        }
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromMinutes(ReleaseAfterIdleMinutes), cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            if (_recognizer.IsReady)
            {
                _recognizer.Release();
                _log($"识别模型空闲 {ReleaseAfterIdleMinutes} 分钟，已释放内存");
            }
        });
    }

    private void RaiseState(DictationState state)
    {
        try
        {
            StateChanged?.Invoke(state);
        }
        catch (Exception ex)
        {
            _log($"状态回调异常：{ex.GetType().Name}");
        }
    }

    private void RaiseCompleted(DictationOutcome outcome)
    {
        try
        {
            Completed?.Invoke(outcome);
        }
        catch (Exception ex)
        {
            _log($"结果回调异常：{ex.GetType().Name}");
        }
    }
}
