using System.Drawing;
using System.Windows.Forms;
using PengchuanTray.ScreenAnnotation.Domain;
using PengchuanTray.ScreenAnnotation.Infrastructure;
using PengchuanTray.VoiceInput.Domain;

namespace PengchuanTray.ScreenAnnotation.Application;

/// <summary>批注覆盖层语音模型下载引导的阶段（与托盘下载任务共用同一状态）。</summary>
internal enum VoiceDownloadPhase
{
    /// <summary>尚未发起下载（模型未就绪）。</summary>
    Idle,
    /// <summary>下载中。</summary>
    Downloading,
    /// <summary>下载成功，模型已就绪。</summary>
    Succeeded,
    /// <summary>下载失败。</summary>
    Failed
}

/// <summary>语音模型下载状态快照（阶段 + 0~100 进度）。</summary>
internal readonly record struct VoiceDownloadStatus(VoiceDownloadPhase Phase, int Percent);

/// <summary>
/// 屏幕批注控制器（用例层编排 + 独立 UI 线程宿主）：持有专用的 STA 批注线程，
/// 该线程切 PerMonitorV2（路线 A），进程整体保持 DPI-Unaware；所有 WinForms 窗体
/// （框选、批注、长截图控制条）都只在这条线程上创建与释放。
/// 公开方法线程安全：内部封送到批注线程执行。
/// </summary>
internal sealed class ScreenAnnotationController : IAnnotationNoteSink, IDisposable
{
    private const int LongPollIntervalMs = 500;
    private const int HotkeyId = 0x4651;
    private const string KindScreenshot = "Screenshot";
    private const string KindLong = "LongScreenshot";
    private const string LabelRegion = "区域截图";
    private const string LabelFull = "全屏截图";
    private const string LabelLong = "长截图";
    private const float MinLongFitScale = 0.05f;

    private readonly AppSettings _settings;
    private readonly AnnotationStore _store;
    private readonly Action<string> _log;
    private readonly Action<string, string> _notify;
    private readonly Func<bool>? _voiceReady;
    private readonly Action? _stopVoice;
    private readonly Action<VoiceGesture>? _voiceGesture;
    private readonly Action? _requestVoiceDownload;
    private readonly Action<string, string>? _notifySaved;
    private readonly Action<Action>? _runOnUi;
    private volatile VoiceDownloadPhase _voiceDownloadPhase = VoiceDownloadPhase.Idle;
    private volatile int _voiceDownloadPercent;

    private Thread? _thread;
    private readonly ManualResetEventSlim _ready = new(false);
    private Control? _dispatcher;
    private GlobalHotkey? _hotkey;
    private volatile bool _disposed;
    private volatile bool _noteSessionActive;
    private volatile int _lastVoiceMarkIndex;

    private bool _flowBusy;
    private AnnotationOverlayForm? _overlay;
    private Bitmap? _longShot;
    private Rectangle _longVirtual;
    private Rectangle _longSelection;
    private LongScreenshotStitcher? _longStitcher;
    private LongCaptureBarForm? _longBar;
    private System.Windows.Forms.Timer? _longTimer;
    private bool _longProcessing;

    public ScreenAnnotationController(
        AppSettings settings,
        Action<string> log,
        Action<string, string> notify,
        Func<bool>? voiceReady = null,
        Action? stopVoice = null,
        Action<VoiceGesture>? voiceGesture = null,
        Action? requestVoiceDownload = null,
        Action<string, string>? notifySaved = null,
        Action<Action>? runOnUi = null)
    {
        _settings = settings;
        _store = new AnnotationStore(settings);
        _log = log;
        _notify = notify;
        _voiceReady = voiceReady;
        _stopVoice = stopVoice;
        _voiceGesture = voiceGesture;
        _requestVoiceDownload = requestVoiceDownload;
        _notifySaved = notifySaved;
        _runOnUi = runOnUi;
        EnsureThread();
        Run(() => _store.ApplyAutoClean());
    }

    // ───────────────────────────── IAnnotationNoteSink（语音转写路由目标） ─────────────────────────────

    public bool IsNoteSessionActive => _noteSessionActive;

    public int LastVoiceMarkIndex => _lastVoiceMarkIndex;

