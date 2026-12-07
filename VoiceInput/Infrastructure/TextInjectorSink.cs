using PengchuanTray.VoiceInput.Domain;

namespace PengchuanTray.VoiceInput.Infrastructure;

/// <summary>
/// 注入适配器：把既有 <see cref="TextInjector"/>（静态工具类）包成端口实现，
/// 让用例层不直接依赖静态注入实现。
///
/// 这里没有任何新的注入逻辑——Unicode 逐字键入、回车、Shift+Enter、Ctrl+Enter
/// 全部复用既有实现（AGENTS §9：同一逻辑只保留一份权威实现）。
/// </summary>
internal sealed class TextInjectorSink : ITextSink
{
    public bool IsAvailable => TextInjector.IsSupported;

    /// <summary>发送键种类：Enter（默认）/ CtrlEnter / ShiftEnter。</summary>
    public string SendKeyKind { get; set; } = AppSettings.VoiceSendKeyEnter;

    public bool Type(string text) => TextInjector.TypeText(text);

    public bool SendKey() => SendKeyKind switch
    {
        AppSettings.VoiceSendKeyCtrlEnter => TextInjector.PressCtrlEnter(),
        AppSettings.VoiceSendKeyShiftEnter => TextInjector.PressShiftEnter(),
        _ => TextInjector.PressEnter(),
    };

    public nint ForegroundWindow() => TextInjector.ForegroundWindow();

    public string DescribeForeground() => TextInjector.DescribeForegroundWindow();
}
