using PengchuanTray.VoiceInput.Domain;

namespace PengchuanTray.ScreenAnnotation.Infrastructure;

/// <summary>批注说明写入目标（由批注宿主实现；Append 内部封送到批注线程，可跨线程调用）。</summary>
internal interface IAnnotationNoteSink
{
    /// <summary>当前是否处于批注覆盖层的「说明编辑会话」（覆盖层打开即为 true）。</summary>
    bool IsNoteSessionActive { get; }

    /// <summary>把一句转写文字追加到当前选中标记（没有标记时自动创建「标记 1」）。成功返回 true。</summary>
    bool AppendSpokenText(string text);

    /// <summary>最近一次写入的标记序号（1 起），用于「已写入标记 N」提示。</summary>
    int LastVoiceMarkIndex { get; }
}

/// <summary>
/// 语音转写路由：批注会话激活期间把识别文字写入当前标记说明——不注入前台、
/// 不武装双击发送（ForegroundWindow 返回 0 即自然令 IsSendArmed 为 false）；
/// 会话外所有调用原样交还给 TextInjectorSink，既有行为不变。
/// </summary>
internal sealed class RoutingTextSink : ITextSink
{
    private readonly ITextSink _injector;
    private readonly IAnnotationNoteSink _notes;

    public RoutingTextSink(ITextSink injector, IAnnotationNoteSink notes)
    {
        _injector = injector;
        _notes = notes;
    }

    public bool IsAvailable => _notes.IsNoteSessionActive || _injector.IsAvailable;

    public bool Type(string text)
    {
        if (_notes.IsNoteSessionActive)
        {
            // 纯空白片段直接忽略（识别引擎偶发输出空格），不算失败
            return string.IsNullOrWhiteSpace(text) || _notes.AppendSpokenText(text);
        }
        return string.IsNullOrWhiteSpace(text) || _injector.Type(text);
    }

    public bool SendKey()
    {
        // 批注会话中不发送「回车/发送键」，避免把说明文字发进任何窗口
        return !_notes.IsNoteSessionActive && _injector.SendKey();
    }

    public nint ForegroundWindow()
    {
        // 会话激活期间返回 0：DictationController 据此不武装「双击左键发送」
        return _notes.IsNoteSessionActive ? 0 : _injector.ForegroundWindow();
    }

    public string DescribeForeground()
    {
        return _notes.IsNoteSessionActive ? "屏幕批注" : _injector.DescribeForeground();
    }
}