    /// <summary>追加一句语音转写（可在任意线程调用）：封送到批注线程写入当前标记说明。</summary>
    public bool AppendSpokenText(string text)
    {
        if (!_noteSessionActive || string.IsNullOrWhiteSpace(text))
        {
            return false;
        }
        Run(() =>
        {
            var overlay = _overlay;
            if (overlay is null)
            {
                return;
            }
            var index = overlay.AppendNoteText(text);
            if (index > 0)
            {
                _lastVoiceMarkIndex = index;
            }
        });
        return true;
    }

    // ───────────────────────────── 对外入口（托盘线程调用，内部封送） ─────────────────────────────

    public void StartRegionCapture() => Run(() =>
    {
        if (!_flowBusy) RunCaptureCore(false);
    });

    public void StartLongCapture() => Run(() =>
    {
        if (!_flowBusy) RunCaptureCore(true);
    });

    /// <summary>全屏截图：直接抓整屏并进入批注覆盖层（不经选框）。</summary>
    public void StartFullScreenCapture() => Run(() =>
    {
        if (!_flowBusy) RunFullScreenCore();
    });

    /// <summary>重新注册全局热键（设置保存后调用）。</summary>
    public void RefreshHotkey() => Run(RegisterHotkeyCore);

    /// <summary>语音状态通知（由托盘线程在 DictationController 状态变化时调用）。</summary>
    public void NotifyVoiceState(DictationState state) => Run(() =>
    {
        var overlay = _overlay;
        if (overlay is null)
        {
            return;
        }
        if (state == DictationState.Recording)
        {
            overlay.ShowVoiceListening();
        }
        else if (state == DictationState.Decoding)
        {
            overlay.ShowVoiceDecoding();
        }
    });

    /// <summary>语音结果通知（ok=true 表示转写已写入标记说明）。</summary>
    public void NotifyVoiceOutcome(bool ok) => Run(() =>
    {
        var overlay = _overlay;
        if (overlay is null)
        {
            return;
        }
        overlay.ShowVoiceResult(ok, Math.Max(1, _lastVoiceMarkIndex));
    });

    /// <summary>语音模型下载开始（托盘线程调用；同步覆盖层进入「下载中」态）。</summary>
    public void NotifyVoiceDownloadStarted() => Run(() =>
    {
        _voiceDownloadPhase = VoiceDownloadPhase.Downloading;
        _voiceDownloadPercent = 0;
        _overlay?.ShowVoiceDownloadProgress(0);
    });

    /// <summary>语音模型下载进度（托盘线程调用；进度双通道与托盘菜单一致）。</summary>
    public void NotifyVoiceDownloadProgress(int percent) => Run(() =>
    {
        var value = Math.Clamp(percent, 0, 100);
        _voiceDownloadPhase = VoiceDownloadPhase.Downloading;
        _voiceDownloadPercent = value;
        _overlay?.ShowVoiceDownloadProgress(value);
    });

