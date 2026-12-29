using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Windows.Forms;
using PengchuanTray.ScreenAnnotation.Application;
using PengchuanTray.ScreenAnnotation.Domain;

namespace PengchuanTray.ScreenAnnotation.Infrastructure;

/// <summary>
/// 批注覆盖层（UI 规范 v1 §③④⑤）：冻结图上批注 + 工具条 + 标记列表面板 + 语音状态条。
/// 全部坐标是虚拟屏物理像素（与选框同一坐标系）；文档坐标 = 原图像素。
/// 状态（工具/颜色/草稿/面板滚动/提示）都在本窗体内，会话状态由 AnnotationSession 持有。
/// 只在批注线程上创建、显示与释放。
/// </summary>
internal sealed class AnnotationOverlayForm : Form
{
    private const int ToolbarHeight = 40;
    private const int ToolbarGap = 8;
    private const int ToolButton = 32;
    private const int ToolGap = 4;
    private const int Swatch = 20;
    private const int SepWidth = 12;
    private const int DoneWidth = 64;
    private const int CancelWidth = 44;
    // 展开态标记列表面板（FR-61 O1 UI 整改规范 2026-12-29 §3）：
    // 全部内部尺寸/字号以 DIP（96 DPI 逻辑像素）定义，按覆盖层所在显示器 DeviceDpi/96 缩放；
    // 面板外缘锚点（8px/16px）沿用既有物理像素口径，折叠条/工具条/语音条保持既有尺寸不变。
    private const int PanelGap = 8;
    private const float PanelWidthDip = 280f;
    private const float PanelRowHeightDip = 144f;
    private const float PanelPadDip = 8f;
    private const float PanelEntryInsetDip = 4f;
    private const float PanelCountHeightDip = 26f;
    private const float PanelCountBottomDip = 4f;
    private const float PanelBadgeDip = 40f;
    private const float PanelBadgeTopDip = 13f; // 上段 54 高内垂直居中：6 + (54 - 40) / 2
    private const float PanelUpperTopDip = 6f;
    private const float PanelThumbWDip = 96f;
    private const float PanelThumbHDip = 54f;
    private const float PanelThumbLeftDip = 54f; // 8 + 40 + 6
    private const float PanelNoteLeftDip = 8f;
    private const float PanelNoteTopDip = 66f; // 上段 6 + 54 + 间距 6
    private const float PanelNoteHeightDip = 68f;
    private const float PanelDeleteDip = 20f;
    private const float PanelDeleteInsetDip = 5f;
    private const float PanelSelectedBorderDip = 2f;
    private const float PanelSelectedRadiusDip = 6f;
    private const float PanelNoteFontDip = 13f;
    private const float PanelCountFontDip = 12f;
    private const float PanelBadgeFontDip = 19f;
    private const float PanelEmptyHeightDip = 40f;
    private const int PanelCollapsedW = 48;
    private const int PanelCollapsedH = 160;
    private const int VoiceBarHeight = 36;
    private const int VoiceBarBottom = 16;
    private const int VoiceGuideHeight = 40;
    private const int VoiceGuideCapsuleWidth = 92;
    private const int VoiceGuideCapsuleHeight = 28;
    private const int VoiceGuideCloseSize = 20;
    private const int VoiceGuideCloseGap = 4;
    private const int VoiceGuideTextDotGap = 6;
    private const int VoiceGuideCapsuleGap = 12;
    private const int VoiceGuidePadding = 12;
    private const int VoiceGuideTextSlack = 12; // GDI+ 绘制中文有约 1/6 字宽的字距余量，避免尾字被省略号吞掉
    private const int VoiceGuideSuccessMs = 2500;
    private const int VoiceFinishWaitMs = 20000;
    private const string VoiceWaitingText = "识别中，完成后自动提交…";
    private const string VoiceTimeoutText = "语音识别超时，请重试或再次点完成";
    private const string ToastVoiceWaiting = "正在等待语音转写，完成后自动提交批注";
    private const string ToastVoiceFailed = "语音未识别，批注未提交；可重试或再次点完成";
    private const string ToastVoiceTimeout = "等待语音超时，批注未提交；可重试或再次点完成";
    private const int ToastHeight = 30;
    private const int ToastTop = 16;

    private const string VoiceKindNone = "";
    private const string VoiceKindListening = "listening";
    private const string VoiceKindDecoding = "decoding";
    private const string VoiceKindResult = "result";
    private const string VoiceKindGuideNotReady = "guide-not-ready";
    private const string VoiceKindGuideDownloading = "guide-downloading";
    private const string VoiceKindGuideSuccess = "guide-success";
    private const string VoiceKindGuideFailed = "guide-failed";
    private const string VoiceListeningText = "正在听";
    private const string VoiceDecodingText = "识别中";
    private const string VoiceEmptyText = "未识别到内容，请重试";
    private const string VoiceGuideNotReadyText = "语音模型未下载，无法使用语音讲解";
    private const string VoiceGuideDownloadingFormat = "正在下载语音模型 {0}%（约 155 MB）";
    private const string VoiceGuideSuccessText = "语音模型已就绪，现在可以按住说话";
    private const string VoiceGuideFailedText = "语音模型下载失败，请检查网络后重试";
    private const string VoiceCapsuleDownloadText = "下载模型";
    private const string VoiceCapsuleDownloadingText = "下载中…";
    private const string VoiceCapsuleRetryText = "重试";
    private const string ToastProtected = "这块内容被系统保护，无法截取。请换一块区域（比如浏览器窗口或桌面）重试。";
    private const string ToastCopyFailed = "复制失败，请重试";
    private const string ToastBlack = "这块画面没有可见内容，请换一块区域重试";

    private static readonly string[] ToolKinds = { AnnotationShapeKind.Stroke, AnnotationShapeKind.Rect, AnnotationShapeKind.Arrow };

    private readonly Bitmap _backdrop;
    private readonly Rectangle _virtualBounds;
    private readonly Bitmap _docImage;
    private readonly Rectangle _docRect;
    private readonly RectangleF _docClient;
    private readonly float _scale;
    private readonly AnnotationSession _session;
    private bool _voiceAvailable;
    private readonly Action? _onMicDown;
    private readonly Action? _onMicUp;
    private readonly Func<VoiceDownloadStatus>? _getVoiceDownloadStatus;
    private readonly Action? _onRequestVoiceDownload;

    private readonly Font _fontUi95;
    private readonly Font _fontUi90;
    private readonly Font _fontUi105;
    private Font _fontDigits;
    private readonly Font _fontVoiceDot;
    private Font _panelNoteFont;
    /// <summary>
    /// 实际赋给说明框 TextBox 的基准字体（仅在控件创建时设置，之后不改写）。
    /// 托盘进程为 DPI-Unaware 而批注线程切到 PMv2 时，WinForms 在子控件挂到窗口时按
    /// 实际窗口 DPI / 进程 DPI 自动放大显式字体（150%→×1.5、125%→×1.25）；这里预先除以该系数，
    /// 使控件实际字号等于规范目标物理像素（150%→20px、125%→16px、100%→13px）。
    /// 若进程本身 DPI 感知（系数为 1），则直接使用目标物理字号。
    /// </summary>
    private Font _noteBoxBaseFont;
    private Font _panelCountFont;
    /// <summary>DPI 变化重建字体时旧字体先退役，待窗体释放时统一 Dispose，避免子控件句柄仍引用旧字体。</summary>
    private readonly List<Font> _retiredFonts = new();
    private float _uiScale = 1f;
    private int _uiDpi;
    private readonly System.Windows.Forms.Timer _timer;

    private RectangleF _toolbarRect;
    private readonly List<(string Id, RectangleF Rect)> _toolbarHits = new();
    private RectangleF _panelRect;
    private RectangleF _collapsedRect;
    private bool _panelCollapsed;
    // 折叠小条被点击后强制展开（选区两侧放不下时覆盖在选区右缘）
    private bool _panelPinnedOpen;
    private int _panelRowOffset;
    private int _visibleRows = 1;
    private readonly List<(int Index, RectangleF Rect, RectangleF DeleteRect)> _panelRows = new();

    private bool _clearConfirm;
    private RectangleF _clearBubbleRect;
    private RectangleF _clearConfirmRect;
    private RectangleF _clearCancelRect;

    private string _toast = string.Empty;
    private long _toastUntil;

    private string _voiceKind = VoiceKindNone;
    private bool _voiceOk;
    private string _voiceText = string.Empty;
    private string _lastVoiceTranscript = string.Empty;
    private long _voiceUntil;
    private int _dotPhase;
    private RectangleF _voiceRect;
    private RectangleF _voiceCapsuleRect;
    private RectangleF _voiceCloseRect;
    private int _voicePercent;
    private bool _voiceHover;

    private string _tool = AnnotationShapeKind.Stroke;
    private string _color = AnnotationPalette.Red;
    private AnnotationShape? _draft;
    private bool _drawing;
    private PointF _drawStartDoc;
    private bool _micHeld;
    private bool _allowClose;
    private bool _completed;
    private bool _disposed;
    private bool _voicePending;
    private bool _finishing;
    private long _finishDeadline;

    private readonly List<TextBox> _noteBoxes = new();
    private bool _syncingNotes;
    private readonly Dictionary<int, Bitmap> _thumbs = new();

    public AnnotationOverlayForm(
        Bitmap backdrop,
        Rectangle virtualBounds,
        Bitmap docImage,
        Rectangle docRect,
        float scale,
        AnnotationSession session,
        bool voiceAvailable,
        Action? onMicDown,
        Action? onMicUp,
        Func<VoiceDownloadStatus>? getVoiceDownloadStatus = null,
        Action? onRequestVoiceDownload = null)
    {
        _backdrop = backdrop;
        _virtualBounds = virtualBounds;
        _docImage = docImage;
        _docRect = docRect;
        _scale = scale <= 0 ? 1f : scale;
        _docClient = new RectangleF(docRect.X - virtualBounds.X, docRect.Y - virtualBounds.Y, docImage.Width * _scale, docImage.Height * _scale);
        _session = session;
        _voiceAvailable = voiceAvailable;
        _onMicDown = onMicDown;
        _onMicUp = onMicUp;
        _getVoiceDownloadStatus = getVoiceDownloadStatus;
        _onRequestVoiceDownload = onRequestVoiceDownload;

        _fontUi95 = AnnotationTheme.PixelFont(AnnotationTheme.FontUi, 13f);
        _fontUi90 = AnnotationTheme.PixelFont(AnnotationTheme.FontUi, 12f);
        _fontUi105 = AnnotationTheme.PixelFont(AnnotationTheme.FontUi, 14f);
        _fontDigits = AnnotationTheme.PixelFont(AnnotationTheme.FontDigits, ScaleFontPx(PanelBadgeFontDip), FontStyle.Bold);
        _panelNoteFont = AnnotationTheme.PixelFont(AnnotationTheme.FontUi, ScaleFontPx(PanelNoteFontDip));
        _noteBoxBaseFont = _panelNoteFont;
        _panelCountFont = AnnotationTheme.PixelFont(AnnotationTheme.FontUi, ScaleFontPx(PanelCountFontDip));
        _fontVoiceDot = AnnotationTheme.PixelFont(AnnotationTheme.FontDigits, 14f, FontStyle.Bold);

        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        Bounds = virtualBounds;
        TopMost = true;
        ShowInTaskbar = false;
        KeyPreview = true;
        DoubleBuffered = true;
        BackColor = AnnotationTheme.PanelDark;
        Text = "屏幕批注";
        Cursor = Cursors.Cross;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.Opaque, true);