    /// <summary>语音模型下载结束（托盘线程调用；成功置麦克风可用并展示 2.5s 成功条，失败常驻重试）。</summary>
    public void NotifyVoiceDownloadCompleted(bool ok) => Run(() =>
    {
        _voiceDownloadPhase = ok ? VoiceDownloadPhase.Succeeded : VoiceDownloadPhase.Failed;
        if (ok)
        {
            _overlay?.ShowVoiceDownloadSucceeded();
        }
        else
        {
            _overlay?.ShowVoiceDownloadFailed();
        }
    });

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        try
        {
            var dispatcher = _dispatcher;
            if (dispatcher is not null && dispatcher.IsHandleCreated)
            {
                dispatcher.BeginInvoke(new Action(() =>
                {
                    try
                    {
                        if (_longTimer is not null || _longBar is not null)
                        {
                            FinishLongCapture(false);
                        }
                        ForegroundTracker.Uninstall();
                        _hotkey?.Dispose();
                        _hotkey = null;
                        _overlay?.Close();
                        System.Windows.Forms.Application.ExitThread();
                    }
                    catch (Exception ex)
                    {
                        _log("屏幕批注: 关闭线程异常 " + ex.Message);
                    }
                }));
            }
        }
        catch (Exception ex)
        {
            _log("屏幕批注: 关闭失败 " + ex.Message);
        }
        _disposed = true;
        try
        {
            _thread?.Join(1500);
        }
        catch
        {
            // 退出路径忽略
        }
    }

    // ───────────────────────────── 线程与封送 ─────────────────────────────

    private void EnsureThread()
    {
        if (_thread is not null)
        {
            return;
        }
        _thread = new Thread(ThreadMain) { IsBackground = true, Name = "ScreenAnnotation" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _ready.Wait(5000);
    }

    private void ThreadMain()
    {
        try
        {
            // 路线 A：只切当前线程的 DPI 感知；进程清单保持 Unaware
            AnnotationNative.SetThreadDpiAwarenessContext(new IntPtr(AnnotationNative.DpiAwarenessContextPerMonitorAwareV2));
            System.Windows.Forms.Application.EnableVisualStyles();
            _dispatcher = new Control();
            _dispatcher.CreateControl();
            ForegroundTracker.Install(_log);
            RegisterHotkeyCore();
            _ready.Set();
            System.Windows.Forms.Application.Run(new System.Windows.Forms.ApplicationContext());
        }
        catch (Exception ex)
        {
            _log("屏幕批注: 线程启动失败 " + ex);
            _ready.Set();
        }
    }

    /// <summary>封送到批注线程（同步调用时直接执行）；异常统一落日志，绝不逃进消息循环。</summary>
    private void Run(Action action)
    {
        if (_disposed)
        {
            return;
        }
        var dispatcher = _dispatcher;
        if (dispatcher is null || !dispatcher.IsHandleCreated)
        {
            EnsureThread();
            dispatcher = _dispatcher;
        }
        if (dispatcher is null || !dispatcher.IsHandleCreated)
        {
            return;
        }
        void Safe()
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                _log("屏幕批注: 执行异常 " + ex);
            }
        }
        try
        {
            if (dispatcher.InvokeRequired)
            {
                dispatcher.BeginInvoke(new Action(Safe));
            }
            else
            {
                Safe();
            }
        }
        catch (Exception ex)
        {
            _log("屏幕批注: 封送失败 " + ex.Message);
        }
    }

    // ───────────────────────────── 全局热键 ─────────────────────────────

    private void RegisterHotkeyCore()
    {
        if (_hotkey is not null)
        {
            _hotkey.Pressed -= OnHotkeyPressed;
            _hotkey.Dispose();
            _hotkey = null;
        }
        var text = _settings.ScreenAnnotationHotkey;
        if (string.IsNullOrWhiteSpace(text))
        {
            return; // 留空 = 不注册热键
        }
        var hk = new GlobalHotkey();
        hk.Pressed += OnHotkeyPressed;
        if (hk.Register(text, HotkeyId, out var code))
        {
            _hotkey = hk;
            _log($"屏幕批注: 热键已注册 {GlobalHotkey.Normalize(text) ?? text}");
        }
        else
        {
            hk.Dispose();
            _log($"屏幕批注: 热键注册失败 {text} 错误码={code}");
        }
    }

    private void OnHotkeyPressed()
    {
        if (_flowBusy)
        {
            return; // 正在框选/批注/长截图时不重入
        }
        // UI 规范 v2：Ctrl+Alt+S 改绑全屏截图并直接进入批注（区域框选已无菜单/热键入口）
        RunFullScreenCore();
    }

    // ───────────────────────────── 截图流程 ─────────────────────────────

    private Bitmap? CaptureOrNotify(Rectangle rect)
    {
        Bitmap shot;
        try
        {
            shot = Win32ScreenCapture.Capture(rect);
        }
        catch (Exception ex)
        {
            _log("屏幕批注: 截图失败 " + ex.Message);
            Notify("屏幕批注", "截图失败，请重试");
            return null;
        }
        if (Win32ScreenCapture.LooksBlack(shot))
        {
            shot.Dispose();
            Notify("屏幕批注", AnnotationOverlayForm.ProtectedMessage);
            return null;
        }
        return shot;
    }

    /// <summary>区域截图 / 长截图：冻结全屏 → 框选 → 批注或长截图。</summary>
    private void RunCaptureCore(bool scrollMode)
    {
        if (_flowBusy)
        {
            return;
        }
        _flowBusy = true;
        Bitmap? shot = null;
        try
        {
            var vb = AnnotationNative.VirtualScreenBounds();
            if (vb.Width <= 0 || vb.Height <= 0)
            {
                Notify("屏幕批注", "无法读取屏幕尺寸");
                _flowBusy = false;
                return;
            }
            shot = CaptureOrNotify(vb);
            if (shot is null)
            {
                _flowBusy = false;
                return;
            }
            SelectionOutcome outcome;
            Rectangle sel;
            using (var selection = new SelectionOverlayForm(shot, vb, scrollMode))
            {
                selection.ShowDialog();
                outcome = selection.Outcome;
                sel = selection.SelectedRect;
            }
            if (outcome == SelectionOutcome.Cancel || sel.Width <= 0 || sel.Height <= 0)
            {
                shot.Dispose();
                _flowBusy = false;
                return;
            }
            if (scrollMode)
            {
                // 所有权转交长截图流程；_flowBusy 保持 true 直到长截图结束
                var transfer = shot;
                shot = null;
                StartLongCaptureCore(transfer, vb, sel);
                return;
            }
            var doc = Crop(shot, vb, sel);
            var backdrop = shot;
            shot = null;
            RunAnnotateCore(backdrop, vb, doc, sel, 1f, KindScreenshot, outcome == SelectionOutcome.FullScreen ? LabelFull : LabelRegion);
            _flowBusy = false;
        }
        catch (Exception ex)
        {
            _log("屏幕批注: 截图流程异常 " + ex);
            Notify("屏幕批注", "截图失败，请重试");
            if (_longTimer is null)
            {
                _flowBusy = false;
            }
        }
        finally
        {
            shot?.Dispose();
        }
    }

    /// <summary>全屏截图（托盘菜单）：整屏直出批注覆盖层，不经选框。</summary>
    private void RunFullScreenCore()
    {
        _flowBusy = true;
        Bitmap? shot = null;
        try
        {
            var vb = AnnotationNative.VirtualScreenBounds();
            if (vb.Width <= 0 || vb.Height <= 0)
            {
                Notify("屏幕批注", "无法读取屏幕尺寸");
                _flowBusy = false;
                return;
            }
            shot = CaptureOrNotify(vb);
            if (shot is null)
            {
                _flowBusy = false;
                return;
            }
            var transfer = shot;
            shot = null;
            // 全屏时文档图就是整张冻结图（共享同一 Bitmap，由 RunAnnotateCore 只释放一次）
            RunAnnotateCore(transfer, vb, transfer, vb, 1f, KindScreenshot, LabelFull);
            _flowBusy = false;
        }
        catch (Exception ex)
        {
            _log("屏幕批注: 全屏截图异常 " + ex);
            Notify("屏幕批注", "截图失败，请重试");
            _flowBusy = false;
        }
        finally
        {
            shot?.Dispose();
        }
    }

    /// <summary>
    /// 从整屏冻结图里裁出选区：选区是虚拟屏物理坐标，冻结图 (0,0) 对应虚拟屏左上角，
    /// 所以源坐标要减去 virtualBounds 原点（多屏左/上扩展时原点为负）。
    /// </summary>
    private static Bitmap Crop(Bitmap shot, Rectangle virtualBounds, Rectangle rect)
    {
        var srcX = Math.Clamp(rect.X - virtualBounds.X, 0, Math.Max(0, shot.Width - 1));
        var srcY = Math.Clamp(rect.Y - virtualBounds.Y, 0, Math.Max(0, shot.Height - 1));
        var w = Math.Clamp(rect.Width, 1, shot.Width - srcX);
        var h = Math.Clamp(rect.Height, 1, shot.Height - srcY);
        var crop = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(crop);
        g.DrawImage(shot, new Rectangle(0, 0, w, h), srcX, srcY, w, h, GraphicsUnit.Pixel);
        return crop;
    }

    // ───────────────────────────── 长截图 ─────────────────────────────

    private void StartLongCaptureCore(Bitmap shot, Rectangle vb, Rectangle sel)
    {
        var initial = Crop(shot, vb, sel);
        var stitcher = new LongScreenshotStitcher();
        stitcher.Append(initial, out _);
        initial.Dispose();
        _longShot = shot;
        _longVirtual = vb;
        _longSelection = sel;
        _longStitcher = stitcher;
        _longBar = new LongCaptureBarForm(sel, vb, OnLongDone, OnLongCancel);
        _longBar.SetStatus("请滚动页面开始长截图");
        _longBar.Show();
        _longTimer = new System.Windows.Forms.Timer { Interval = LongPollIntervalMs };
        _longTimer.Tick += (_, _) => OnLongTick();
        _longTimer.Start();
        _log($"屏幕批注: 长截图开始 选区={sel.Width}x{sel.Height}");
    }

    private void OnLongDone() => FinishLongCapture(true);

    private void OnLongCancel() => FinishLongCapture(false);

    private void OnLongTick()
    {
        var stitcher = _longStitcher;
        var bar = _longBar;
        if (_disposed || stitcher is null || bar is null || _longProcessing)
        {
            return;
        }
        _longProcessing = true;
        try
        {
            Bitmap frame;
            try
            {
                frame = Win32ScreenCapture.Capture(_longSelection);
            }
            catch (Exception ex)
            {
                _log("屏幕批注: 长截图取帧失败 " + ex.Message);
                bar.SetStatus("取帧失败，重试中…");
                return;
            }
            using (frame)
            {
                var added = stitcher.Append(frame, out var error);
                if (added > 0)
                {
                    bar.SetStatus($"已拼接 {stitcher.FrameCount} 帧 · 继续滚动");
                }
                else if (added == 0)
                {
                    // 画面未滚动：保持等待/继续滚动提示
                    bar.SetStatus(stitcher.FrameCount == 1 ? "请滚动页面开始长截图" : $"已拼接 {stitcher.FrameCount} 帧 · 继续滚动");
                }
                else if (added < 0 && !string.IsNullOrEmpty(error))
                {
                    bar.SetStatus(error);
                }
            }
        }
        catch (Exception ex)
        {
            _log("屏幕批注: 长截图拼接异常 " + ex.Message);
        }
        finally
        {
            _longProcessing = false;
        }
    }

    /// <summary>结束长截图：annotate=true 进入批注覆盖层；否则只清理并释放。</summary>
    private void FinishLongCapture(bool annotate)
    {
        var stitcher = _longStitcher;
        var shot = _longShot;
        var vb = _longVirtual;
        _longStitcher = null;
        _longShot = null;
        Bitmap? canvas = stitcher?.Snapshot();
        stitcher?.Dispose();
        if (_longTimer is not null)
        {
            _longTimer.Stop();
            _longTimer.Dispose();
            _longTimer = null;
        }
        if (_longBar is not null)
        {
            _longBar.Hide();
            _longBar.Dispose();
            _longBar = null;
        }
        _longProcessing = false;
        if (!annotate || shot is null || canvas is null)
        {
            canvas?.Dispose();
            shot?.Dispose();
            _flowBusy = false;
            return;
        }
        // 自适应居中显示：只缩小不放大，四周留 12px
        var fit = Math.Min(1f, Math.Min((vb.Width - 24f) / canvas.Width, (vb.Height - 24f) / canvas.Height));
        fit = Math.Max(MinLongFitScale, fit);
        var dispW = Math.Max(1, (int)Math.Round(canvas.Width * fit));
        var dispH = Math.Max(1, (int)Math.Round(canvas.Height * fit));
        var docRect = new Rectangle(vb.X + (vb.Width - dispW) / 2, vb.Y + (vb.Height - dispH) / 2, dispW, dispH);
        try
        {
            RunAnnotateCore(shot, vb, canvas, docRect, fit, KindLong, LabelLong);
        }
        catch (Exception ex)
        {
            _log("屏幕批注: 长截图进入批注失败 " + ex);
            Notify("屏幕批注", "屏幕批注出错，请重试");
        }
        _flowBusy = false;
    }

    // ───────────────────────────── 批注覆盖层 ─────────────────────────────

    /// <summary>在批注线程上显示批注覆盖层（模态）。接管并释放 backdrop 与 docImage（同一对象只释放一次）。</summary>
    private void RunAnnotateCore(Bitmap backdrop, Rectangle vb, Bitmap docImage, Rectangle docRect, float scale, string kind, string label)
    {
        var document = new AnnotationDocument
        {
            Id = AnnotationStore.NewId(),
            CreatedAt = DateTime.Now,
            SourceKind = kind,
            SourceLabel = label,
            PixelWidth = docImage.Width,
            PixelHeight = docImage.Height,
            OriginalPath = kind == KindLong ? "long.png" : "original.png"
        };
        var session = new AnnotationSession(document);
        // 会话开始只启用语音路由，不得自动起录；必须由用户按住麦克风/长按中键/F8 触发，
        // 否则一次轻点会被“会话自动起录 + 松开即停”变成 0.1s 近静音而误以为语音失效。
        var voiceOn = _settings.ScreenAnnotationVoiceNoteEnabled && (_voiceReady?.Invoke() ?? false);
        AnnotationOverlayForm? overlay = null;
        var injectionTarget = ForegroundTracker.Capture();
        _log($"[批注注入] 批注开始前目标 [{injectionTarget}]");
        try
        {
            overlay = new AnnotationOverlayForm(
                backdrop,
                vb,
                docImage,
                docRect,
                scale,
                session,
                voiceOn,
                OnMicDown,
                OnMicUp,
                () => new VoiceDownloadStatus(_voiceDownloadPhase, _voiceDownloadPercent),
                _requestVoiceDownload);
            _overlay = overlay;
            _lastVoiceMarkIndex = 0;
            _noteSessionActive = true;
            overlay.ShowDialog();
            if (overlay.Completed)
            {
                var saved = false;
                var savedText = string.Empty;
                try
                {
                    var dir = _store.Save(document, docImage);
                    _log($"屏幕批注: 已保存 {document.Marks.Count} 个标记 → {dir}");
                    savedText = document.Marks.Count > 0
                        ? $"已保存 {document.Marks.Count} 个标记，点此打开批注素材"
                        : "已保存截图（未添加标记），点此打开批注素材";
                    saved = true;
                }
                catch (Exception ex)
                {
                    _log("屏幕批注: 保存失败 " + ex);
                    Notify("屏幕批注", "批注素材保存失败，请检查保存位置是否可写");
                }
                // 保存失败也继续交付：内存里的批注图与说明仍可用，不因落盘异常丢掉本次注入
                try
                {
                    // SendInput 需要前台线程语义：托盘启动时把交付封送到 UI 线程；独立夹具可传同步封送器
                    Action deliver = () => AnnotationDelivery.TryDeliver(injectionTarget, document, docImage, _log, _notify);
                    if (_runOnUi is null)
                    {
                        deliver();
                    }
                    else
                    {
                        _runOnUi(deliver);
                    }
                }
                catch (Exception ex)
                {
                    _log($"[批注注入] 交付异常 {ex.GetType().Name}: {ex.Message}");
                    Notify("屏幕批注", "批注已保存，但自动注入失败；请从批注素材手动复制");
                }
                if (saved)
                {
                    if (_notifySaved is not null)
                    {
                        _notifySaved("屏幕批注", savedText);
                    }
                    else
                    {
                        Notify("屏幕批注", savedText);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _log("屏幕批注: 批注覆盖层异常 " + ex);
            Notify("屏幕批注", "屏幕批注出错，请重试");
        }
        finally
        {
            _noteSessionActive = false;
            _overlay = null;
            overlay?.Dispose();
            if (voiceOn)
            {
                try
                {
                    _stopVoice?.Invoke();
                }
                catch (Exception ex)
                {
                    _log("屏幕批注: 停止语音失败 " + ex.Message);
                }
            }
            if (!ReferenceEquals(backdrop, docImage))
            {
                backdrop.Dispose();
            }
            docImage.Dispose();
        }
    }

    /// <summary>工具条麦克风按下：模拟「按住说话」起点手势（复用既有 DictationController）。</summary>
    private void OnMicDown()
    {
        _voiceGesture?.Invoke(new VoiceGesture(VoiceGestureKind.MiddleLongPressStart, TimeSpan.Zero));
    }

    /// <summary>工具条麦克风松开：结束录音并转写（转写由 RoutingTextSink 写入当前标记说明）。</summary>
    private void OnMicUp()
    {
        _voiceGesture?.Invoke(new VoiceGesture(VoiceGestureKind.MiddlePressEnd, TimeSpan.Zero));
    }

    private void Notify(string title, string text)
    {
        try
        {
            _notify(title, text);
        }
        catch (Exception ex)
        {
            _log("屏幕批注: 通知失败 " + ex.Message);
        }
    }
}