        _session.Changed += OnSessionChanged;
        RecomputeLayout();
        SyncNoteBoxes();
        _timer = new System.Windows.Forms.Timer { Interval = 120 };
        _timer.Tick += (_, _) => OnTimerTick();
        _timer.Start();
    }

    /// <summary>受保护画面/截图全黑时的提示文案（托盘气泡与顶部提示条共用）。</summary>
    public const string ProtectedMessage = ToastProtected;

    /// <summary>点击「完成」后为 true；取消/关闭则为 false。</summary>
    public bool Completed => _completed;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x00000080; // WS_EX_TOOLWINDOW
            return cp;
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    /// <summary>DIP → 物理像素（四舍五入，0.5 进位：与规范 §3.2 几何尺寸列一致）。</summary>
    private int Px(float dip) => (int)Math.Round(dip * _uiScale, MidpointRounding.AwayFromZero);

    /// <summary>字体字号 DIP → 物理像素（.NET 默认四舍五入到偶数：与规范 §3.2 字号列一致）。</summary>
    private float ScaleFontPx(float dip) => (float)Math.Round(dip * _uiScale);

    /// <summary>
    /// 覆盖层窗口所在显示器的实际 DPI。托盘进程清单为 DPI-Unaware（仅批注线程切到 PMv2），
    /// 此时 WinForms 的 Form.DeviceDpi 会返回 96，必须直接向窗口查询 GetDpiForWindow（实测 150%→144、125%→120）。
    /// </summary>
    private int EffectiveDpi()
    {
        if (IsHandleCreated)
        {
            try
            {
                var dpi = (int)GetDpiForWindow(Handle);
                if (dpi > 0)
                {
                    return dpi;
                }
            }
            catch
            {
                // 老系统无该 API 时退回 WinForms 口径
            }
        }
        var fallback = DeviceDpi;
        return fallback > 0 ? fallback : 96;
    }

    /// <summary>按覆盖层所在显示器 DPI 刷新面板缩放与面板专用字体（DPI 变化时重排并重建字体）。</summary>
    private void UpdateUiScale(bool force = false)
    {
        if (!IsHandleCreated)
        {
            return;
        }
        var dpi = EffectiveDpi();
        var scale = dpi > 0 ? dpi / 96f : 1f;
        if (!force && dpi == _uiDpi && _uiDpi != 0)
        {
            return;
        }
        _uiDpi = dpi;
        _uiScale = scale;
        RebuildPanelFonts();
        DisposeThumbs();
    }

    private void RebuildPanelFonts()
    {
        var oldNote = _panelNoteFont;
        var oldBase = _noteBoxBaseFont;
        var oldCount = _panelCountFont;
        var oldDigits = _fontDigits;
        _panelNoteFont = AnnotationTheme.PixelFont(AnnotationTheme.FontUi, ScaleFontPx(PanelNoteFontDip));
        // WinForms 对子控件显式字体的自动 DPI 放大系数 = 实际窗口 DPI / 控件初始 DeviceDpi。
        var baseDpi = DeviceDpi > 0 ? DeviceDpi : 96;
        var winDpi = EffectiveDpi();
        var autoScale = winDpi > 0 ? winDpi / (float)baseDpi : 1f;
        var basePx = autoScale > 0.01f ? ScaleFontPx(PanelNoteFontDip) / autoScale : ScaleFontPx(PanelNoteFontDip);
        _noteBoxBaseFont = AnnotationTheme.PixelFont(AnnotationTheme.FontUi, basePx);
        _panelCountFont = AnnotationTheme.PixelFont(AnnotationTheme.FontUi, ScaleFontPx(PanelCountFontDip));
        _fontDigits = AnnotationTheme.PixelFont(AnnotationTheme.FontDigits, ScaleFontPx(PanelBadgeFontDip), FontStyle.Bold);
        foreach (var box in _noteBoxes)
        {
            // 已有句柄的控件字体已由 WinForms 按 DPI 缩放并缓存，不再改写（.NET 10 在该场景下不会清缓存）。
            if (!box.IsHandleCreated)
            {
                box.Font = _noteBoxBaseFont;
            }
        }
        _retiredFonts.Add(oldNote);
        if (!ReferenceEquals(oldBase, oldNote))
        {
            _retiredFonts.Add(oldBase);
        }
        _retiredFonts.Add(oldCount);
        _retiredFonts.Add(oldDigits);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        UpdateUiScale(true);
        Relayout();
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        UpdateUiScale(true);
        Relayout();
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        UpdateUiScale();
        Relayout();
        Activate();
        Focus();
    }

    // ───────────────────────────── 对外入口（批注线程） ─────────────────────────────

    /// <summary>把一句语音转写追加到当前选中标记（没有标记时自动创建「标记 1」），返回写入的标记序号（1 起）。</summary>
    public int AppendNoteText(string text)
    {
        if (_disposed || string.IsNullOrWhiteSpace(text))
        {
            return 0;
        }
        var mark = _session.EnsureNoteTarget();
        var index = mark.Index - 1;
        _session.SetNote(index, mark.Note + text);
        _lastVoiceTranscript = text;
        return mark.Index;
    }

    /// <summary>语音进入录音态：状态条「● 正在听…」绿点。</summary>
    public void ShowVoiceListening()
    {
        if (_disposed) return;
        _voicePending = true;
        _voiceKind = VoiceKindListening;
        _voiceText = VoiceListeningText;
        _lastVoiceTranscript = string.Empty;
        _voiceUntil = 0;
        Invalidate();
    }

    /// <summary>语音进入识别态：状态条「● 识别中…」黄点。</summary>
    public void ShowVoiceDecoding()
    {
        if (_disposed) return;
        _voicePending = true;
        _voiceKind = VoiceKindDecoding;
        _voiceText = _finishing ? VoiceWaitingText : VoiceDecodingText;
        _voiceUntil = 0;
        Invalidate();
    }

    /// <summary>识别结果：成功 → 写入标记说明；若用户已点完成则此后再收尾提交，失败/超时不丢批注。</summary>
    public void ShowVoiceResult(bool ok, int markIndex)
    {
        if (_disposed) return;
        _voicePending = false;
        _voiceKind = VoiceKindResult;
        _voiceOk = ok;
        var transcript = _lastVoiceTranscript.Trim();
        _voiceText = ok
            ? (transcript.Length > 0 ? $"已转写：{transcript}" : $"已写入标记 {markIndex}")
            : VoiceEmptyText;
        _voiceUntil = Environment.TickCount64 + (ok ? 5000 : 3000);
        if (_finishing)
        {
            _finishing = false;
            _finishDeadline = 0;
            if (ok)
            {
                CompleteNow();
                return;
            }
            _voiceText = "语音未识别，批注未提交";
            _voiceUntil = Environment.TickCount64 + 3000;
            ShowToast(ToastVoiceFailed, 4000);
            return;
        }
        Invalidate();
    }

    /// <summary>引导态判定（未下载/下载中/成功/失败四态共用 40px 引导条）。</summary>
    private static bool IsVoiceGuideKind(string kind) =>
        kind is VoiceKindGuideNotReady or VoiceKindGuideDownloading or VoiceKindGuideSuccess or VoiceKindGuideFailed;

    /// <summary>当前引导态是否带右侧胶囊。</summary>
    private bool HasVoiceCapsule =>
        _voiceKind is VoiceKindGuideNotReady or VoiceKindGuideDownloading or VoiceKindGuideFailed;

    /// <summary>胶囊逐字文案（下载中为「下载中…」，失败为「重试」）。</summary>
    private string VoiceCapsuleText => _voiceKind switch
    {
        VoiceKindGuideNotReady => VoiceCapsuleDownloadText,
        VoiceKindGuideDownloading => VoiceCapsuleDownloadingText,
        VoiceKindGuideFailed => VoiceCapsuleRetryText,
        _ => string.Empty
    };

    /// <summary>胶囊可点态：未下载与失败可点，下载中灰底禁点。</summary>
    private bool VoiceCapsuleEnabled =>
        _voiceKind is VoiceKindGuideNotReady or VoiceKindGuideFailed;

    /// <summary>鼠标是否位于可点的胶囊或失败态「×」上。</summary>
    private bool IsVoiceGuideAction(Point p) =>
        (VoiceCapsuleEnabled && _voiceCapsuleRect.Contains(p))
        || (_voiceKind == VoiceKindGuideFailed && _voiceCloseRect.Contains(p));

    /// <summary>
    /// 语音不可用（麦克风触发）：按当前下载阶段展示引导态。
    /// 未下载→黄色引导条 +「下载模型」；下载中→进度；失败→重试；已就绪→仅恢复麦克风可用。
    /// </summary>
    public void ShowVoiceNotReady()
    {
        if (_disposed) return;
        var status = _getVoiceDownloadStatus?.Invoke() ?? new VoiceDownloadStatus(VoiceDownloadPhase.Idle, 0);
        switch (status.Phase)
        {
            case VoiceDownloadPhase.Downloading:
                _voiceKind = VoiceKindGuideDownloading;
                _voicePercent = Math.Clamp(status.Percent, 0, 100);
                _voiceText = string.Format(VoiceGuideDownloadingFormat, _voicePercent);
                _voiceUntil = 0;
                break;
            case VoiceDownloadPhase.Succeeded:
                // 模型已就绪（下载成功但原会话尚未刷新）：恢复麦克风可用并展示成功态
                _voiceAvailable = true;
                _voiceKind = VoiceKindGuideSuccess;
                _voiceText = VoiceGuideSuccessText;
                _voiceUntil = Environment.TickCount64 + VoiceGuideSuccessMs;
                break;
            case VoiceDownloadPhase.Failed:
                _voiceKind = VoiceKindGuideFailed;
                _voiceText = VoiceGuideFailedText;
                _voiceUntil = 0;
                break;
            default:
                _voiceKind = VoiceKindGuideNotReady;
                _voiceText = VoiceGuideNotReadyText;
                _voiceUntil = 0;
                break;
        }
        Invalidate();
    }

    /// <summary>下载进度回调（批注线程）：引导条可见时切到「下载中」态并刷新百分比。</summary>
    public void ShowVoiceDownloadProgress(int percent)
    {
        if (_disposed) return;
        _voicePercent = Math.Clamp(percent, 0, 100);
        if (!IsVoiceGuideKind(_voiceKind))
        {
            return;
        }
        _voiceKind = VoiceKindGuideDownloading;
        _voiceText = string.Format(VoiceGuideDownloadingFormat, _voicePercent);
        _voiceUntil = 0;
        Invalidate();
    }

    /// <summary>下载成功（批注线程）：麦克风运行时置为可用；引导条成功态 2.5s 自动隐藏。</summary>
    public void ShowVoiceDownloadSucceeded()
    {
        if (_disposed) return;
        _voiceAvailable = true;
        if (!IsVoiceGuideKind(_voiceKind))
        {
            Invalidate();
            return;
        }
        _voiceKind = VoiceKindGuideSuccess;
        _voiceText = VoiceGuideSuccessText;
        _voiceUntil = Environment.TickCount64 + VoiceGuideSuccessMs;
        Invalidate();
    }

    /// <summary>下载失败（批注线程）：引导条常驻失败文案 + 「重试」胶囊 + 关闭「×」。</summary>
    public void ShowVoiceDownloadFailed()
    {
        if (_disposed) return;
        if (!IsVoiceGuideKind(_voiceKind))
        {
            return;
        }
        _voiceKind = VoiceKindGuideFailed;
        _voiceText = VoiceGuideFailedText;
        _voiceUntil = 0;
        Invalidate();
    }

    /// <summary>隐藏语音状态条（停止录音/关闭批注时调用）。</summary>
    public void HideVoiceState()
    {
        if (_disposed || _voiceKind == VoiceKindNone || IsVoiceGuideKind(_voiceKind))
        {
            return;
        }
        _voiceKind = VoiceKindNone;
        Invalidate();
    }

    /// <summary>顶部提示条（黑块/复制失败等）：黑色 70% 圆角 6、白字，默认展示 3s。</summary>
    public void ShowToast(string text, int milliseconds = 3000)
    {
        if (_disposed) return;
        _toast = text ?? string.Empty;
        _toastUntil = Environment.TickCount64 + Math.Max(500, milliseconds);
        Invalidate();
    }

    /// <summary>截图全黑告警（受保护画面）：顶部提示条 3s。</summary>
    public void ShowProtectedToast() => ShowToast(ToastProtected);

    // ───────────────────────────── 绘制状态变化 ─────────────────────────────

    private void OnSessionChanged()
    {
        DisposeThumbs();
        if (_session.SelectedIndex >= 0)
        {
            var visible = Math.Max(1, _visibleRows);
            if (_session.SelectedIndex < _panelRowOffset)
            {
                _panelRowOffset = _session.SelectedIndex;
            }
            else if (_session.SelectedIndex >= _panelRowOffset + visible)
            {
                _panelRowOffset = _session.SelectedIndex - visible + 1;
            }
        }
        Relayout();
    }

    private void Relayout()
    {
        RecomputeLayout();
        SyncNoteBoxes();
        Invalidate();
    }

    private void OnTimerTick()
    {
        if (_disposed) return;
        var now = Environment.TickCount64;
        var changed = false;
        if (_voiceKind is VoiceKindListening or VoiceKindDecoding)
        {
            _dotPhase++;
            changed = true;
        }
        if (_voiceKind == VoiceKindResult && now >= _voiceUntil)
        {
            _voiceKind = VoiceKindNone;
            changed = true;
        }
        if (_voiceKind == VoiceKindGuideSuccess && now >= _voiceUntil)
        {
            _voiceKind = VoiceKindNone;
            changed = true;
        }
        if (_finishing && now >= _finishDeadline)
        {
            // 识别超时不默默提交半截内容：留在批注页，用户可重试或再次点完成只交现有文字
            _finishing = false;
            _finishDeadline = 0;
            _voicePending = false;
            _voiceKind = VoiceKindResult;
            _voiceOk = false;
            _voiceText = VoiceTimeoutText;
            _voiceUntil = now + 4000;
            ShowToast(ToastVoiceTimeout, 4000);
            changed = true;
        }
        if (_toast.Length > 0 && now >= _toastUntil)
        {
            _toast = string.Empty;
            changed = true;
        }
        if (changed)
        {
            Invalidate();
        }
    }

    // ───────────────────────────── 布局 ─────────────────────────────

    private void RecomputeLayout()
    {
        UpdateUiScale();
        var w = ClientSize.Width;
        var h = ClientSize.Height;
        if (w <= 0 || h <= 0)
        {
            return;
        }
        LayoutToolbar(w, h);
        LayoutPanel(w, h);
        LayoutVoiceRect(w, h);
    }

    private void LayoutToolbar(int w, int h)
    {
        _toolbarHits.Clear();
        const float pad = 8f;
        var total = pad + (ToolButton * 3 + ToolGap * 2) + SepWidth + (Swatch * 5 + ToolGap * 4) + SepWidth
                    + (ToolButton * 3 + ToolGap * 2) + SepWidth + ToolButton + SepWidth + DoneWidth + 8 + CancelWidth + pad;
        var tx = _docClient.X + (_docClient.Width - total) / 2f;
        tx = Math.Clamp(tx, 8f, Math.Max(8f, w - total - 8f));
        var ty = _docClient.Y - ToolbarGap - ToolbarHeight;
        if (ty < 8f)
        {
            ty = _docClient.Bottom + ToolbarGap;
        }
        if (ty + ToolbarHeight > h - 8f)
        {
            ty = 8f; // 全屏选区上下都放不下：贴顶覆盖
        }
        _toolbarRect = new RectangleF(tx, ty, total, ToolbarHeight);
        float x = tx + pad;
        var by = ty + (ToolbarHeight - ToolButton) / 2f;
        for (var i = 0; i < 3; i++)
        {
            _toolbarHits.Add(("tool-" + ToolKinds[i], new RectangleF(x, by, ToolButton, ToolButton)));
            x += ToolButton + ToolGap;
        }
        x += SepWidth - ToolGap;
        var sy = ty + (ToolbarHeight - Swatch) / 2f;
        for (var i = 0; i < AnnotationPalette.All.Length; i++)
        {
            _toolbarHits.Add(("color-" + i, new RectangleF(x, sy, Swatch, Swatch)));
            x += Swatch + ToolGap;
        }
        x += SepWidth - ToolGap;
        foreach (var id in new[] { "undo", "redo", "clear" })
        {
            _toolbarHits.Add((id, new RectangleF(x, by, ToolButton, ToolButton)));
            x += ToolButton + ToolGap;
        }
        x += SepWidth - ToolGap;
        _toolbarHits.Add(("mic", new RectangleF(x, by, ToolButton, ToolButton)));
        x += ToolButton + SepWidth;
        _toolbarHits.Add(("done", new RectangleF(x, ty + (ToolbarHeight - 28) / 2f, DoneWidth, 28)));
        x += DoneWidth + 8;
        _toolbarHits.Add(("cancel", new RectangleF(x, ty + (ToolbarHeight - 28) / 2f, CancelWidth, 28)));

        // 清除确认气泡：跟随工具条，优先在其下方 6px，放不下放上方
        const float bw = 280f;
        const float bh = 44f;
        var clearRect = _toolbarHits.FirstOrDefault(t => t.Id == "clear").Rect;
        var bx = Math.Clamp(clearRect.X + clearRect.Width / 2f - bw / 2f, 8f, Math.Max(8f, w - bw - 8f));
        var bY = _toolbarRect.Bottom + 6f;
        if (bY + bh > h - 8f)
        {
            bY = _toolbarRect.Top - 6f - bh;
        }
        _clearBubbleRect = new RectangleF(bx, bY, bw, bh);
        _clearConfirmRect = new RectangleF(bx + bw - 8f - 56f - 6f - 56f, bY + 9f, 56f, 26f);
        _clearCancelRect = new RectangleF(bx + bw - 8f - 56f, bY + 9f, 56f, 26f);
    }

    private void LayoutPanel(int w, int h)
    {
        _panelRows.Clear();
        _panelCollapsed = false;
        var marks = _session.Document.Marks;
        var count = marks.Count;
        var panelW = Px(PanelWidthDip);
        var rowH = Px(PanelRowHeightDip);
        var topPad = Px(PanelPadDip);
        var countH = Px(PanelCountHeightDip);
        var entryInset = Px(PanelEntryInsetDip);
        var needH = count == 0
            ? (float)Px(PanelEmptyHeightDip)
            : topPad + count * rowH + countH + topPad;
        var maxPanelH = Math.Max(96f, Math.Min(h - 16f, _docClient.Height));
        var panelH = Math.Min(needH, maxPanelH);
        var px = _docClient.Right + PanelGap;
        if (px + panelW > w - 8f)
        {
            px = _docClient.Left - PanelGap - panelW; // 右侧放不下 → 左侧外 8px
        }
        var noRoom = px < 8f;
        if (noRoom)
        {
            // 两侧都放不下：只有用户未点开折叠小条时才收起；点开后覆盖在屏幕右缘
            if (!_panelPinnedOpen)
            {
                _panelCollapsed = true;
                _panelRect = RectangleF.Empty; // 折叠态清空旧面板区域，避免吞掉画布点击
                var ch = Math.Min(PanelCollapsedH, h - 16f);
                _collapsedRect = new RectangleF(w - 8f - PanelCollapsedW, Math.Clamp(_docClient.Y + (_docClient.Height - ch) / 2f, 8f, Math.Max(8f, h - 8f - ch)), PanelCollapsedW, ch);
                _visibleRows = 0;
                return;
            }
            px = Math.Max(8f, w - 8f - panelW);
        }
        else
        {
            // 两侧任一侧放得下时恢复正常外侧布局，并清除强制展开
            _panelPinnedOpen = false;
        }
        var py = Math.Clamp(_docClient.Y, 8f, Math.Max(8f, h - 8f - panelH));
        _panelRect = new RectangleF(px, py, panelW, panelH);
        _visibleRows = Math.Max(1, (int)Math.Floor((panelH - topPad - countH - topPad) / rowH));
        _panelRowOffset = Math.Clamp(_panelRowOffset, 0, Math.Max(0, count - _visibleRows));
        var shown = Math.Min(_visibleRows, count - _panelRowOffset);
        var delSize = Px(PanelDeleteDip);
        var upperTop = Px(PanelUpperTopDip);
        for (var i = 0; i < shown; i++)
        {
            var idx = _panelRowOffset + i;
            var entry = new RectangleF(px + entryInset, py + topPad + i * rowH, panelW - entryInset * 2f, rowH);
            var del = new RectangleF(entry.Right - entryInset - delSize, entry.Y + upperTop, delSize, delSize);
            _panelRows.Add((idx, entry, del));
        }
    }

    private void LayoutVoiceRect(int w, int h)
    {
        var text = VoiceDisplayText();
        if (text.Length == 0)
        {
            _voiceRect = RectangleF.Empty;
            _voiceCapsuleRect = RectangleF.Empty;
            _voiceCloseRect = RectangleF.Empty;
            return;
        }
        var size = TextRenderer.MeasureText(text, _fontUi105);
        var isGuide = IsVoiceGuideKind(_voiceKind);
        float width;
        if (isGuide)
        {
            // 引导条宽度 = 左右 12 + 点 16 + 间隙 6 + 文案 + 可选胶囊（间隔 12 + 92；失败再 + 4 + 20）
            width = VoiceGuidePadding + 16f + VoiceGuideTextDotGap + size.Width + VoiceGuideTextSlack + VoiceGuidePadding;
            if (HasVoiceCapsule)
            {
                width += VoiceGuideCapsuleGap + VoiceGuideCapsuleWidth;
                if (_voiceKind == VoiceKindGuideFailed)
                {
                    width += VoiceGuideCloseGap + VoiceGuideCloseSize;
                }
            }
            width = Math.Max(120f, width);
        }
        else
        {
            width = Math.Min(Math.Max(120f, w - 32f), Math.Max(120f, 12f + 16f + 6f + size.Width + 34f));
        }
        var height = isGuide ? VoiceGuideHeight : VoiceBarHeight;
        _voiceRect = new RectangleF((w - width) / 2f, h - VoiceBarBottom - height, width, height);
        _voiceCapsuleRect = RectangleF.Empty;
        _voiceCloseRect = RectangleF.Empty;
        if (HasVoiceCapsule)
        {
            var capX = _voiceRect.Right - VoiceGuidePadding - VoiceGuideCapsuleWidth;
            if (_voiceKind == VoiceKindGuideFailed)
            {
                capX -= VoiceGuideCloseGap + VoiceGuideCloseSize;
            }
            _voiceCapsuleRect = new RectangleF(
                capX,
                _voiceRect.Y + (_voiceRect.Height - VoiceGuideCapsuleHeight) / 2f,
                VoiceGuideCapsuleWidth,
                VoiceGuideCapsuleHeight);
            if (_voiceKind == VoiceKindGuideFailed)
            {
                _voiceCloseRect = new RectangleF(
                    _voiceCapsuleRect.Right + VoiceGuideCloseGap,
                    _voiceRect.Y + (_voiceRect.Height - VoiceGuideCloseSize) / 2f,
                    VoiceGuideCloseSize,
                    VoiceGuideCloseSize);
            }
        }
    }

    // ───────────────────────────── 子控件：说明输入框 ─────────────────────────────

    /// <summary>
    /// 说明输入框：保持 TextBox 既有属性和行为，仅补齐长说明在 ScrollBars=None 下的鼠标滚轮纵向滚动
    /// （原生多行 Edit 无 WS_VSCROLL 时不响应 WM_MOUSEWHEEL；规范 §3.3 要求框内滚轮可纵向滚动）。
    /// </summary>
    private sealed class NoteTextBox : TextBox
    {
        private const uint EmLinesScroll = 0x00B6;
        private const uint EmGetFirstVisibleLine = 0x00CE;

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            if (!IsHandleCreated || e.Delta == 0)
            {
                base.OnMouseWheel(e);
                return;
            }
            var totalLines = GetLineFromCharIndex(Math.Max(0, TextLength - 1)) + 1;
            var visibleLines = Math.Max(1, ClientSize.Height / Math.Max(1, Font.Height));
            if (totalLines <= visibleLines)
            {
                base.OnMouseWheel(e);
                return;
            }
            var wheelLines = SystemInformation.MouseWheelScrollLines;
            if (wheelLines <= 0)
            {
                wheelLines = 3;
            }
            var notches = Math.Max(1, (int)Math.Round(Math.Abs(e.Delta) / 120.0));
            var step = Math.Max(1, notches * wheelLines);
            var first = (int)SendMessage(Handle, EmGetFirstVisibleLine, IntPtr.Zero, IntPtr.Zero);
            var maxFirst = Math.Max(0, totalLines - visibleLines);
            var target = Math.Clamp(first + (e.Delta < 0 ? step : -step), 0, maxFirst);
            var diff = target - first;
            if (diff != 0)
            {
                SendMessage(Handle, EmLinesScroll, IntPtr.Zero, (IntPtr)diff);
            }
        }
    }

    private TextBox CreateNoteBox()
    {
        var box = new NoteTextBox
        {
            Multiline = true,
            AcceptsReturn = false,
            WordWrap = true,
            BorderStyle = BorderStyle.None,
            BackColor = Color.FromArgb(38, 44, 52),
            ForeColor = Color.White,
            Font = _noteBoxBaseFont,
            PlaceholderText = "填写说明，或按住说话",
            MaxLength = 2000,
            ScrollBars = ScrollBars.None,
            AutoSize = false,
            TabStop = false,
        };
        box.TextChanged += (_, _) =>
        {
            if (_syncingNotes || box.Tag is not int idx)
            {
                return;
            }
            _session.SetNote(idx, box.Text);
        };
        box.Enter += (_, _) =>
        {
            if (box.Tag is int idx)
            {
                _session.Select(idx);
            }
        };
        box.Click += (_, _) =>
        {
            if (box.Tag is int idx)
            {
                _session.Select(idx);
            }
        };
        return box;
    }

    private void SyncNoteBoxes()
    {
        _syncingNotes = true;
        try
        {
            var marks = _session.Document.Marks;
            while (_noteBoxes.Count < marks.Count)
            {
                var created = CreateNoteBox();
                _noteBoxes.Add(created);
                Controls.Add(created);
            }
            while (_noteBoxes.Count > marks.Count)
            {
                var last = _noteBoxes[^1];
                _noteBoxes.RemoveAt(_noteBoxes.Count - 1);
                Controls.Remove(last);
                last.Dispose();
            }
            for (var i = 0; i < _noteBoxes.Count; i++)
            {
                var box = _noteBoxes[i];
                box.Tag = i;
                RectangleF entry = RectangleF.Empty;
                foreach (var row in _panelRows)
                {
                    if (row.Index == i)
                    {
                        entry = row.Rect;
                        break;
                    }
                }
                var visible = !_panelCollapsed && entry.Width > 0;
                if (box.Visible != visible)
                {
                    box.Visible = visible;
                }
                if (!visible)
                {
                    continue;
                }
                var noteLeft = Px(PanelNoteLeftDip);
                var noteRect = new Rectangle(
                    (int)entry.X + noteLeft,
                    (int)entry.Y + Px(PanelNoteTopDip),
                    Math.Max(Px(24f), (int)entry.Width - noteLeft * 2),
                    Px(PanelNoteHeightDip));
                if (box.Bounds != noteRect)
                {
                    box.Bounds = noteRect;
                }
                if (box.Text != marks[i].Note)
                {
                    var keepCaret = box.Focused;
                    box.Text = marks[i].Note;
                    if (keepCaret)
                    {
                        box.SelectionStart = box.TextLength;
                    }
                }
            }
        }
        finally
        {
            _syncingNotes = false;
        }
    }

    /// <summary>新画一笔后聚焦其说明框（规范 §③：自动选中并聚焦该标记的说明框）。</summary>
    private void FocusNoteBox(int index)
    {
        if (index < 0 || index >= _noteBoxes.Count)
        {
            return;
        }
        var box = _noteBoxes[index];
        if (box.Visible)
        {
            box.Focus();
            box.SelectionStart = box.TextLength;
        }
    }

    // ───────────────────────────── 绘制 ─────────────────────────────

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
        RecomputeLayout();

        g.DrawImageUnscaled(_backdrop, 0, 0);
        // 文档图：放大保持清晰（最近邻），缩小用高质量双三次
        g.InterpolationMode = _scale >= 1f ? InterpolationMode.NearestNeighbor : InterpolationMode.HighQualityBicubic;
        g.DrawImage(_docImage, _docClient.X, _docClient.Y, _docImage.Width * _scale, _docImage.Height * _scale);

        foreach (var mark in _session.Document.Marks)
        {
            foreach (var shape in mark.Shapes)
            {
                AnnotationRenderer.DrawShape(g, shape, _docClient.X, _docClient.Y, _scale);
            }
        }
        if (_draft is not null)
        {
            AnnotationRenderer.DrawShape(g, _draft, _docClient.X, _docClient.Y, _scale);
        }

        DrawToolbar(g);
        DrawPanel(g);
        if (_clearConfirm)
        {
            DrawClearConfirm(g);
        }
        DrawVoiceBar(g);
        DrawToast(g);
    }

    private void DrawToolbar(Graphics g)
    {
        AnnotationTheme.FillRound(g, _toolbarRect, 8f, AnnotationTheme.PanelDark92);
        var white = Color.White;
        var dim = Color.FromArgb(102, 255, 255, 255);
        foreach (var (id, rect) in _toolbarHits)
        {
            if (id.StartsWith("tool-", StringComparison.Ordinal))
            {
                var kind = id.Substring(5);
                var selected = _tool == kind;
                DrawToolGlyph(g, rect, kind, selected ? AnnotationTheme.Green : white);
                if (selected)
                {
                    // 选中：图标变绿 + 下方 2px 绿线
                    using var bar = new SolidBrush(AnnotationTheme.Green);
                    g.FillRectangle(bar, rect.X + 6f, _toolbarRect.Bottom - 3f, rect.Width - 12f, 2f);
                }
                continue;
            }
            if (id.StartsWith("color-", StringComparison.Ordinal))
            {
                var idx = int.Parse(id.Substring(6));
                var color = AnnotationPalette.ToColor(AnnotationPalette.All[idx]);
                using (var brush = new SolidBrush(color))
                {
                    g.FillEllipse(brush, rect.X, rect.Y, rect.Width, rect.Height);
                }
                if (AnnotationPalette.All[idx] == _color)
                {
                    using var ring = new Pen(Color.White, 2f);
                    g.DrawEllipse(ring, rect.X - 2f, rect.Y - 2f, rect.Width + 4f, rect.Height + 4f);
                }
                continue;
            }
            switch (id)
            {
                case "undo":
                    DrawUndoGlyph(g, rect, false, _session.CanUndo ? white : dim);
                    break;
                case "redo":
                    DrawUndoGlyph(g, rect, true, _session.CanRedo ? white : dim);
                    break;
                case "clear":
                    DrawClearGlyph(g, rect, _session.SelectedMark is { Shapes.Count: > 0 } ? white : dim);
                    break;
                case "mic":
                    DrawMicGlyph(g, rect, _voiceKind is VoiceKindListening or VoiceKindDecoding ? AnnotationTheme.Green : (_voiceAvailable ? white : dim));
                    break;
                case "done":
                    AnnotationTheme.DrawCapsule(g, rect, true, "完成", _fontUi90);
                    break;
                case "cancel":
                    AnnotationTheme.DrawTextCentered(g, "取消", _fontUi90, Color.FromArgb(220, 230, 240), rect);
                    break;
            }
        }
    }

    private static void DrawToolGlyph(Graphics g, RectangleF rect, string kind, Color color)
    {
        using var pen = new Pen(color, 2f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        var x = rect.X;
        var y = rect.Y;
        switch (kind)
        {
            case AnnotationShapeKind.Rect:
                g.DrawRectangle(pen, x + 8f, y + 10f, 16f, 12f);
                break;
            case AnnotationShapeKind.Arrow:
                g.DrawLine(pen, x + 8f, y + 23f, x + 24f, y + 10f);
                g.DrawLine(pen, x + 24f, y + 10f, x + 17f, y + 11f);
                g.DrawLine(pen, x + 24f, y + 10f, x + 23f, y + 17f);
                break;
            default:
                g.DrawLines(pen, new[]
                {
                    new PointF(x + 7f, y + 22f), new PointF(x + 11f, y + 12f), new PointF(x + 15f, y + 21f),
                    new PointF(x + 19f, y + 11f), new PointF(x + 25f, y + 18f)
                });
                break;
        }
    }

    private static void DrawUndoGlyph(Graphics g, RectangleF rect, bool mirrored, Color color)
    {
        using var pen = new Pen(color, 2f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        var state = g.Save();
        if (mirrored)
        {
            g.TranslateTransform(rect.X + rect.Width, rect.Y);
            g.ScaleTransform(-1f, 1f);
            // 镜像后以 (0,0) 为左上角绘制
            g.DrawArc(pen, 8f, 10f, 14f, 14f, -160f, -240f);
            g.DrawLine(pen, 8.5f, 17f, 8.5f, 11.5f);
            g.DrawLine(pen, 8.5f, 17f, 14f, 17f);
            g.Restore(state);
            return;
        }
        g.DrawArc(pen, rect.X + 9f, rect.Y + 10f, 14f, 14f, -20f, 240f);
        // 箭头：指向左下
        g.DrawLine(pen, rect.X + 9.5f, rect.Y + 13f, rect.X + 9.5f, rect.Y + 19f);
        g.DrawLine(pen, rect.X + 9.5f, rect.Y + 19f, rect.X + 15.5f, rect.Y + 19f);
        g.Restore(state);
    }

    private static void DrawClearGlyph(Graphics g, RectangleF rect, Color color)
    {
        using var pen = new Pen(color, 2f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        var x = rect.X;
        var y = rect.Y;
        // 扫帚：斜柄 + 刷头
        g.DrawLine(pen, x + 23f, y + 8f, x + 15f, y + 16f);
        g.DrawLines(pen, new[]
        {
            new PointF(x + 9f, y + 16f), new PointF(x + 17f, y + 16f), new PointF(x + 20f, y + 24f),
            new PointF(x + 10f, y + 24f), new PointF(x + 9f, y + 16f)
        });
    }

    private static void DrawMicGlyph(Graphics g, RectangleF rect, Color color)
    {
        using var pen = new Pen(color, 2f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        var x = rect.X;
        var y = rect.Y;
        g.DrawEllipse(pen, x + 13f, y + 7f, 6f, 12f);
        g.DrawArc(pen, x + 9f, y + 12f, 14f, 11f, 20f, 140f);
        g.DrawLine(pen, x + 16f, y + 24f, x + 16f, y + 27f);
        g.DrawLine(pen, x + 12f, y + 27f, x + 20f, y + 27f);
    }

    private void DrawPanel(Graphics g)
    {
        if (_panelCollapsed)
        {
            AnnotationTheme.FillRound(g, _collapsedRect, 8f, AnnotationTheme.PanelDark92);
            var state = g.Save();
            g.TranslateTransform(_collapsedRect.X + _collapsedRect.Width / 2f, _collapsedRect.Y + _collapsedRect.Height / 2f);
            g.RotateTransform(-90f);
            AnnotationTheme.DrawTextCentered(g, "批注素材", _fontUi95, Color.White, new RectangleF(-48f, -10f, 96f, 20f));
            g.Restore(state);
            AnnotationTheme.DrawTextCentered(g, "◂", _fontUi90, AnnotationTheme.Green, new RectangleF(_collapsedRect.X, _collapsedRect.Y + 4f, _collapsedRect.Width, 18f));
            return;
        }
        AnnotationTheme.FillRound(g, _panelRect, 8f, AnnotationTheme.PanelDark92);
        var marks = _session.Document.Marks;
        if (_panelRows.Count == 0)
        {
            AnnotationTheme.DrawTextLeft(g, "暂无标记，画一笔试试", _panelCountFont, Color.FromArgb(170, 182, 196), new RectangleF(_panelRect.X + Px(10f), _panelRect.Y + Px(PanelPadDip), _panelRect.Width - Px(20f), Px(24f)));
        }
        var badgeSize = Px(PanelBadgeDip);
        var thumbW = Px(PanelThumbWDip);
        var thumbH = Px(PanelThumbHDip);
        var deleteInset = Px(PanelDeleteInsetDip);
        var deletePen = Math.Max(1, Px(2f));
        foreach (var (index, entry, del) in _panelRows)
        {
            if (index < 0 || index >= marks.Count)
            {
                continue;
            }
            var mark = marks[index];
            if (index == _session.SelectedIndex)
            {
                AnnotationTheme.DrawRound(g, entry, Px(PanelSelectedRadiusDip), AnnotationTheme.Green, Px(PanelSelectedBorderDip));
            }
            // 序号徽标：40 DIP 绿圆白字（沿上段 54 DIP 垂直居中）
            var badge = new RectangleF(entry.X + Px(PanelPadDip), entry.Y + Px(PanelBadgeTopDip), badgeSize, badgeSize);
            using (var brush = new SolidBrush(AnnotationTheme.Green))
            {
                g.FillEllipse(brush, badge);
            }
            AnnotationTheme.DrawTextCentered(g, mark.Index.ToString(), _fontDigits, Color.White, badge);
            // 裁剪缩略图 96×54 DIP
            var thumb = ThumbFor(index, mark);
            var thumbRect = new RectangleF(entry.X + Px(PanelThumbLeftDip), entry.Y + Px(PanelUpperTopDip), thumbW, thumbH);
            if (thumb is not null)
            {
                g.DrawImage(thumb, thumbRect);
            }
            // 删除「×」：条目右上角 20×20 DIP（线条随 DPI 等比放大）
            using (var pen = new Pen(Color.FromArgb(200, 215, 230), deletePen))
            {
                g.DrawLine(pen, del.X + deleteInset, del.Y + deleteInset, del.Right - deleteInset, del.Bottom - deleteInset);
                g.DrawLine(pen, del.Right - deleteInset, del.Y + deleteInset, del.X + deleteInset, del.Bottom - deleteInset);
            }
        }
        // 底部计数（空态面板较矮，与空态提示重叠，故空态不画计数）
        if (marks.Count > 0)
        {
            var countH = Px(PanelCountHeightDip);
            AnnotationTheme.DrawTextLeft(g, $"标记数：{marks.Count}", _panelCountFont, Color.FromArgb(200, 212, 226), new RectangleF(_panelRect.X + Px(10f), _panelRect.Bottom - countH - Px(PanelCountBottomDip), _panelRect.Width - Px(20f), countH));
        }
    }

    private void DrawClearConfirm(Graphics g)
    {
        AnnotationTheme.FillRound(g, _clearBubbleRect, 8f, AnnotationTheme.PanelDark92);
        AnnotationTheme.DrawTextLeft(g, "清除本标记全部笔迹？", _fontUi90, Color.White, new RectangleF(_clearBubbleRect.X + 12f, _clearBubbleRect.Y, _clearConfirmRect.X - _clearBubbleRect.X - 16f, _clearBubbleRect.Height));
        AnnotationTheme.FillRound(g, _clearConfirmRect, 6f, AnnotationTheme.Red);
        AnnotationTheme.DrawTextCentered(g, "清除", _fontUi90, Color.White, _clearConfirmRect);
        AnnotationTheme.DrawRound(g, _clearCancelRect, 6f, Color.FromArgb(120, 132, 146), 1f);
        AnnotationTheme.DrawTextCentered(g, "取消", _fontUi90, Color.FromArgb(220, 230, 240), _clearCancelRect);
    }

    private string VoiceDisplayText()
    {
        if (_voiceKind == VoiceKindNone)
        {
            return string.Empty;
        }
        if (_voiceKind is VoiceKindListening or VoiceKindDecoding)
        {
            var dots = new string('.', 1 + (_dotPhase / 2) % 3);
            return _voiceText + dots;
        }
        return _voiceText;
    }

    private void DrawVoiceBar(Graphics g)
    {
        var text = VoiceDisplayText();
        if (text.Length == 0 || _voiceRect.Width <= 0)
        {
            return;
        }
        LayoutVoiceRect(ClientSize.Width, ClientSize.Height);
        var color = _voiceKind switch
        {
            VoiceKindListening => AnnotationTheme.Green,
            VoiceKindDecoding => AnnotationTheme.Yellow,
            VoiceKindResult => _voiceOk ? AnnotationTheme.Green : AnnotationTheme.Red,
            VoiceKindGuideNotReady or VoiceKindGuideDownloading => AnnotationTheme.Yellow,
            VoiceKindGuideSuccess => AnnotationTheme.Green,
            VoiceKindGuideFailed => AnnotationTheme.Red,
            _ => AnnotationTheme.Red
        };
        AnnotationTheme.FillRound(g, _voiceRect, 8f, AnnotationTheme.PanelDark);
        // 状态圆点 + 文案
        var dotRect = new RectangleF(_voiceRect.X + 12f, _voiceRect.Y, 16f, _voiceRect.Height);
        AnnotationTheme.DrawTextCentered(g, "●", _fontVoiceDot, color, dotRect);
        var textRight = IsVoiceGuideKind(_voiceKind)
            ? (HasVoiceCapsule ? _voiceCapsuleRect.X - VoiceGuideCapsuleGap : _voiceRect.Right - VoiceGuidePadding)
            : _voiceRect.Right - 10f;
        var textLeft = _voiceRect.X + 34f;
        AnnotationTheme.DrawTextLeft(g, text, _fontUi105, Color.White, new RectangleF(textLeft, _voiceRect.Y, Math.Max(0f, textRight - textLeft), _voiceRect.Height));
        // 引导条右侧胶囊：未下载「下载模型」/ 下载中灰底禁用 / 失败「重试」+ 「×」
        if (HasVoiceCapsule)
        {
            if (VoiceCapsuleEnabled)
            {
                AnnotationTheme.DrawCapsule(g, _voiceCapsuleRect, true, VoiceCapsuleText, _fontUi95);
            }
            else
            {
                AnnotationTheme.FillRound(g, _voiceCapsuleRect, _voiceCapsuleRect.Height / 2f, Color.FromArgb(70, 80, 90));
                AnnotationTheme.DrawTextCentered(g, VoiceCapsuleText, _fontUi95, Color.FromArgb(102, 255, 255, 255), _voiceCapsuleRect);
            }
        }
        if (_voiceKind == VoiceKindGuideFailed && _voiceCloseRect.Width > 0)
        {
            // 与标记删除「×」同款：20×20 内缩 5px 的两条 2px 线，这里是白色
            using var pen = new Pen(Color.White, 2f);
            g.DrawLine(pen, _voiceCloseRect.X + 5f, _voiceCloseRect.Y + 5f, _voiceCloseRect.Right - 5f, _voiceCloseRect.Bottom - 5f);
            g.DrawLine(pen, _voiceCloseRect.Right - 5f, _voiceCloseRect.Y + 5f, _voiceCloseRect.X + 5f, _voiceCloseRect.Bottom - 5f);
        }
    }

    private void DrawToast(Graphics g)
    {
        if (_toast.Length == 0)
        {
            return;
        }
        var size = TextRenderer.MeasureText(_toast, _fontUi95);
        var bw = Math.Min(ClientSize.Width - 16f, size.Width + 32f);
        var rect = new RectangleF((ClientSize.Width - bw) / 2f, ToastTop, bw, ToastHeight);
        AnnotationTheme.FillRound(g, rect, 6f, Color.FromArgb(178, 0, 0, 0));
        AnnotationTheme.DrawTextCentered(g, _toast, _fontUi95, Color.White, rect);
    }

    // ───────────────────────────── 缩略图缓存 ─────────────────────────────

    private Bitmap? ThumbFor(int index, AnnotationMark mark)
    {
        if (_thumbs.TryGetValue(index, out var cached))
        {
            return cached;
        }
        try
        {
            using var crop = AnnotationRenderer.RenderMarkCrop(_docImage, mark);
            var thumbW = Math.Max(1, Px(PanelThumbWDip));
            var thumbH = Math.Max(1, Px(PanelThumbHDip));
            var bmp = new Bitmap(thumbW, thumbH, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.FromArgb(45, 52, 62));
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                var ratio = Math.Min((float)thumbW / crop.Width, (float)thumbH / crop.Height);
                var dw = Math.Max(1, (int)(crop.Width * ratio));
                var dh = Math.Max(1, (int)(crop.Height * ratio));
                g.DrawImage(crop, (thumbW - dw) / 2, (thumbH - dh) / 2, dw, dh);
            }
            _thumbs[index] = bmp;
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    private void DisposeThumbs()
    {
        foreach (var bmp in _thumbs.Values)
        {
            bmp.Dispose();
        }
        _thumbs.Clear();
    }

    // ───────────────────────────── 鼠标 / 键盘 ─────────────────────────────

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left)
        {
            return;
        }
        var p = e.Location;
        FocusCanvas();
        // 语音引导条：仅胶囊（下载/重试）与失败态「×」响应；条其余区域无动作且不透传画布
        LayoutVoiceRect(ClientSize.Width, ClientSize.Height);
        if (IsVoiceGuideKind(_voiceKind) && _voiceRect.Contains(p))
        {
            if (_voiceKind == VoiceKindGuideFailed && _voiceCloseRect.Contains(p))
            {
                _voiceKind = VoiceKindNone;
                _voiceHover = false;
                Cursor = Cursors.Cross;
                Invalidate();
                return;
            }
            if (VoiceCapsuleEnabled && _voiceCapsuleRect.Contains(p))
            {
                _onRequestVoiceDownload?.Invoke();
                // 立即切换为下载中（灰底禁点），避免等待托盘线程回调期间重复点击
                ShowVoiceDownloadProgress(0);
            }
            return;
        }
        // 清除确认气泡：点外部先收起
        if (_clearConfirm)
        {
            if (_clearConfirmRect.Contains(p))
            {
                _clearConfirm = false;
                _session.ClearSelectedMark();
                Invalidate();
                return;
            }
            if (_clearCancelRect.Contains(p))
            {
                _clearConfirm = false;
                Invalidate();
                return;
            }
            _clearConfirm = false;
            Invalidate();
            return;
        }
        foreach (var (id, rect) in _toolbarHits)
        {
            if (rect.Contains(p))
            {
                ClickToolbarItem(id);
                return;
            }
        }
        if (_panelCollapsed)
        {
            if (_collapsedRect.Contains(p))
            {
                // 点击右缘折叠小条：强制展开面板
                _panelPinnedOpen = true;
                _panelRowOffset = 0;
                Relayout();
                return;
            }
            // 折叠态下点击画布其他位置不拦，继续往下走落笔逻辑
        }
        foreach (var row in _panelRows)
        {
            if (row.DeleteRect.Contains(p))
            {
                _session.DeleteMark(row.Index);
                return;
            }
            if (row.Rect.Contains(p))
            {
                _session.Select(row.Index);
                FocusNoteBox(row.Index);
                return;
            }
        }
        if (_panelRect.Contains(p))
        {
            return; // 面板空白/滚动区不落笔
        }
        if (_docClient.Contains(p))
        {
            BeginDraw(p);
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        LayoutVoiceRect(ClientSize.Width, ClientSize.Height);
        var hover = IsVoiceGuideKind(_voiceKind) && IsVoiceGuideAction(e.Location);
        if (hover != _voiceHover)
        {
            _voiceHover = hover;
            Cursor = hover ? Cursors.Hand : Cursors.Cross;
        }
        if (_drawing)
        {
            UpdateDraw(e.Location);
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button != MouseButtons.Left)
        {
            return;
        }
        if (_micHeld)
        {
            _micHeld = false;
            _onMicUp?.Invoke();
            return;
        }
        if (!_drawing)
        {
            return;
        }
        _drawing = false;
        var shape = _draft;
        _draft = null;
        if (shape is null)
        {
            Invalidate();
            return;
        }
        var pts = shape.PointList();
        if (!IsMeaningful(shape))
        {
            Invalidate();
            return;
        }
        _session.AddMark(shape);
        FocusNoteBox(_session.SelectedIndex);
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        if (_panelCollapsed || !_panelRect.Contains(e.Location))
        {
            return;
        }
        // 面板内滚轮翻动标记行
        var delta = e.Delta > 0 ? -1 : 1;
        var maxOffset = Math.Max(0, _session.Document.Marks.Count - Math.Max(1, _visibleRows));
        var next = Math.Clamp(_panelRowOffset + delta, 0, maxOffset);
        if (next != _panelRowOffset)
        {
            _panelRowOffset = next;
            Relayout();
        }
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == Keys.Escape)
        {
            if (_clearConfirm)
            {
                _clearConfirm = false;
                Invalidate();
                return true;
            }
            CancelSession();
            return true;
        }
        if (keyData == Keys.Enter)
        {
            CompleteSession();
            return true;
        }
        // 说明框聚焦时 Tab 不再写入说明框：焦点回到画布（规范 §③ 键盘全集不占用 Tab）
        if (keyData == Keys.Tab || keyData == (Keys.Shift | Keys.Tab))
        {
            FocusCanvas();
            return true;
        }
        // 会话快捷键优先于说明框：即使说明框聚焦，1–5 换色与 Ctrl+Z/Ctrl+Y 撤销/重做也由覆盖层处理；
        // 普通字符输入与 Ctrl+C/V/A/X 等文本快捷键仍交给说明框。
        if (keyData == (Keys.Control | Keys.Z))
        {
            _session.Undo();
            return true;
        }
        if (keyData == (Keys.Control | Keys.Y))
        {
            _session.Redo();
            return true;
        }
        if ((keyData & Keys.Modifiers) == Keys.None)
        {
            var code = keyData & Keys.KeyCode;
            var digit = -1;
            if (code >= Keys.D1 && code <= Keys.D5)
            {
                digit = code - Keys.D1;
            }
            else if (code >= Keys.NumPad1 && code <= Keys.NumPad5)
            {
                digit = code - Keys.NumPad1;
            }
            if (digit >= 0)
            {
                _color = AnnotationPalette.All[digit];
                Invalidate();
                return true;
            }
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    /// <summary>把焦点从说明框收回画布（点击画布/工具条、按 Tab 时调用），使键盘快捷键可用。</summary>
    private void FocusCanvas()
    {
        if (ActiveControl is TextBox)
        {
            ActiveControl = null;
        }
        if (!Focused)
        {
            Focus();
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_allowClose)
        {
            // Alt+F4 / 系统关闭 = 取消（规范 §③）
            e.Cancel = true;
            CancelSession();
            return;
        }
        base.OnFormClosing(e);
    }

    private void ClickToolbarItem(string id)
    {
        switch (id)
        {
            case "tool-stroke":
            case "tool-rect":
            case "tool-arrow":
                _tool = id.Substring(5);
                Invalidate();
                return;
            case "undo":
                _session.Undo();
                return;
            case "redo":
                _session.Redo();
                return;
            case "clear":
                _clearConfirm = true;
                RecomputeLayout();
                Invalidate();
                return;
            case "mic":
                if (_finishing) return;
                if (!_voiceAvailable)
                {
                    ShowVoiceNotReady();
                    return;
                }
                _micHeld = true;
                Capture = true;
                _onMicDown?.Invoke();
                return;
            case "done":
                CompleteSession();
                return;
            case "cancel":
                CancelSession();
                return;
        }
        if (id.StartsWith("color-", StringComparison.Ordinal) && int.TryParse(id.Substring(6), out var ci) && ci >= 0 && ci < AnnotationPalette.All.Length)
        {
            _color = AnnotationPalette.All[ci];
            Invalidate();
        }
    }

    private void BeginDraw(Point p)
    {
        if (_panelCollapsed == false && _panelRect.Contains(p))
        {
            return;
        }
        var doc = ToDoc(p);
        _drawStartDoc = doc;
        _drawing = true;
        Capture = true;
        _draft = _tool == AnnotationShapeKind.Stroke
            ? AnnotationShape.Create(AnnotationShapeKind.Stroke, _color, new[] { doc })
            : AnnotationShape.Create(_tool, _color, new[] { doc, doc });
        Invalidate();
    }

    private void UpdateDraw(Point p)
    {
        if (_draft is null)
        {
            return;
        }
        var doc = ToDoc(p);
        if (_tool == AnnotationShapeKind.Stroke)
        {
            var pts = _draft.PointList();
            if (pts.Count > 0)
            {
                var last = pts[^1];
                var dx = doc.X - last.X;
                var dy = doc.Y - last.Y;
                if (dx * dx + dy * dy < 1.5f * 1.5f)
                {
                    return;
                }
            }
            pts.Add(doc);
            _draft.Points = Flatten(pts);
        }
        else
        {
            _draft.Points = new[] { (double)_drawStartDoc.X, (double)_drawStartDoc.Y, (double)doc.X, (double)doc.Y };
        }
        Invalidate();
    }

    /// <summary>落笔点：屏幕坐标 → 文档像素，夹在文档范围内（避免画到图外导出时看不见）。</summary>
    private PointF ToDoc(Point p)
    {
        var x = (p.X - _docClient.X) / _scale;
        var y = (p.Y - _docClient.Y) / _scale;
        x = Math.Clamp(x, 0f, Math.Max(0, _docImage.Width - 1));
        y = Math.Clamp(y, 0f, Math.Max(0, _docImage.Height - 1));
        return new PointF(x, y);
    }

    private static double[] Flatten(List<PointF> pts)
    {
        var flat = new double[pts.Count * 2];
        for (var i = 0; i < pts.Count; i++)
        {
            flat[i * 2] = pts[i].X;
            flat[i * 2 + 1] = pts[i].Y;
        }
        return flat;
    }

    /// <summary>是否是一次有意义的落笔：笔至少两个点；矩形/箭头两端距离大于 2 文档像素。</summary>
    private static bool IsMeaningful(AnnotationShape shape)
    {
        var pts = shape.PointList();
        if (pts.Count == 0)
        {
            return false;
        }
        if (shape.Kind == AnnotationShapeKind.Stroke)
        {
            return pts.Count >= 2;
        }
        if (pts.Count < 2)
        {
            return false;
        }
        var dx = pts[^1].X - pts[0].X;
        var dy = pts[^1].Y - pts[0].Y;
        return dx * dx + dy * dy >= 4f;
    }

    private void CompleteSession()
    {
        if (_disposed || _finishing)
        {
            return;
        }
        if (_voicePending)
        {
            // 语音仍在录音/识别：保留覆盖层，等待结果写入当前标记后再真正提交，避免截断语音
            _finishing = true;
            _finishDeadline = Environment.TickCount64 + VoiceFinishWaitMs;
            _voiceKind = VoiceKindDecoding;
            _voiceText = VoiceWaitingText;
            _voiceUntil = 0;
            ShowToast(ToastVoiceWaiting, 4000);
            return;
        }
        CompleteNow();
    }

    private void CompleteNow()
    {
        if (_completed)
        {
            return;
        }
        _finishing = false;
        _finishDeadline = 0;
        _completed = true;
        _allowClose = true;
        DialogResult = DialogResult.OK;
        Close();
    }

    private void CancelSession()
    {
        _finishing = false;
        _finishDeadline = 0;
        _voicePending = false;
        _completed = false;
        _allowClose = true;
        DialogResult = DialogResult.Cancel;
        Close();
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (!_disposed && IsHandleCreated)
        {
            Relayout();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            _session.Changed -= OnSessionChanged;
            _timer.Stop();
            _timer.Dispose();
            DisposeThumbs();
            foreach (var box in _noteBoxes)
            {
                box.Dispose();
            }
            _noteBoxes.Clear();
            _fontUi95.Dispose();
            _fontUi90.Dispose();
            _fontUi105.Dispose();
            _fontDigits.Dispose();
            _panelNoteFont.Dispose();
            if (!ReferenceEquals(_noteBoxBaseFont, _panelNoteFont))
            {
                _noteBoxBaseFont.Dispose();
            }
            _panelCountFont.Dispose();
            foreach (var font in _retiredFonts)
            {
                font.Dispose();
            }
            _retiredFonts.Clear();
            _fontVoiceDot.Dispose();
        }
        base.Dispose(disposing);
    }
}
