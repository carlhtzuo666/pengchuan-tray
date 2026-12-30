using System.Diagnostics;
using System.Linq;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using System.Security.Cryptography;
using Microsoft.Win32;
using QRCoder;

namespace PengchuanTray;

/// <summary>
/// 托盘应用上下文：常驻托盘、盯住 mDNS、按设置自动打开手机局域网页或接收发件箱。
/// 设计约束（与需求文档 V1.7 一致）：
///   · T1 不监听端口、不装服务，只做「发现 + 打开/下载」；
///   · 局域网优先；发现不到手机时按设置退回云端账号取件页。
/// </summary>
public sealed class TrayContext : ApplicationContext
{
    /// <summary>
    /// 贴传站点域名（托盘端唯一事实源）。
    /// 与手机端 harmony-share\...\common\Constants.ets 的 SITE_HOST、
    /// module.json5 的 Application Linking host 必须一致——改域名时三处同步。
    /// </summary>
    private const string SiteBase = "https://share.ailinkfree.com";
    private const string CloudPickupUrl = SiteBase + "/t/";
    /// <summary>
    /// 文件投递时，若发件箱里没有「未接收过」的新文件（自动接收已全部拉过），
    /// 最多回溯投递最近这么多个，避免用户的「发送文件」操作静默无响应。
    /// </summary>
    private const int FileDeliverFallbackCount = 3;

    /// <summary>
    /// 等待「分享就绪」的最长时间（毫秒）。方案③ 下手机先发帧、后建分享，
    /// 托盘轮询 shareResolve 直到记录出现。
    ///
    /// 2026-12-06 实测修正：原设 8 秒，但相机原图/PDF 往往 3~8 MB，
    /// 热点上行（约 1 Mbps）需要 25~60 秒，8 秒必然误判失败
    /// （日志表现为「尝试=18次 SHARE_NOT_FOUND」然后整条投递失败）。
    /// 改为 45 秒，并配合退避轮询（见 DeliverFromCloudAsync），
    /// 既覆盖大文件又不至于把服务端限频打爆。
    /// </summary>
    private const int CloudPendingWaitMs = 45000;

    /// <summary>
    /// 云端取件页的实际打开地址。
    ///
    /// MSIX（Microsoft Store）形态下追加 <c>?from=store</c>：网页检测到该参数会隐藏
    /// 「从本站下载 Windows 客户端」区块，避免商店审核看到
    /// 「商店应用引导用户去第三方站点下载客户端」而产生疑问。
    /// 免安装版不带参数，网页表现完全不变。
    /// </summary>
    private static string CloudPickupPageUrl => AppRuntime.IsPackaged
        ? CloudPickupUrl + "?from=store"
        : CloudPickupUrl;

    private readonly NotifyIcon _icon;
    private readonly PhoneDiscovery _discovery = new();
    private readonly PhoneClient _phone = new();
    private readonly AppSettings _settings = AppSettings.Load();
    /// <summary>
    /// 主定时器。默认 2000ms（省电、够用）；实时同步输入开启后提到 500ms，
    /// 让「手机打字 → 电脑出现」的延迟压到感知不到的范围内。
    /// </summary>
    private readonly System.Windows.Forms.Timer _ticker = new() { Interval = NormalPollMs };
    /// <summary>常规轮询间隔（毫秒）</summary>
    private const int NormalPollMs = 2000;
    /// <summary>实时同步输入开启时的轮询间隔（毫秒）</summary>
    private const int RealtimePollMs = 500;
    /// <summary>触控板激活时的轮询间隔：拖拽要跟手，必须比实时同步更快</summary>
    private const int MousePollMs = 30;

    /// <summary>
    /// 最后一次「发现且 ping 验证成功」的手机。理由（2026-11-21 真实故障）：
    /// 发现机制（mDNS 5353 / 自定义组播）依赖本机网络环境，**并不可靠**——
    /// Windows 上 5353 常被系统 svchost 与旧版 Store 托盘占据，多播包会被抢走；
    /// 且手机切后台后 JS 定时器被系统暂停，组播/通告会停发（长时任务只保进程不保定时器）。
    /// 一旦发现结果变 null，文字轮询与发件箱轮询就全部直接返回，
    /// 表现为「边打边传 / 发送文字 / 上传文件突然全断」。
    /// 因此链路不能以「发现」为唯一前提：只要曾经 ping 通，就一直用它，
    /// 直到**请求真的失败**才在验证后丢弃（手机切后台时 HTTP 服务仍活着，必须继续用）。
    /// </summary>
    private DiscoveredPhone? _lastKnownPhone;
    /// <summary>上次「兜底请求失败后验证」的时间（UTC）：限制验证频率，避免每次失败都 ping</summary>
    private DateTime _lastVerifyAtUtc = DateTime.MinValue;
    /// <summary>兜底验证的最小间隔：两次失败验证至少隔 15 秒</summary>
    private static readonly TimeSpan VerifyMinGap = TimeSpan.FromSeconds(15);

    /// <summary>
    /// 解析当前应轮询的手机：优先实时发现结果；发现不到时退回「最后已知可用」的那台。
    /// **不设固定有效期**——手机切后台会停发通告，但其 HTTP 服务仍可用（长时任务保活），
    /// 此时必须继续用兜底地址轮询；手机下线/换地址由轮询失败触发验证后丢弃。
    /// </summary>
    private DiscoveredPhone? ResolvePhone()
    {
        return _discovery.Current ?? _lastKnownPhone;
    }

    /// <summary>记录「已验证可用」的手机（ping 成功后调用）</summary>
    private void RememberPhone(DiscoveredPhone phone)
    {
        _lastKnownPhone = phone;
        _lastVerifyAtUtc = DateTime.MinValue;
    }

    /// <summary>
    /// 兜底手机请求失败后的验证：ping 不通则丢弃兜底，等待重新发现。
    /// 带 15 秒节流——轮询每 500ms 一次，不能每次失败都发起 ping。
    /// </summary>
    private async Task VerifyLastKnownAsync(DiscoveredPhone phone, string where)
    {
        if (!ReferenceEquals(phone, _lastKnownPhone))
        {
            return; // 兜底已被更新（重新发现成功），无需验证
        }
        var now = DateTime.UtcNow;
        if (now - _lastVerifyAtUtc < VerifyMinGap)
        {
            return;
        }
        _lastVerifyAtUtc = now;
        if (await _phone.PingAsync(phone, timeoutMs: 600))
        {
            return; // ping 仍通：只是本轮请求偶发失败，继续用
        }
        Log($"兜底手机 {phone.Display} ping 失效（{where}），丢弃等待重新发现");
        _lastKnownPhone = null;
    }

    private readonly ToolStripMenuItem _statusItem;
    private readonly ToolStripMenuItem _openLanItem;
    private readonly ToolStripMenuItem _receiveItem;
    private readonly ToolStripMenuItem _autoOpenItem;
    private readonly ToolStripMenuItem _autoDownloadItem;
    private readonly ToolStripMenuItem _startupItem;
    /// <summary>资源管理器右键菜单开关（右键文件 → 发送到手机）</summary>
    private readonly ToolStripMenuItem _shellItem;
    private readonly ToolStripMenuItem _qrStickerItem;
    private readonly ToolStripMenuItem _qrUniversalItem;
    private readonly ToolStripMenuItem _qrListenItem;
    private readonly ToolStripMenuItem _autoClipItem;
    /// <summary>扫码会合客户端（构造函数中用 AppSettings.ApiBaseUrl 装配）</summary>
    private readonly QrOfferClient _qrClient;
    /// <summary>
    /// 跨网鼠标中继（方案 A）：与手机同房（= 本机 PcQrId）收触控板指令。
    /// 房间号没有就不启动（首次生成 PcQrId 后由 EnsureQrId 触发）。
    /// </summary>
    private MouseRelayClient? _relay;
    /// <summary>电脑 → 手机剪贴板自动同步的监听器（UI 线程创建/释放）</summary>
    private ClipboardMonitor? _clipboardMonitor;
    /// <summary>保护手机→电脑剪贴板写入的「回环抑制」登记（网络线程不回写）</summary>
    private readonly object _clipboardSyncLock = new();
    /// <summary>本进程刚为手机→电脑写入的剪贴板文本；监听器读到相同文本时跳过不上行同步</summary>
    private string _pendingPhoneClipboardText = string.Empty;
    /// <summary>上一次观察到的电脑剪贴板文本，用于过滤同一次复制的重复 WM_CLIPBOARDUPDATE</summary>
    private string? _lastObservedClipboardText;
    /// <summary>电脑 → 手机同步失败气泡的 60 秒节流时间（UTC）</summary>
    private DateTime _clipSyncFailNoticeAtUtc = DateTime.MinValue;
    /// <summary>剪贴板同步帧的单调递增 id（毫秒基准，同毫秒自增）</summary>
    private long _lastClipboardSyncId;
    /// <summary>
    /// UI 线程封送：中继回调在后台线程，改 _ticker 必须回 UI 线程。
    /// 注意：TrayContext 在 Application.Run 之前构造，此时 SynchronizationContext.Current 为 null，
    /// 所以延迟到消息泵启动后再捕获（见 MarkPumpReady）；未就绪期间直接丢弃指令，
    /// 避免「静默 Post 到 null 上下文」这种查不出来的丢帧。
    /// </summary>
    private SynchronizationContext? _ui;
    private int _pumpReady;

    /// <summary>消息泵已启动：由 Program 在 Application.Run 后调用，捕获 UI 线程上下文</summary>
    public void MarkPumpReady()
    {
        _ui = SynchronizationContext.Current;
        Interlocked.Exchange(ref _pumpReady, 1);
        Log($"UI 上下文已就绪：{(_ui is null ? "null（中继指令将退化为后台线程执行）" : _ui.GetType().Name)}");
    }

    private void RunOnUi(Action action)
    {
        if (Volatile.Read(ref _pumpReady) == 0)
        {
            // 消息泵未起：此刻还不会有触控板操作，直接执行在调用线程也可（不碰 UI 控件）
            action();
            return;
        }
        var ui = _ui;
        if (ui is null)
        {
            action();
            return;
        }
        ui.Post(_ => action(), null);
    }

    /// <summary>
    /// 同步封送到托盘 UI 线程。SendInput 与窗口前置都依赖 UI 线程语义；
    /// 批注线程交付时必须等它完成，不能像普通通知那样异步 Post 后先返回。
    /// </summary>
    private void RunOnUiSync(Action action)
    {
        var ui = _ui;
        if (Volatile.Read(ref _pumpReady) == 0 || ui is null || ReferenceEquals(SynchronizationContext.Current, ui))
        {
            action();
            return;
        }
        using var done = new ManualResetEventSlim(false);
        Exception? error = null;
        ui.Post(_ =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                error = ex;
            }
            finally
            {
                done.Set();
            }
        }, null);
        if (!done.Wait(TimeSpan.FromSeconds(10)))
        {
            throw new TimeoutException("等待托盘 UI 线程执行批注交付超时");
        }
        if (error is not null)
        {
            throw new InvalidOperationException("托盘 UI 线程执行批注交付失败", error);
        }
    }

    private string? _openedToken;
    private string? _openedCloudToken;
    /// <summary>云端取件客户端（2026-12-05 跨网根治）：局域网不可达时凭 shareId 匿名取文件</summary>
    private readonly CloudPickupClient _cloudPickup;
    private bool _receiving;
    private bool _exiting;
    /// <summary>右键发送的管道监听取消源（随托盘退出而取消）</summary>
    private readonly CancellationTokenSource _sendCts = new();
    private bool _qrChecking;
    private readonly HashSet<string> _opening = new();
    private readonly object _openGate = new();
    /** 已下载过的文件去重键（名字|大小|时间）；重启托盘会重新收一遍，但不会覆盖已有同名文件 */
    private readonly HashSet<string> _received = new();
    /// <summary>
    /// 同一发件箱文件的共享下载闸（V1.33 重复投递修复）：轮询与「文件投递帧」两路共用，
    /// 已接收并落盘的文件直接复用路径、不再第二次下载；旧行为两路并发时第二路会被改名成
    /// 「名字 (1)」，电脑端于是出现两份完整文件（2026-12-17 真机日志实证）。
    /// </summary>
    private readonly SemaphoreSlim _fileDownloadGate = new(1, 1);
    /** 已接收文件的落地路径（DedupKey → 路径），供文件投递帧复用已下载文件 */
    private readonly Dictionary<string, string> _receivedPaths = new(StringComparer.Ordinal);
    /// <summary>FR-49：已完成取走确认的发件箱任务键（id|sha256|size|attempts），避免重复回报</summary>
    private readonly HashSet<string> _ackedOutboxKeys = new(StringComparer.Ordinal);
    /// <summary>FR-49：校验不一致的任务键：不再重复下载，等手机端重试（attempts 变化产生新键）</summary>
    private readonly HashSet<string> _ackFailedOutboxKeys = new(StringComparer.Ordinal);
    /// <summary>FR-49：校验失败回报尚未送达手机端的键（键 → 实际大小/摘要），由轮询补发</summary>
    private readonly Dictionary<string, (long Size, string Sha)> _pendingFailAcks = new(StringComparer.Ordinal);
    /// <summary>
    /// FR-49：最近确认完成的发件箱文件（文件名 → 远端条目与确认时间）。
    /// 发件箱轮询确认后手机会立即删除该文件，稍后到达的「文件投递帧」再列发件箱就找不到它；
    /// 用这里的短时缓存按文件名找回刚才已下载的条目并粘贴，避免已收文件不投递。
    /// </summary>
    private readonly Dictionary<string, (RemoteFile File, DateTime AckedAt)> _recentAckedFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _recentAckedGate = new();
    /** 轮询发件箱进行中标志：避免 2 秒定时器重入并发下载同一批文件 */
    private bool _polling;
    /** 已处理的最大文字 id：按 id 去重，避免同一条反复写剪贴板 */
    private long _lastClipId;
    /// <summary>
    /// 心跳诊断（2026-11-28 补）：tick 是否还在跑、手机是否还认得出来、闸门是否卡住。
    /// 此前日志静默无法区分「定时器死了」还是「定时器活着但取不到帧」，
    /// 直接导致多轮排查走偏。每 10 秒最多记一行，属既有轮询内的诊断输出，
    /// 不新增任何定时器（§16）。
    /// </summary>
    private long _tickCount;
    private DateTime _lastHeartbeatUtc = DateTime.MinValue;
    /// <summary>
    /// 投递互斥：正常路径（PollClipAsync 的 fileDeliver 分支）与补偿重放
    /// （ReplayPendingDeliveriesAsync）都会调 DeliverFilesAsync。
    /// 两者若并发跑，同一批文件会被粘贴两次（真机实测：13:33:59 连贴两次）。
    /// 用一把锁把「投递动作」串行化，配合 _deliveredClipIds 去重即可。
    /// </summary>
    private readonly SemaphoreSlim _deliverGate = new(1, 1);

    /** 已成功投递过的投递帧 id：防止补偿重放把同一条反复投递 */
    private readonly HashSet<long> _deliveredClipIds = new();
    /** 补偿重放连续失败次数（指数退避用，成功一次清零） */
    private int _replayFailures;
    /// <summary>补偿重放是否正在执行（防止 tick 高频触发导致请求堆积）</summary>
    private bool _replayBusy;
    /** 补偿重放在此时间点之前不再尝试（退避窗口） */
    private DateTime _replayNotBeforeUtc = DateTime.MinValue;

    /**
     * 已注入过的帧 id（中继推送 + HTTP 轮询两条路径共用，2026-11-28 方案 A）。
     *
     * 为什么必须去重：让同一帧可能两路都到——中继推送先到并注入，
     * 而手机端在该帧被 ack 之前，HTTP 轮询仍会取到同一条；
     * 不判重就会把同一段文字注入两遍（真机表现为「字重复堆叠」）。
     */
    private readonly HashSet<long> _appliedClipIds = new();
    /** 去重集合的插入顺序：超上限时淘汰最旧 id，避免长跑内存无限增长 */
    private readonly Queue<long> _appliedClipOrder = new();
    /// <summary>去重集合的互斥锁：推送（后台线程）与轮询（另一后台线程）会并发读写</summary>
    private readonly object _appliedClipLock = new();
    /// <summary>文字轮询异常的日志节流时间（30 秒最多记一次，见 PollClipAsync 的 catch）</summary>
    private DateTime _clipPollErrorAtUtc = DateTime.MinValue;
    /// <summary>上次「云端文件到达自动打开取件页」的时间（UTC）：10 秒内去重，避免反复抢焦点</summary>
    private DateTime _lastCloudOpenUtc = DateTime.MinValue;
    private const int AppliedClipCapacity = 500;

    /// <summary>
    /// 过时丢弃累计条数（气泡节流用）：60 秒内最多提示一次，避免重连瞬间刷屏。
    /// 判定逻辑见 <see cref="DeliveryFreshness"/>。
    /// </summary>
    private int _staleDroppedCount;
    /// <summary>上次「已丢弃过时消息」气泡的时间（UTC），用于 60 秒节流</summary>
    private DateTime _staleNoticeAtUtc = DateTime.MinValue;

    /**
     * 上次轮询所用手机的令牌。
     * 手机端应用重启会换新令牌并重置文字 id 序列，此时必须把 _lastClipId 归零，
     * 否则旧的大 id 会把新文字永久判为「已处理」（真机实测复现过该故障）。
     */
    private string? _clipToken;
    /** 轮询文字传输进行中标志：与文件下载互不阻塞（下载大文件可能耗时数分钟） */
    private bool _clipPolling;
    /// <summary>触控板是否激活：激活时切 30ms 快轮询拉鼠标指令，退出后恢复原节奏</summary>
    private bool _mouseActive;
    /// <summary>鼠标指令拉取进行中标志：避免快轮询重入</summary>
    private bool _mousePolling;
    /**
     * 实时同步模式下「电脑端当前已注入的文字」。
     * 每收到新内容时与它做差分：新增部分补键入、变短部分补退格，
     * 实现手机删字符时电脑同步删（真镜像），而不是每次整段重打。
     * 手动点「发送」的常规路径不使用它。
     */
    private string _lastTypedText = string.Empty;
    /** 实时同步菜单项（勾选状态反映 _settings.RealtimeSync） */
    private readonly ToolStripMenuItem _realtimeItem;
    private readonly ToolStripMenuItem _remoteItem;
    /// <summary>FR-59（2026-12-25）：手机浏览器轻量网页端配对弹窗入口（独立于手机遥控开关）</summary>
    private readonly ToolStripMenuItem _webRemoteItem;
    /// <summary>FR-59：网页配对/内存会话状态机；仅内存，不落盘，随托盘生命周期失效</summary>
    private WebRemoteService? _webRemote;
    /// <summary>FR-59：当前打开的配对弹窗（单选，重复点菜单只激活）</summary>
    private WebPairingForm? _webRemoteForm;
    /// <summary>托盘顶部「手机遥控：已连接」状态行（仅有已验签遥控心跳时显示）</summary>
    private readonly ToolStripMenuItem _remoteConnItem;
    /// <summary>「断开手机遥控」项：点击即关闭遥控开关并停止注入</summary>
    private readonly ToolStripMenuItem _remoteDisconnectItem;
    /// <summary>上次收到已验签遥控心跳的时间（UTC），用于连接状态判定与气泡节流</summary>
    private DateTime _remoteLastSeenUtc = DateTime.MinValue;
    /// <summary>遥控拖拽是否处于按下未松开状态（断开时需主动补一次左键抬起，防止卡住左键）</summary>
    private bool _remoteDragDown;
    private DateTime _lastRemoteConnectNoticeUtc = DateTime.MinValue;
    private DateTime _lastRemoteDisconnectNoticeUtc = DateTime.MinValue;
    /// <summary>遥控状态行/断开项当前是否已显示（菜单未弹出时 ToolStripMenuItem.Visible 恒读 false，不能拿来比较）</summary>
    private bool _remoteMenuShown;
    /// <summary>「云端文件到达时自动打开取件页」开关项（2026-12-01，默认开）</summary>
    private readonly ToolStripMenuItem _autoOpenCloudItem;

    // ===== 语音输入（2026-12-07 单进程内嵌）=====
    /// <summary>UI（托盘）线程的同步上下文：后台线程回 UI 必须用它</summary>
    private readonly SynchronizationContext? _uiContext;

    /// <summary>语音输入总开关菜单项</summary>
    private readonly ToolStripMenuItem _voiceItem;
    /// <summary>语音输入触发模式菜单项（按住 / 按一下）</summary>
    private readonly ToolStripMenuItem _voiceModeItem;
    /// <summary>语音输入模型目录菜单项</summary>
    private readonly ToolStripMenuItem _voiceModelItem;
    /// <summary>语音输入诊断菜单项（钩子是否收到事件、模型是否就绪）</summary>
    private readonly ToolStripMenuItem _voiceDiagItem;
    // ===== LocalSend 互传（2026-12-12）=====
    /// <summary>「LocalSend 互传」总开关菜单项</summary>
    private readonly ToolStripMenuItem _localSendItem;
    /// <summary>「打开 LocalSend 接收目录」菜单项</summary>
    private readonly ToolStripMenuItem _localSendFolderItem;
    /// <summary>LocalSend 服务（发现 + HTTPS 接收端）；未开启时为 null</summary>
    private LocalSend.LocalSendService? _localSend;
    /// <summary>「PIN 保护」开关菜单项（文字里带当前 PIN，用户随时能看到）</summary>
    private readonly ToolStripMenuItem _localSendPinItem;
    /// <summary>「重新生成 PIN」菜单项（怀疑泄露时用）</summary>
    private readonly ToolStripMenuItem _localSendRegenPinItem;

    /// <summary>「下载模型」菜单项（首次使用的一键入口）</summary>
    private readonly ToolStripMenuItem _voiceDownloadItem;
    /// <summary>模型下载进行中标志：防止重复点击并发下载</summary>
    private bool _voiceModelDownloading;

    /// <summary>右键菜单顶部「最近验证码」兜底行（点击复制最近一次收到的验证码）</summary>
    private readonly ToolStripMenuItem _lastCodeItem;
    /// <summary>「最近验证码」行配套分隔线（无验证码时与菜单项一起隐藏）</summary>
    private readonly ToolStripSeparator _lastCodeSeparator;
    /// <summary>最近一次收到的验证码（仅内存保留，用于菜单兜底复制；不写日志、不落盘）</summary>
    private string _lastCode = string.Empty;
    /// <summary>当前气泡关联的验证码：非空时点击气泡即复制它，其它气泡不响应</summary>
    private string _balloonActionCode = string.Empty;
    /// <summary>当前气泡是否为「批注已保存」：点击气泡打开批注素材浮窗</summary>
    private bool _balloonAnnotationMaterials;
    /// <summary>上次弹验证码气泡的验证码与时间（同一验证码 60 秒内不重复推送）</summary>
    private string _lastCodeNotified = string.Empty;
    private DateTime _lastCodeNotifiedUtc = DateTime.MinValue;

    /// <summary>语音用例编排器；未开启时为 null</summary>
    private VoiceInput.Application.DictationController? _dictation;
    /// <summary>全局鼠标钩子（中键长按 + 双击发送）</summary>
    private VoiceInput.Infrastructure.LowLevelMouseGestureSource? _gesture;
    /// <summary>说话热键（中键被抢占时的兜底）</summary>
    private VoiceInput.Infrastructure.HotkeyTrigger? _talkHotkey;
    /// <summary>发送热键（等效双击左键，打包/注入受限时更可靠）</summary>
    private VoiceInput.Infrastructure.HotkeyTrigger? _sendHotkey;
    /// <summary>模型仓库：解析目录 / 校验</summary>
    private VoiceInput.Infrastructure.ModelStore? _modelStore;
    /// <summary>「正在听 / 识别中 / 已输入」浮动指示器</summary>
    private VoiceInput.Infrastructure.VoiceIndicator? _indicator;
    /// <summary>屏幕批注控制器（FR-61；独立 STA 线程承载遮罩/批注窗口）</summary>
    private ScreenAnnotation.Application.ScreenAnnotationController? _annotation;
    /// <summary>屏幕批注菜单项（UI 规范 v2：只保留全屏截图（带热键）与设置）</summary>
    private readonly ToolStripMenuItem _annoFullItem;
    private readonly ToolStripMenuItem _annoSettingsItem;
    /// <summary>用户已主动关闭素材浮窗：本次运行期间保存后不再自动弹出（手动入口仍可打开）</summary>
    private bool _annotationMaterialsClosedByUser;
    /// <summary>程序内重建/退出关闭素材浮窗时置位，避免误记为用户主动关闭</summary>
    private bool _suppressMaterialsTrayCloseFlag;
    /// <summary>批注素材 / 批注设置窗口（托盘线程持有，避免被 GC 回收）</summary>
    private ScreenAnnotation.Infrastructure.AnnotationMaterialsForm? _materialsForm;
    /// <summary>批注素材浮动托盘（收起 260×48 / 展开 320×360；托盘线程持有）</summary>
    private ScreenAnnotation.Infrastructure.AnnotationMaterialsTrayForm? _materialsTray;
    /// <summary>批注素材外发服务（R6 二期批次1：发手机/上传云端，独立 AnnotationShare 模块）</summary>
    private AnnotationShare.AnnotationShareService? _annotationShare;
    private ScreenAnnotation.Infrastructure.AnnotationSettingsForm? _settingsForm;
    /** 状态外化：只读状态行（手机/中继/健康度），不可点击 */
    private readonly ToolStripMenuItem _healthItem;
    /** 「复制诊断信息」：把通道读数放进剪贴板便于反馈（绝不包含正文） */
    private readonly ToolStripMenuItem _diagCopyItem;
    /** 健康度图标缓存：只在等级变化时换图，避免每 tick 新建 HICON 造成 GDI 句柄泄漏 */
    private Icon? _iconOk;
    private Icon? _iconDegraded;
    private Icon? _iconDown;
    private int _lastHealthLevel = -1;

    public TrayContext()
    {
        // 捕获创建托盘（UI）线程的同步上下文。后台线程里 SynchronizationContext.Current
        // 是 null，凡是「从后台线程回到 UI 线程」的动作都必须用这份缓存，否则会被静默丢弃
        //（2026-12-07 实测：语音浮层与后台气泡都因此完全不显示）。
        _uiContext = SynchronizationContext.Current;

        // 云函数基址从设置注入（字段初始化器不能引用 _settings，只能在构造体内装配）
        _qrClient = new QrOfferClient(_settings.ApiBaseUrl);
        _cloudPickup = new CloudPickupClient(_settings.ApiBaseUrl);
        _statusItem = new ToolStripMenuItem("手机：未发现（贴一下电脑上的 NFC 标签）") { Enabled = false };
        _openLanItem = new ToolStripMenuItem("打开手机局域网页", null, (_, _) => OpenLanPage()) { Enabled = false };
        _receiveItem = new ToolStripMenuItem("接收文件（下载手机发件箱）", null, async (_, _) => await ReceiveAsync());
        _autoOpenItem = new ToolStripMenuItem("发现手机后自动打开网页", null, (_, _) => ToggleAutoOpen())
        {
            Checked = _settings.AutoOpenBrowser
        };
        _autoDownloadItem = new ToolStripMenuItem("发现手机后自动接收文件", null, (_, _) => ToggleAutoDownload())
        {
            Checked = _settings.AutoDownloadOutbox
        };
        _startupItem = new ToolStripMenuItem("开机自动启动", null, (_, _) => ToggleStartup())
        {
            Checked = IsStartupEnabled()
        };
        // 资源管理器右键菜单开关（2026-11-27）：装/卸「发送到手机」右键项。
        // 默认不自动装——改用户注册表必须是显式动作；用户在这里勾一次即可。
        _shellItem = new ToolStripMenuItem(
            "资源管理器右键菜单（发送到手机）", null, (_, _) => ToggleShellIntegration())
        {
            Checked = ShellIntegration.IsInstalled()
        };
        _qrStickerItem = new ToolStripMenuItem("显示/打印扫码贴纸", null, (_, _) => ShowQrSticker());
        _qrUniversalItem = new ToolStripMenuItem("显示/打印通用贴纸（手机电脑通用）", null, (_, _) => ShowUniversalSticker());
        _qrListenItem = new ToolStripMenuItem("监听扫码贴纸", null, (_, _) => ToggleQrListen())
        {
            Checked = _settings.QrListenEnabled
        };
        _autoClipItem = new ToolStripMenuItem("自动接收手机文字到剪贴板", null, (_, _) => ToggleAutoClip())
        {
            Checked = _settings.AutoReceiveClip
        };
        // 实时同步输入：手机打字停顿约 300ms 就推送，电脑差分注入（含退格镜像）
        _realtimeItem = new ToolStripMenuItem("实时同步输入（边打边传）", null, (_, _) => ToggleRealtimeSync())
        {
            Checked = _settings.RealtimeSync
        };
        // 手机遥控（2026-12-16）：默认关闭；开启后才接受带签名的中继遥控帧
        _remoteItem = new ToolStripMenuItem("允许手机遥控这台电脑", null, (_, _) => ToggleRemoteControl())
        {
            Checked = _settings.RemoteControlEnabled
        };
        // FR-59 第二批（2026-12-25）：网页配对与会话入口，放在「允许手机遥控这台电脑」正下方。
        _webRemoteItem = new ToolStripMenuItem("手机网页遥控", null, (_, _) => ShowWebRemotePairing());
        // 托盘端连接状态与一键断开（UI 规范 §4.3）：手机遥控页每 1.5 秒发验签心跳，
        // 5 秒内收到过心跳即视为已连接；设备名暂用「手机」（中继遥控帧不携带机型）。
        _remoteConnItem = new ToolStripMenuItem("手机遥控：已连接 手机") { Enabled = false, Visible = false };
        _remoteDisconnectItem = new ToolStripMenuItem("断开手机遥控", null, (_, _) =>
        {
            if (_settings.RemoteControlEnabled)
            {
                ToggleRemoteControl();
            }
        }) { Visible = false };
        // 云端文件到达自动打开取件页（2026-12-01，默认开）：手机云端上传成功后托盘自动开浏览器
        _autoOpenCloudItem = new ToolStripMenuItem("云端文件到达时自动打开取件页", null, (_, _) => ToggleAutoOpenCloud())
        {
            Checked = _settings.AutoOpenCloudPage
        };
        // 状态外化（2026-11-30）：只读一行，让用户不开日志就能看出通道是绿还是黄
        _healthItem = new ToolStripMenuItem("状态：初始化…") { Enabled = false };
        _diagCopyItem = new ToolStripMenuItem("复制诊断信息（反馈用）", null, (_, _) => CopyDiagnostics());

        // 语音输入（2026-12-06 定稿）：实现在独立进程，托盘只负责启停与诊断
        _voiceItem = new ToolStripMenuItem("语音输入（长按中键说话）", null, (_, _) => ToggleVoiceInput());
        _voiceModeItem = new ToolStripMenuItem("语音输入：按一下开始/结束", null, (_, _) => ToggleVoiceMode());
        _voiceModelItem = new ToolStripMenuItem("语音输入：打开模型目录", null, (_, _) => OpenVoiceFolder());
        _voiceDiagItem = new ToolStripMenuItem("语音输入：诊断", null, (_, _) => ShowVoiceDiagnostics());
        _voiceDownloadItem = new ToolStripMenuItem("语音输入：下载模型", null, (_, _) => DownloadVoiceModel());

        // LocalSend 互传：开启后任何装了 LocalSend 的手机/电脑都能把文件直接发到本机
        _localSendItem = new ToolStripMenuItem("LocalSend 互传（附近设备可发给我）", null, (_, _) => ToggleLocalSend());
        _localSendFolderItem = new ToolStripMenuItem("打开 LocalSend 接收目录", null, (_, _) => OpenLocalSendFolder());
        _localSendPinItem = new ToolStripMenuItem("LocalSend：PIN 保护", null, (_, _) => ToggleLocalSendPin());
        _localSendRegenPinItem = new ToolStripMenuItem("LocalSend：重新生成 PIN", null, (_, _) => RegenerateLocalSendPin());

        // 屏幕批注（UI 规范 v2）：只保留全屏截图（带热键）与设置；区域/长截图/素材菜单入口下线（代码保留）
        _annoFullItem = new ToolStripMenuItem(AnnotationFullItemText(), null, (_, _) => _annotation?.StartFullScreenCapture());
        _annoSettingsItem = new ToolStripMenuItem("屏幕批注：设置", null, (_, _) => ShowAnnotationSettings());

        // 最近验证码兜底行（UI 规范 §5.3）：有验证码到达后才显示，点击复制到剪贴板
        _lastCodeItem = new ToolStripMenuItem("验证码（暂无）", null, (_, _) => CopyLastCode());
        _lastCodeItem.Visible = false;
        _lastCodeSeparator = new ToolStripSeparator();
        _lastCodeSeparator.Visible = false;
        var menu = new ContextMenuStrip();
        menu.Items.Add(_remoteConnItem);
        menu.Items.Add(_remoteDisconnectItem);
        menu.Items.Add(_lastCodeItem);
        menu.Items.Add(_lastCodeSeparator);
        menu.Items.Add(_statusItem);
        menu.Items.Add(_healthItem);
        menu.Items.Add(_diagCopyItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_openLanItem);
        menu.Items.Add(_receiveItem);
        // 电脑 → 手机：主动选文件发送（2026-11-27）。
        // 为什么要这个入口：Windows 11 把注册表右键动词收进「显示更多选项」，
        // 而系统自带的 Phone Link 有一个同名「发送到手机」，用户很容易点错。
        // 托盘菜单里放一个显式入口，是**不依赖资源管理器菜单**的可靠通道。
        menu.Items.Add(new ToolStripMenuItem(
            "发送文件到手机…", null, async (_, _) => await SendFilesPickedAsync()));
        menu.Items.Add(_qrStickerItem);
        menu.Items.Add(_qrUniversalItem);
        menu.Items.Add(_qrListenItem);
        menu.Items.Add(new ToolStripMenuItem("打开云端取件页", null, (_, _) => OpenUrl(CloudPickupPageUrl)));
        // 网页实时接收（2026-11-30）：把带 room 的链接复制到剪贴板并打开浏览器。
        // 为什么值得独立入口：这是「任何设备打开浏览器就能实时收手机内容」的唯一入口，
        // 不需要装托盘、不需要账号——是本地/跨网之外第三条零安装通路。
        menu.Items.Add(new ToolStripMenuItem("网页实时接收（生成链接）", null, (_, _) => OpenWebLivePage()));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_autoOpenItem);
        menu.Items.Add(_autoDownloadItem);
        menu.Items.Add(_autoClipItem);
        menu.Items.Add(_remoteItem);
        menu.Items.Add(_webRemoteItem);
        menu.Items.Add(_autoOpenCloudItem);
        menu.Items.Add(_startupItem);
        menu.Items.Add(_shellItem);
        menu.Items.Add(new ToolStripSeparator());
        // 屏幕批注入口（UI 规范 v2）：全屏截图（带热键） / 设置
        menu.Items.Add(_annoFullItem);
        menu.Items.Add(_annoSettingsItem);
        menu.Items.Add(new ToolStripSeparator());
        // 语音输入放前面：这是高频操作，不该埋在最底下
        menu.Items.Add(_voiceItem);
        menu.Items.Add(_voiceModeItem);
        menu.Items.Add(_voiceModelItem);
        menu.Items.Add(_voiceDownloadItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_localSendItem);
        menu.Items.Add(_localSendFolderItem);
        menu.Items.Add(_localSendPinItem);
        menu.Items.Add(_localSendRegenPinItem);
        menu.Items.Add(_voiceDiagItem);
        // 打开菜单时刷新勾选状态（进程可能被外部关掉）
        menu.Opening += (_, _) => RefreshVoiceMenuState();
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("打开下载文件夹", null, (_, _) => OpenFolder(_settings.ResolvedDownloadFolder)));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("退出", null, (_, _) => ExitApp()));

        _icon = new NotifyIcon
        {
            Icon = BuildIcon(),
            Text = "贴传 · 托盘助手",
            Visible = true,
            ContextMenuStrip = menu
        };
        // 点击气泡：仅当当前气泡是验证码气泡时复制（规范 §5.2：气球通知没有内嵌按钮）
        _icon.BalloonTipClicked += (_, _) => OnBalloonClicked();
        // 屏幕批注（FR-61）：独立 STA 线程 + 全局热键；语音链路建好后自动接入转写路由
        StartScreenAnnotation();

        _discovery.Changed += OnPhoneChanged;
        _discovery.Start();
        // 网络变化监听（2026-11-26 换 Wi-Fi 失联根治）：
        // 换网后手机 IP 通常会变，旧发现结果必须立刻作废，否则托盘会拿着旧 IP
        // 每 0.5 秒重试一次（实测刷屏几千行），并且因为 _current != null 短路了
        // HTTP 探测与组播重建，反而拖慢恢复。
        // 用 .NET 的 NetworkChange（事件驱动，AGENTS §16 允许），不是定时轮询。
        try
        {
            System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
        }
        catch (Exception ex)
        {
            Log($"注册网络变化监听失败：{ex.Message}");
        }
        // 跨网鼠标中继：房间号 = 本机 PcQrId（手机扫同码入同一房间）
        StartRelay();
        // 电脑 → 手机剪贴板自动同步：消息驱动的剪贴板监听（非轮询）
        StartClipboardSyncMonitor();
        // 右键「发送到手机」的投递通道（2026-11-26）：
        // 外部信使进程（--send）把文件路径经命名管道交给我们，由本进程负责上传。
        // 本进程已持有发现结果与 HTTP 客户端，因此不必重复发现、也不会抢组播端口。
        StartSendListener();
        // 把 mDNS 是否降级写进日志：5353 被占用时发现能力会明显下降，
        // 这是「碰了标签电脑没反应」的常见原因之一，必须可见而不是静默。
        Log(_discovery.IsMdnsUnicastFallback
            ? "mDNS 降级：5353 被其它程序占用，已改用单播查询（发现可能变慢或漏设备）"
            : "mDNS 正常：已绑定 5353");
        // 首次运行/升级：自动注册**登录自启**（计划任务，不是 Run 键）。
        // 必须常驻才能实现「手机碰标签 → 电脑自动收文件」：NFC 由手机读，电脑侧
        // 没有 NFC 通路，不常驻就永远发现不了手机。用户之后可在菜单里取消。
        // 用计划任务而非 Run 键，是为了避开「未签名 exe + Run 键」这个 EDR 高频告警组合。
        EnsureDefaultStartup();
        // 已装过右键菜单的用户：启动时**刷新注册项**即可。
        // 目的：程序改名/换路径/菜单文案调整后，老注册表值会自动跟上。
        // 这里只做轻量刷新（不检查 MSIX 包，避免起 PowerShell 阻塞 UI 线程）。
        if (ShellIntegration.IsInstalled())
        {
            var refresh = ShellIntegration.RefreshRegistryOnly();
            Log(refresh.Ok ? "已刷新右键菜单注册项" : $"刷新右键菜单失败：{refresh.Message}");
        }

        // 启动提示：Windows 11 默认把新图标收进托盘溢出区，提示用户去哪里找
        var startupTip = IsStartupEnabled() ? "已开启登录自动启动。" : "需要登录自启可在托盘菜单勾选。";
        Notify("贴传托盘助手已启动",
            $"图标在右下角托盘（看不到请点 ^ 展开）。{startupTip}手机就绪后会自动接收文件。");

        _ticker.Tick += (_, _) =>
        {
            // 心跳诊断（每 10 秒最多一行）：这是区分「定时器死了」与「定时器活着但取不到帧」
            // 的唯一手段。前者=UI 线程被阻塞（如 PowerShell 同步等待、弹窗、跨线程 Invoke 死锁），
            // 后者=手机未被发现或闸门卡住。缺了这行，日志静默时完全无从下手（2026-11-28）。
            _tickCount++;
            if ((DateTime.UtcNow - _lastHeartbeatUtc).TotalSeconds >= 10)
            {
                _lastHeartbeatUtc = DateTime.UtcNow;
                var hbPhone = ResolvePhone();
                Log($"[心跳] tick={_tickCount} 手机={(hbPhone is null ? "未发现" : hbPhone.Host)}"
                    + $" 文字轮询占用={_clipPolling} 投递锁占用={_deliverGate.CurrentCount == 0}"
                    + $" 接收中={_receiving} 重放={_replayBusy}"
                    + $" 实时={_settings.RealtimeSync} 中继下行={RelayDownlinkText()}");
            }
            RefreshStatus();
            RefreshRemoteMenu();
            _ = CheckQrOfferAsync();
            // 持续轮询发件箱：只靠「发现手机」那一次下载会漏掉真正的主流程——
            // 用户碰完标签才去选文件，那时发件箱还是空的，之后就永远不下。
            // 这里每 2 秒补一次，只下载没见过的文件（按名字+大小+时间戳去重）。
            _ = PollOutboxAsync();
            // 文字传输与文件下载独立：大文件下载可能耗时数分钟，不能饿死低延迟的文字接收。
            _ = PollClipAsync();
            // 触控板激活时才轮询鼠标指令（未激活时这次调用立即返回，零开销）
            _ = PollMouseAsync();
            // 补偿重放：之前因「找不到手机」而挂起的投递帧，重连后优先补投
            _ = ReplayPendingDeliveriesAsync();
            // 通道偏好周期校正：PhoneDiscovery 只在「发现/丢失」事件时回调，
            // 而「手机切后台/离开同一 Wi-Fi」不一定会触发事件（mDNS 记录有缓存），
            // 因此这里每 tick 按当前发现结果补发一次（SendPref 内部已按变化去重，不刷屏）。
            _relay?.SendPref(_discovery.Current is not null);
            // 组播监听自愈：仅在「曾收到过、但长时间无包」时重建（事件驱动，非常驻轮询）
            _discovery.HealLanIfStale();
            // A2 HTTP 主动探测（2026-11-26）：组播在很多家用 AP 上被完全禁用
            //（实测连标准 mDNS 224.0.0.251:5353 都收不到包），此时只有 TCP 单播可靠。
            // 仅在「尚未发现手机」时真正探测，内部还有 8 秒限流。
            _ = _discovery.ProbeHttpAsync();
            // 中继连接循环自愈：跨网触控板完全依赖这条循环，它若静默结束，
            // 进程和托盘图标都还在但永远收不到指令（真机踩过）。这里每 tick 检查一次
            //（仅读一个 Task 状态，开销可忽略），发现已停止就自动拉起。
            _relay?.EnsureRunning();
        };
        // 启动时按持久化的「实时同步输入」开关决定轮询节奏：
        // 开启则 500ms（打字要跟手），关闭则 2000ms（省电，点发送才传）。
        _ticker.Interval = _settings.RealtimeSync ? RealtimePollMs : NormalPollMs;
        _ticker.Start();
        RefreshStatus();
        // 恢复上次的语音开关：开过就在启动时把语音链路装回来（单进程内）。
        if (_settings.VoiceInputEnabled)
        {
            _voiceItem.Checked = StartVoiceInput();
        }
        // 恢复 LocalSend 接收端：开过就继续让附近设备能发文件过来
        Log($"[设置] LocalSendEnabled={_settings.LocalSendEnabled} "
            + $"别名={_settings.ResolvedLocalSendAlias} 目录={_settings.ResolvedLocalSendSaveDir}");
        if (_settings.LocalSendEnabled)
        {
            _localSendItem.Checked = StartLocalSend();
        }
    }

    /// <summary>
    /// 系统网络地址变化（换 Wi-Fi / 断网 / 重连）回调。
    /// 清空过期发现结果，并立刻触发一轮 HTTP 探测，加速重连（AGENTS §16：事件驱动）。
    /// </summary>
    private void OnNetworkAddressChanged(object? sender, EventArgs e)
    {
        if (_exiting)
        {
            return;
        }
        Log("系统网络地址已变化（换网/重连），清空旧发现结果并重新探测");
        _discovery.ClearStale();
        // 清空后立即探一轮，不必等下一个 tick；探测内部有 8 秒限流
        _ = _discovery.ProbeHttpAsync();
        // LocalSend：换网后重新广播，否则新网段里的设备看不到我们
        _localSend?.Announce();
    }

    private void OnPhoneChanged(DiscoveredPhone? phone)
    {
        if (_exiting)
        {
            return;
        }
        RefreshStatus();
        // 发现状态变化 → 立刻告知手机走哪条通道：
        // 发现到手机（同网）→ lan，手机指令走 30ms 轮询；发现不到 → relay，走公网中继。
        _relay?.SendPref(phone is not null);
        if (phone is null)
        {
            return;
        }

        Log($"发现手机 {phone.Display} token={phone.Token.Substring(0, Math.Min(4, phone.Token.Length))}");
        // mDNS 可能拿到旧 token 或手机服务刚起还没就绪：先 ping 通再打开，避免失败页面
        _ = OpenWhenReadyAsync(phone);
    }

    /// <summary>
    /// 打开前确认局域网服务真的可用（HTTP 200）；失败时短间隔重试，
    /// 覆盖「手机刚起服务 / 旧 token 还没被新记录替换」的窗口。
    /// </summary>
    private async Task OpenWhenReadyAsync(DiscoveredPhone phone)
    {
        // 同一个 token 可能对应多个候选 IP（虚拟网卡/多网卡会收到不同来源地址），
        // 必须按 host+port+token 去重，否则正确的 192.168.x.x 会被错误候选挡住。
        var openKey = $"{phone.Host}:{phone.Port}:{phone.Token}";
        lock (_openGate)
        {
            if (!_opening.Add(openKey))
            {
                return;
            }
        }
        try
        {
            for (var attempt = 0; attempt < 6; attempt++)
            {
                if (await _phone.PingAsync(phone, timeoutMs: 600))
                {
                    Log($"ping 成功 {phone.Display}");
                    // 记下这台「已验证可用」的手机：之后即使发现结果掉线，轮询仍能用它
                    RememberPhone(phone);
                    Notify("手机已就绪", $"局域网直连 {phone.Display}（不消耗云流量）");
                    if (_settings.AutoOpenBrowser && _openedToken != phone.Token)
                    {
                        _openedToken = phone.Token;
                        Log("打开局域网页");
                        OpenUrl(phone.Url);
                    }
                    if (_settings.AutoDownloadOutbox && !_receiving)
                    {
                        _ = ReceiveAsync();
                    }
                    return;
                }
                await Task.Delay(120);
            }
            // 同一 token 的正确 IP 可能已经打开成功；别让错误候选的失败提示干扰用户
            if (_openedToken != phone.Token)
            {
                Log($"ping 失败 {phone.Display}");
                // 局域网不可达（多半是手机与电脑不在同一网络）：自动打开云端取件页，
                // 让用户多一条「走云端」的通路——手机端可在待上传页点「改走云端上传」，
                // 文件就会出现在该页面列表里（同一 token 只开一次，避免反复弹页）。
                if (_settings.AutoOpenBrowser && _openedCloudToken != phone.Token)
                {
                    _openedCloudToken = phone.Token;
                    Log("局域网不可达，打开云端取件页");
                    OpenUrl(CloudPickupPageUrl);
                    Notify("已打开云端取件页",
                        $"手机 {phone.Display} 与电脑不在同一网络，局域网直连不可用。" +
                        "请在手机上点「改走云端上传」，文件会出现在该页面里。");
                }
                else
                {
                    Notify("局域网暂不可达", $"手机 {phone.Display} 未响应，请保持待上传页并确认同一 Wi-Fi");
                }
            }
        }
        finally
        {
            lock (_openGate)
            {
                _opening.Remove(openKey);
            }
        }
    }

    private void RefreshStatus()
    {
        var phone = _discovery.Current;
        if (phone is null)
        {
            _statusItem.Text = "手机：未发现（贴一下电脑上的 NFC 标签）";
            _openLanItem.Enabled = false;
        }
        else
        {
            _statusItem.Text = $"手机：已就绪 {phone.Display}";
            _openLanItem.Enabled = true;
        }
        UpdateHealthUi();
    }

    /// <summary>通道健康度（绿/黄/红）——只用于外化呈现，不改变任何传输行为。</summary>
    private enum HealthLevel
    {
        Down = 0,
        Degraded = 1,
        Ok = 2
    }

    /// <summary>
    /// 计算通道健康度并外化成「图标颜色 + 托盘提示 + 菜单状态行 + 异常气泡」。
    ///
    /// 为什么要有这个：2026-11-30 那次「以为在传、其实没传」的根因是
    /// 通道已静默失效但界面毫无提示。这里把当时的排查读数产品化——
    /// 用户不必看日志，一眼就知道是绿（正常）/黄（中继在连但收不到数据）/红（两条通道都没了）。
    ///
    /// 判定规则（刻意简单，避免引入新的误报）：
    ///   · 发现手机（局域网可用）→ 绿
    ///   · 中继在线且 45 秒内有下行（中继每 30 秒有应用层心跳）→ 绿
    ///   · 中继在线但超过 45 秒无下行 → 黄（in-process 的 90 秒静默超时正在自动重连）
    ///   · 中继未连接且未发现手机 → 红
    /// </summary>
    private void UpdateHealthUi()
    {
        var phone = _discovery.Current;
        var relay = _relay;
        var relayOn = relay is not null && relay.IsConnected;
        var downAge = relayOn ? (DateTime.UtcNow - relay!.LastInboundUtc).TotalSeconds : double.MaxValue;

        HealthLevel level;
        string verdict;
        if (phone is not null)
        {
            level = HealthLevel.Ok;
            verdict = $"局域网 · {phone.Display}";
        }
        else if (relayOn && downAge <= 45)
        {
            level = HealthLevel.Ok;
            verdict = "中继在线";
        }
        else if (relayOn)
        {
            level = HealthLevel.Degraded;
            verdict = $"中继无下行 {downAge:0}s";
        }
        else
        {
            level = HealthLevel.Down;
            verdict = "中继未连接";
        }

        _healthItem.Text = $"状态：{verdict}｜实时同步={(_settings.RealtimeSync ? "开" : "关")}";
        _icon.Text = Truncate($"贴传 · {verdict}", 120);

        if ((int)level == _lastHealthLevel)
        {
            return; // 等级没变：不换图、不弹气泡（避免每 tick 重建 HICON 与打扰）
        }
        _lastHealthLevel = (int)level;
        _icon.Icon = level switch
        {
            HealthLevel.Ok => _iconOk ??= BuildStatusIcon(Color.FromArgb(15, 157, 88)),
            HealthLevel.Degraded => _iconDegraded ??= BuildStatusIcon(Color.FromArgb(230, 160, 0)),
            _ => _iconDown ??= BuildStatusIcon(Color.FromArgb(198, 40, 40))
        };
        Log($"[状态] {verdict}（等级={level}）");
        if (level != HealthLevel.Ok)
        {
            // 只在"掉下去"时提示一次；恢复不弹，避免打扰
            Notify("贴传通道异常", level == HealthLevel.Down
                ? "中继未连接且未发现手机。请确认手机贴传已打开、网络正常；托盘菜单「复制诊断信息」可反馈。"
                : "中继长时间收不到数据，正在自动重连。若持续异常，请复制诊断信息反馈。");
        }
    }

    /// <summary>
    /// 把当前通道读数拼成可粘贴文本（用于反馈）。**绝不包含任何用户正文**——
    /// 只含地址/状态/计数，避免把剪贴板内容误带出去。
    /// </summary>
    private void CopyDiagnostics()
    {
        var phone = _discovery.Current;
        var text = string.Join(Environment.NewLine, new[]
        {
            $"时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}",
            $"版本：{typeof(TrayContext).Assembly.GetName().Version}",
            $"手机：{(phone is null ? "未发现" : phone.Display)}",
            $"中继：{(_relay is null ? "未启动" : (_relay.IsConnected ? "已连接" : "未连接"))}",
            $"中继下行：{RelayDownlinkText()}",
            $"实时同步：{_settings.RealtimeSync}　文字投递模式：{_settings.ClipDeliveryMode}",
            $"轮询占用：{_clipPolling}　投递锁占用：{_deliverGate.CurrentCount == 0}　接收中：{_receiving}",
            $"中继地址：{_settings.RelayUrl}",
            $"数据目录：{AppSettings.DataDirectory()}"
        });
        // 剪贴板写入必须放后台线程：Windows 剪贴板可能被别的程序独占，
        // .NET 会重试约 1 秒，放在 UI 线程上就等于卡住消息泵
        //（2026-11-30 的 UI 停摆事故已证明：UI 一卡，轮询/中继回调全停）。
        _ = Task.Run(() =>
        {
            try
            {
                Clipboard.SetDataObject(text, false);
                RunOnUi(() => Notify("诊断信息已复制", "已放入剪贴板（不含任何正文内容），可直接粘贴反馈。"));
            }
            catch (Exception ex)
            {
                Log($"复制诊断信息失败：{ex.GetType().Name}: {ex.Message}");
                RunOnUi(() => Notify("诊断信息复制失败", "剪贴板被其他程序占用，请稍后重试。"));
            }
        });
    }

    /// <summary>状态图标：与主图标同一套圆形底 + 白色「碰」，只换底色（绿/黄/红）。</summary>
    private static Icon BuildStatusIcon(Color rgb)
    {
        using var bitmap = new Bitmap(32, 32);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.Clear(Color.Transparent);
            using var brush = new SolidBrush(rgb);
            graphics.FillEllipse(brush, 1, 1, 30, 30);
            using var font = new Font("Microsoft YaHei", 15, FontStyle.Bold, GraphicsUnit.Pixel);
            using var textBrush = new SolidBrush(Color.White);
            var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            graphics.DrawString("碰", font, textBrush, new RectangleF(0, 0, 32, 34), format);
        }
        return Icon.FromHandle(bitmap.GetHicon());
    }

    /// <summary>
    /// 网页实时接收（2026-11-30，方案 A 的网页端）：
    /// 复制带 room 的链接到剪贴板并打开浏览器。链接里的 room 就是本机 PcQrId，
    /// 网页用 role=web 进同一中继房间，只读接收手机推来的文字/文件。
    /// </summary>
    private void OpenWebLivePage()
    {
        // 2026-12-01：页面从 relay.ailinkfree.com 合并进 share 站点（relay 域只保留 wss 端点，
        // 旧地址会 302 过来），用户只需记一个域名。
        var url = $"https://share.ailinkfree.com/t/?room={Uri.EscapeDataString(_settings.PcQrId)}";
        try
        {
            // 剪贴板可能被别的程序占用会重试约 1 秒，必须放后台线程（不能卡 UI）
            var text = url;
            _ = Task.Run(() =>
            {
                try
                {
                    Clipboard.SetDataObject(text, false);
                    RunOnUi(() => Notify("网页实时接收链接已复制", "已复制到剪贴板，可在任何设备浏览器打开。"));
                }
                catch
                {
                    // 复制失败不影响打开浏览器
                }
            });
            Log($"[网页实时] 生成链接 room={_settings.PcQrId}");
            OpenUrl(url);
        }
        catch (Exception ex)
        {
            Log($"打开网页实时页失败：{ex.GetType().Name}: {ex.Message}");
            Notify("无法打开网页", "请手动访问 https://relay.ailinkfree.com/ 并填入连接码。");
        }
    }

    private void OpenLanPage()
    {        var phone = _discovery.Current;
        if (phone is null)
        {
            Notify("没有发现手机", "请让手机贴一下 NFC 标签并停留在待上传页");
            return;
        }
        OpenUrl(phone.Url);
    }

    /// <summary>
    /// 接收文件：有手机就下载发件箱；没有手机时按设置退回云端取件页。
    /// 这条路径对应需求里的「电脑侧弹窗 / 自动降级」。
    /// </summary>
    private async Task ReceiveAsync()
    {
        if (_receiving)
        {
            return;
        }
        var phone = _discovery.Current;
        if (phone is null)
        {
            if (_settings.FallbackToCloudPage)
            {
                OpenUrl(CloudPickupPageUrl);
                Notify("未发现局域网手机", "已打开云端取件页：手机走云端上传后，这里登录同账号即可下载");
            }
            else
            {
                Notify("未发现局域网手机", "请确认电脑与手机在同一 Wi-Fi，且手机停留在待上传页");
            }
            return;
        }

        _receiving = true;
        _receiveItem.Enabled = false;
        try
        {
            Log($"接收开始：{phone.Display}，下载目录 {_settings.ResolvedDownloadFolder}");
            var files = await _phone.ListOutboxAsync(phone);
            Log($"发件箱列表：{files.Count} 个文件");
            if (files.Count == 0)
            {
                Notify("手机发件箱是空的", "请在手机上点「选择文件」，再回来接收");
                return;
            }

            var count = await DownloadFilesAsync(phone, files);
            Log($"接收完成：{count} 个文件");
            Notify($"已接收 {count} 个文件", _settings.ResolvedDownloadFolder);
        }
        catch (Exception ex)
        {
            // 必须落日志：MSIX（Store）形态下没有控制台，静默吞掉异常会让
            // 「碰了标签但文件没到」完全无法排查。
            Log($"接收失败：{ex.GetType().Name}: {ex.Message}");
            Notify("接收失败", ex.Message);
        }
        finally
        {
            _receiving = false;
            _receiveItem.Enabled = true;
            RefreshStatus();
        }
    }

    /// <summary>
    /// 下载给定文件并登记去重键，返回实际下载数量。
    /// 抽出来供「手动接收」与「自动轮询」共用，避免两份下载循环。
    /// </summary>
    private async Task<int> DownloadFilesAsync(DiscoveredPhone phone, IReadOnlyList<RemoteFile> files)
    {
        var folder = _settings.ResolvedDownloadFolder;
        var progress = new Progress<double>(value =>
            _icon.Text = Truncate($"贴传 · 接收中 {value:P0}", 120));

        var downloaded = 0;
        foreach (var file in files)
        {
            await DownloadOnceAsync(phone, file, folder, progress);
            downloaded++;
        }
        return downloaded;
    }

    /// <summary>
    /// 同一发件箱文件只下载一次（V1.33 重复投递修复）：
    /// 轮询（PollOutboxAsync）与文件投递帧（DeliverFilesAsync）都调用本入口；
    /// 已接收且落地文件仍存在 → 直接返回已有路径；否则串行下载到默认路径并登记。
    /// 用串行闸避免两路并发：旧行为第二路在首路文件未写完时被 PhoneClient.ResolveWritablePath
    /// 改名成「名字 (1)」，导致电脑端出现两份完整文件。
    /// </summary>
    private async Task<string> DownloadOnceAsync(DiscoveredPhone phone, RemoteFile file, string folder,
        IProgress<double>? progress = null)
    {
        await _fileDownloadGate.WaitAsync();
        try
        {
            string path;
            bool reused = false;
            string? reusable = null;
            if (_receivedPaths.TryGetValue(file.DedupKey, out var existing) && File.Exists(existing))
            {
                // 有摘要时先复核本地已落盘文件，避免复用损坏副本导致确认失败后陷入死循环
                if (file.Sha256.Length == 0
                    || string.Equals(await ComputeSha256Async(existing), file.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    reusable = existing;
                }
            }
            if (reusable is not null)
            {
                _received.Add(file.DedupKey);
                path = reusable;
                reused = true;
            }
            else
            {
                try
                {
                    path = await _phone.DownloadAsync(phone, file, folder, progress, CancellationToken.None);
                }
                catch (DownloadChecksumException ex)
                {
                    // 校验失败必须回报手机端，否则手机任务会一直停在传输中
                    Log($"[取走确认] 下载校验失败 id={file.Id} name={file.Name} 期望={ex.ExpectedSha256} 实际={ex.ActualSha256}");
                    await ReportChecksumFailureAsync(phone, file, ex.ActualSize, ex.ActualSha256);
                    throw new IOException(ex.Message, ex);
                }
                _received.Add(file.DedupKey);
                _receivedPaths[file.DedupKey] = path;
            }
            // FR-49：落盘后回读校验并向手机端确认取走
            await AckOutboxFileAsync(phone, file, path, reused);
            return path;
        }
        finally
        {
            _fileDownloadGate.Release();
        }
    }

    /// <summary>FR-49 取走确认键：任务 id + 发布摘要 + 声明大小 + 重试次数（手机端重试产生新键）</summary>
    private static string OutboxAckKey(RemoteFile file) => $"{file.Id}|{file.Sha256}|{file.Size}|{file.Attempts}";

    /// <summary>
    /// 校验失败回报：先登记失败键停止重复下载，再向手机端 ack(ok=false, error=checksum)；
    /// 回报未送达则登记待补发，由后续发件箱轮询继续回报（不重新下载，等手机端重试）。
    /// </summary>
    private async Task ReportChecksumFailureAsync(DiscoveredPhone phone, RemoteFile file,
        long actualSize, string actualSha)
    {
        var key = OutboxAckKey(file);
        _ackFailedOutboxKeys.Add(key);
        bool sent = await _phone.AckOutboxAsync(phone, file.Id, actualSize, actualSha, ok: false, error: "checksum");
        if (sent)
        {
            _pendingFailAcks.Remove(key);
        }
        else
        {
            _pendingFailAcks[key] = (actualSize, actualSha);
            Log($"[取走确认] 校验失败回报未送达（下次轮询补发）id={file.Id} name={file.Name}");
        }
    }

    /// <summary>
    /// FR-49 取走确认：回读落盘文件 SHA-256 与手机端发布的摘要比对，一致才确认「已完成」。
    /// · 校验不一致：回报失败并抛 IOException，阻止上层把损坏文件粘贴给用户；
    /// · 确认回报失败：只记日志，手机端任务保持待确认，下个轮询重试（不重复下载本地已有文件）；
    /// · 旧版手机端不返回任务 id：直接跳过，保持原有行为。
    /// </summary>
    private async Task AckOutboxFileAsync(DiscoveredPhone phone, RemoteFile file, string path, bool reused)
    {
        if (file.Id.Length == 0)
        {
            return;
        }
        var key = OutboxAckKey(file);
        if (_ackedOutboxKeys.Contains(key) || _ackFailedOutboxKeys.Contains(key))
        {
            return;
        }
        try
        {
            var info = new FileInfo(path);
            var actualSha = await ComputeSha256Async(path);
            bool matched = file.Sha256.Length == 0
                || string.Equals(actualSha, file.Sha256, StringComparison.OrdinalIgnoreCase);
            if (!matched)
            {
                Log($"[取走确认] SHA-256 不一致 id={file.Id} name={file.Name} 期望={file.Sha256} 实际={actualSha}");
                await ReportChecksumFailureAsync(phone, file, info.Length, actualSha);
                throw new IOException($"文件校验不一致：{file.Name}");
            }
            bool confirmed = await _phone.AckOutboxAsync(phone, file.Id, info.Length, actualSha, ok: true);
            if (confirmed)
            {
                _ackedOutboxKeys.Add(key);
                lock (_recentAckedGate)
                {
                    _recentAckedFiles[file.Name] = (file, DateTime.UtcNow);
                }
                Log($"[取走确认] 已完成 id={file.Id} name={file.Name} size={info.Length} reused={reused}");
            }
            else
            {
                Log($"[取走确认] 回报失败（下次轮询重试）id={file.Id} name={file.Name}");
            }
        }
        catch (IOException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log($"[取走确认] 异常（下次轮询重试）id={file.Id} err={ex.Message}");
        }
    }

    /// <summary>回读文件 SHA-256（小写 hex，与手机端发布摘要同格式）</summary>
    private static async Task<string> ComputeSha256Async(string path)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        var hash = await SHA256.HashDataAsync(stream);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>
    /// 轮询发件箱，只下载尚未接收过的新文件（静默，不打断用户）。
    ///
    /// 为什么必须有这一步：真实主流程是「手机碰标签 → 停在待上传页 → 再去选文件」，
    /// 碰标签那一刻发件箱还是空的；只在「发现手机」时下载一次的话，
    /// 用户随后选的文件永远不会被接收，表现为「碰了标签但文件没自动到电脑」。
    /// </summary>
    private async Task PollOutboxAsync()
    {
        if (_polling || _receiving || _exiting || !_settings.AutoDownloadOutbox)
        {
            return;
        }
        var phone = ResolvePhone();
        if (phone is null)
        {
            return;
        }
        _polling = true;
        try
        {
            var files = await _phone.ListOutboxAsync(phone);
            // FR-49：已下载但还没确认取走的任务也要再走一遍（复用本地文件，只补做确认）
            var fresh = new List<RemoteFile>();
            foreach (var f in files)
            {
                if (f.Id.Length > 0)
                {
                    var key = OutboxAckKey(f);
                    if (_ackedOutboxKeys.Contains(key))
                    {
                        continue;
                    }
                    if (_ackFailedOutboxKeys.Contains(key))
                    {
                        // 补发校验失败回报（送达即移除）；不重新下载，等手机端重试递增 attempts
                        if (_pendingFailAcks.TryGetValue(key, out var pending)
                            && await _phone.AckOutboxAsync(phone, f.Id, pending.Size, pending.Sha, ok: false, error: "checksum"))
                        {
                            _pendingFailAcks.Remove(key);
                        }
                        continue;
                    }
                    fresh.Add(f);
                    continue;
                }
                // 旧版手机端（无 id）：保持原行为，只下载没见过的文件
                if (!_received.Contains(f.DedupKey))
                {
                    fresh.Add(f);
                }
            }
            if (fresh.Count == 0)
            {
                return;
            }
            var count = await DownloadFilesAsync(phone, fresh);
            if (count > 0)
            {
                Log($"轮询下载 {count} 个新文件");
                Notify($"已自动接收 {count} 个文件", _settings.ResolvedDownloadFolder);
            }
        }
        catch
        {
            // 轮询失败静默：手机可能刚切后台/服务刚停，下一个 tick 会重试。
            // 若用的是兜底地址（发现已丢失），失败时验证一次：ping 不通才丢弃，
            // 否则继续用（手机切后台时服务仍活，通告停发但轮询要保持）。
            await VerifyLastKnownAsync(phone, "发件箱轮询");
        }
        finally
        {
            _polling = false;
        }
    }

    /// <summary>
    /// 轮询手机最新文字，按 id 去重后写入系统剪贴板。
    /// 与 PollOutboxAsync 独立：文件下载可能耗时数分钟，不能阻塞低延迟的文字传输。
    ///
    /// 线程说明：Tick 在 UI（STA）线程触发，await 默认回到同一线程，
    /// 因此可直接调用 WinForms 的 Clipboard。**切勿加 ConfigureAwait(false)**，
    /// 否则 continuation 落到非 STA 线程池，写剪贴板会抛 ThreadStateException。
    ///
    /// 隐私：只记录 id，绝不把文字内容写进日志（可能是密码/验证码）。
    /// </summary>
    private async Task PollClipAsync()
    {
        if (_clipPolling || _exiting || !_settings.AutoReceiveClip)
        {
            return;
        }
        var phone = ResolvePhone();
        if (phone is null)
        {
            return;
        }
        _clipPolling = true;
        try
        {
            // 令牌变化 = 手机端应用重启过，其文字 id 序列已重置，这里同步归零
            if (_clipToken != phone.Token)
            {
                _clipToken = phone.Token;
                _lastClipId = 0;
            }
            // since 固定传 0，**不再用本地游标过滤**（2026-11-28 重大故障修复）。
            //
            // 原做法：GetLatestClipAsync(phone, _lastClipId) + `clip.Id <= _lastClipId` 跳过。
            // 手机端旧实现是「从最新往前找未送达」，于是当电脑先消费了较新的一条（id 更大），
            // 游标前移后**较旧但未送达的帧永远满足不了 id > sinceId**，再也不会被返回；
            // 而补偿重放只覆盖 fileDeliver 帧，普通文字帧没有恢复路径 → 永久卡死，
            // 表现为「文字/边打边传发不过去」。手机端已改为最旧优先，
            // 这里配合传 0，让「未送达（delivered=false）」成为唯一事实源：
            // 每轮取最早未送达的那条，处理完 ack 后下一轮自然推进。
            var clip = await _phone.GetLatestClipAsync(phone, 0);
            if (clip is null)
            {
                return;
            }
            // 仍记录最新处理过的 id（日志/排查用），但不再用它做过滤
            _lastClipId = clip.Id;
            // 过时闸门（2026-12-06 用户要求）：帧从手机端创建时刻算起超过窗口仍未送达，
            // 说明当时就没传成功；此刻再注入只会把旧文字塞进用户当前输入框。
            // 只 ack 作废：手机端 ack 只标记 delivered，不影响「回看 / 重发」。
            if (DropIfStale(DeliveryFreshness.StampOf(clip), "text", clip.Id,
                    $"realtime={clip.Realtime} fileDeliver={clip.FileDeliver} len={clip.Text.Length}"))
            {
                // 登记已处理：中继推送 / 下一轮轮询再遇到同一帧时不再重复判定
                MarkClipApplied(clip.Id);
                await _phone.AckClipAsync(phone, clip.Id);
                return;
            }
            // 中继推送路径可能已经把这一帧注入过了（推送比轮询快）：
            // 此时只需补一个 ack 把手机端队列清干净，绝不能再注入一遍，
            // 否则同一段文字会重复堆叠（2026-11-28 方案 A 去重）。
            if (IsClipApplied(clip.Id))
            {
                await _phone.AckClipAsync(phone, clip.Id);
                return;
            }
            MarkClipApplied(clip.Id);
            var target = TextInjector.IsSupported ? TextInjector.DescribeForegroundWindow() : "(非 Windows)";
            // 取帧心跳：确认「帧到底有没有被托盘取到」。之前缺失这行，
            // 导致「队列已空但屏幕无字」时无法判断是没取到还是取了没注入（2026-11-28 补）。
            Log($"[取帧] id={clip.Id} realtime={clip.Realtime} enter={clip.Enter}"
                + $" fileDeliver={clip.FileDeliver} len={clip.Text.Length} target=[{target}]");
            // 投递方式优先：手机端逐条下发的 clipboard 模式只写电脑剪贴板，绝不注入任何窗口。
            // 此前实时差分分支先于 clip.Mode 判断执行，同网时轮询先取到帧后把验证码敲进了前台
            // 输入框、剪贴板却没写入（2026-12-15 真机 PoC 实测）；这里提前统一处理，与中继路径
            // ApplyRelayClip 的 clipboard 分支语义保持一致。
            if (clip.Mode == AppSettings.ClipModeClipboard && clip.Text.Length > 0)
            {
                SetClipboardFromPhone(clip.Text);
                Log($"[推送帧] 已写入电脑剪贴板（轮询）id={clip.Id} len={clip.Text.Length} mode=clipboard");
                var verificationCode = VerificationCode.Extract(clip.Text);
                if (verificationCode is not null)
                {
                    NotifyVerificationCode(verificationCode);
                }
                else
                {
                    Notify("文字已复制到剪贴板", "可直接 Ctrl+V 粘贴到任意位置");
                }
                await _phone.AckClipAsync(phone, clip.Id);
                return;
            }
            // 实时同步输入：手机端每次打字停顿都推一条「当前完整文本」，
            // 这里与「电脑端已注入的文本」做差分，只补差异部分（含退格删除），
            // 避免每次整段重打导致重复堆叠。纯回车/文件投递仍走下面的常规分支。
            if (_settings.RealtimeSync && clip.Enter == false && clip.FileDeliver == false
                && TextInjector.IsSupported && _settings.IsClipInjectMode)
            {
                ApplyRealtimeDiff(clip.Text, target);
                await _phone.AckClipAsync(phone, clip.Id);
                return;
            }
            // 实时帧在开关关闭（或本机设为仅剪贴板）时直接确认丢弃：
            // 它是打字中间态而非用户点「发送」的消息，落入下方常规分支
            // 会把每个中间态整段键入，越打越重复。手动发送帧（realtime=false）不受影响。
            if (clip.Realtime)
            {
                await _phone.AckClipAsync(phone, clip.Id);
                return;
            }
            if (clip.Text.Length == 0)
            {
                // 纯回车事件（手机「Enter」按钮）：不动剪贴板、不动输入框内容，只按一次回车
                if (clip.Enter && TextInjector.IsSupported)
                {
                    var sent = TextInjector.PressEnter();
                    Notify(sent ? "已发送回车" : "回车发送被系统拦截", sent ? "等同在电脑上按 Enter" : "请手动按 Enter");
                    Log($"已接收回车 id={clip.Id} ok={sent} target=[{target}]");
                }
            }
            else
            {
                SetClipboardFromPhone(clip.Text);
                // 投递方式以「手机端下拉框」为准（每条消息自带 mode）；
                // 旧版手机不下发时回退到本地默认设置，保证兼容。
                var inject = clip.Mode.Length > 0
                    ? clip.Mode != AppSettings.ClipModeClipboard
                    : _settings.IsClipInjectMode;
                // 文字一律先写剪贴板（注入失败或用户想手动粘贴时都靠它兜底）。
                if (TextInjector.IsSupported && inject)
                {
                    // Unicode 逐字符键入，不用 Ctrl+V：
                    // 实测无扫描码的 Ctrl+V 会被目标应用静默忽略（SendInput 仍返回成功）；
                    // Unicode 通道不依赖剪贴板与组合键，最稳。
                    var typed = TextInjector.TypeText(clip.Text);
                    var entered = !clip.Enter || TextInjector.PressEnter();
                    if (typed && entered)
                    {
                        // 一键回输入框：文字成功键入后记忆目标窗口与输入光标位置
                        InputReturnTarget.Record();
                        Notify(clip.Enter ? "已输入并回车" : "文字已输入到当前输入框",
                            clip.Enter ? "已键入并回车发出" : "已键入，可继续编辑");
                        Log($"已接收文字 id={clip.Id} enter={clip.Enter} 键入成功 target=[{target}]");
                    }
                    else
                    {
                        // 常见原因：目标窗口以管理员权限运行（UIPI 禁止低权限进程注入），
                        // 或当时没有输入框获得焦点。文字已在剪贴板，手动粘贴即可。
                        Notify("已复制，但自动输入被系统拦截",
                            "目标窗口可能以管理员权限运行，请手动 Ctrl+V 粘贴");
                        Log($"已接收文字 id={clip.Id} enter={clip.Enter} 键入失败 typed={typed} entered={entered} target=[{target}]");
                    }
                }
                else
                {
                    // 「只复制到剪贴板」模式：不碰焦点输入框，交给用户自己 Ctrl+V
                    Notify("文字已复制到剪贴板", "可直接 Ctrl+V 粘贴到任意位置");
                    Log($"已接收文字 id={clip.Id} 模式=剪贴板 target=[{target}]");
                }
            }
            // 文件投递：手机端选完附件点「发送」→ 把这一批新文件下载后直接粘贴进当前输入框。
            // 放在 ack 之前执行，投递结果（成功/降级）能一并告知用户。
            if (clip.FileDeliver)
            {
                // 与补偿重放互斥（同一批文件不能被粘贴两次）；拿不到锁就跳过，
                // 该帧尚未 ack，补偿路径下个 tick 会接手投递。
                if (await _deliverGate.WaitAsync(0))
                {
                    try
                    {
                        await DeliverFilesAsync(phone, clip.FileNames);
                        // 登记已投递：补偿重放据此跳过，避免同一条被投两次
                        _deliveredClipIds.Add(clip.Id);
                    }
                    finally
                    {
                        _deliverGate.Release();
                    }
                }
                else
                {
                    return; // 让补偿路径处理，不 ack
                }
            }
            await _phone.AckClipAsync(phone, clip.Id);
        }
        catch (Exception ex)
        {
            // 轮询失败不再完全静默（2026-11-29 补）：此前这里是裸 catch，
            // 导致「手机在推、队列空了、托盘却零日志」这种矛盾现象无从定位。
            // 限流：同一条链路 30 秒内最多记一次，避免手机冻结期刷屏。
            if ((DateTime.UtcNow - _clipPollErrorAtUtc).TotalSeconds >= 30)
            {
                _clipPollErrorAtUtc = DateTime.UtcNow;
                Log($"[文字轮询异常] {ex.GetType().Name}: {ex.Message}");
            }
            // 兜底地址失败时验证（15 秒节流），ping 通则继续用，不通才丢弃。
            await VerifyLastKnownAsync(phone, "文字轮询");
        }
        finally
        {
            _clipPolling = false;
        }
    }

    /// <summary>
    /// 把手机端刚发来的文件投递到电脑当前焦点输入框。
    ///
    /// 流程：列发件箱 → 只挑尚未接收过的新文件 → 下载到下载目录
    /// → 写文件剪贴板（CF_HDROP，等价资源管理器复制文件）→ Ctrl+V 粘贴。
    ///
    /// 失败降级：微信 PC、普通网页 &lt;input type=file&gt; 不接受粘贴文件，
    /// 此时在资源管理器里选中文件，让用户手动拖入——这是唯一稳妥的手动方式。
    /// </summary>
    private async Task<bool> DeliverFilesAsync(DiscoveredPhone phone, string[] clipFileNames, CancellationToken ct = default)
    {
        if (!FileInjector.IsSupported)
        {
            return false;
        }
        IReadOnlyList<RemoteFile> all;
        List<RemoteFile>? exact = null;
        try
        {
            // ct 只在这里生效：列目录是一次轻量请求，跨网时用它快速失败，
            // 让投递链立刻转到云端通道（2026-12-06 延迟优化）。
            all = await _phone.ListOutboxAsync(phone, ct);
            if (clipFileNames.Length > 0)
            {
                // 精确投递：手机端会把本次选中的文件名列表一起下发，只投这些文件。
                // 手机「预告帧」可能早于发件箱本地发布到达（先推帧再提交发布），
                // 首次列表看不到名单文件属正常竞态：短等重试约 1.5 秒，等文件落进发件箱。
                var wanted = new HashSet<string>(clipFileNames, StringComparer.OrdinalIgnoreCase);
                exact = all.Where(f => wanted.Contains(f.Name)).ToList();
                for (var attempt = 0; exact.Count == 0 && attempt < 10; attempt++)
                {
                    await Task.Delay(150, ct);
                    all = await _phone.ListOutboxAsync(phone, ct);
                    exact = all.Where(f => wanted.Contains(f.Name)).ToList();
                }
            }
        }
        catch
        {
            // 列发件箱失败/等待超时：手机可能刚切后台（或已跨网不可达），交给调用方兜底云端
            return false;
        }
        // 兼容旧版手机：不下发名单时沿用原有「最近文件/未见过的文件」逻辑。
        if (clipFileNames.Length == 0 && all.Count == 0)
        {
            return true;
        }
        List<RemoteFile> candidates;
        if (exact is not null)
        {
            if (exact.Count == 0)
            {
                // 轮询先确认取走会让手机立刻删掉发件箱文件，帧稍后到达时列表里已没有它。
                // 此时按文件名查最近确认缓存（2 分钟内），复用刚下载的本地文件投递；
                // 缓存也找不到才放弃，不再退回「最近文件」兜底，避免把历史文件误粘进当前输入框。
                var recent = new List<RemoteFile>();
                var deadline = DateTime.UtcNow.AddSeconds(-120);
                lock (_recentAckedGate)
                {
                    foreach (var name in clipFileNames)
                    {
                        if (_recentAckedFiles.TryGetValue(name, out var acked) && acked.AckedAt >= deadline)
                        {
                            recent.Add(acked.File);
                        }
                    }
                }
                if (recent.Count == 0)
                {
                    Log($"投递名单 {clipFileNames.Length} 个在发件箱未找到（已等待约 1.5 秒），放弃兜底");
                    return false;
                }
                exact = recent;
            }
            candidates = exact;
        }
        else
        {
            var fresh = new List<RemoteFile>();
            foreach (var f in all)
            {
                if (!_received.Contains(f.DedupKey))
                {
                    fresh.Add(f);
                }
            }
            candidates = fresh.Count > 0
                ? fresh
                : all.OrderByDescending(f => f.Mtime).Take(FileDeliverFallbackCount).ToList();
        }
        var folder = _settings.ResolvedDownloadFolder;
        var saved = new List<string>();
        foreach (var f in candidates)
        {
            try
            {
                // 下载用 CancellationToken.None：800ms 只用于「列目录」快速判活，
                // 同网大文件下载可能远超该时长，不能被它误杀。
                // 走共享下载入口：轮询已下载落盘的文件直接复用路径，避免重复下载出第二份
                var path = await DownloadOnceAsync(phone, f, folder);
                saved.Add(path);
            }
            catch (Exception ex)
            {
                Log($"投递文件下载失败 name={f.Name} err={ex.Message}");
            }
        }
        if (saved.Count == 0)
        {
            return false;
        }
        var target = TextInjector.DescribeForegroundWindow();
        var pasted = FileInjector.PasteFiles(saved.ToArray());
        if (pasted)
        {
            Notify($"已投递 {saved.Count} 个文件", "已粘贴到当前输入框；若没出现，请手动拖入");
            Log($"文件投递 id 完成 count={saved.Count} 已粘贴 target=[{target}]");
        }
        else
        {
            // 降级：目标不接受粘贴文件（微信/网页常见），定位文件让用户拖
            FileInjector.RevealInExplorer(saved.ToArray());
            Notify($"已下载 {saved.Count} 个文件", "目标输入框不支持粘贴文件，请在资源管理器中拖入");
            Log($"文件投递 count={saved.Count} 粘贴失败已降级 target=[{target}]");
        }
        return true;
    }

    /// <summary>
    /// 补偿重放：把「尚未送达的文件投递帧」重新消费掉。
    ///
    /// 要治的竞态（2026-11-25「+号上传文件点完没反应」）：
    ///   手机点「+」选完文件 → addFile 入发件箱 + pushClip(fileDeliver=true, id=A)
    ///   → 若托盘此前已 ack 了一条 id 更大的实时帧 B（A &lt; B，比如用户随后又打了字）
    ///   → _lastClipId 前进到 B → GetLatestClipAsync(since=B) 永远看不到 A
    ///   → A 这条投递帧被永久跳过，用户看到「点了 + 号毫无反应」。
    ///
    /// 修法：不再依赖 id 顺序。直接问手机「还有哪些投递帧没送达」（与 id 无关），
    /// 逐个投递。投过的 id 记进 _deliveredClipIds，避免反复粘贴同一批文件。
    /// </summary>
    private async Task ReplayPendingDeliveriesAsync()
    {
        if (_receiving || _exiting || !_settings.AutoDownloadOutbox)
        {
            return;
        }
        // 重入守卫（2026-11-28 补）：tick 每 0.5 秒触发一次，而一次网络请求要好几秒，
        // 加上「先取数据后拿锁」之后多个调用会并发堆积（实测手机无响应时 40 秒内
        // 累计 30 次失败）。加这个标志保证同一时刻只有一次补偿重放在跑。
        if (_replayBusy)
        {
            return;
        }
        // 退避窗口内不重试：避免掉线期间每 0.5 秒打一次网络并刷日志
        if (DateTime.UtcNow < _replayNotBeforeUtc)
        {
            return;
        }
        var phone = ResolvePhone();
        if (phone is null)
        {
            return; // 手机掉线中：下个 tick 再试，投递帧仍在手机端队列里不会丢
        }
        _replayBusy = true;
        try
        {
            await ReplayCoreAsync(phone);
        }
        finally
        {
            _replayBusy = false;
        }
    }

    /// <summary>补偿重放的主体（由 <see cref="ReplayPendingDeliveriesAsync"/> 做重入与退避控制）</summary>
    private async Task ReplayCoreAsync(DiscoveredPhone phone)
    {
        // 与正常投递路径互斥：两者都调 DeliverFilesAsync，并发会把同一批文件粘贴两次。
        // ⚠️ 顺序很关键：**先取数据、后拿锁**（2026-11-28 修）。
        // 此前是先拿锁再发网络请求，一旦手机不回响应，锁会被占住整个 HTTP 超时，
        // 正常投递路径的 WaitAsync(0) 全部落空 —— 用户表现为「+号图片不进电脑输入框」。
        IReadOnlyList<RemoteClip> pending;
        try
        {
            pending = await _phone.GetUndeliveredDeliveriesAsync(phone);
            // 请求成功即清零退避（哪怕没有待投递帧）
            _replayFailures = 0;
            _replayNotBeforeUtc = DateTime.MinValue;
        }
        catch (Exception ex)
        {
            NoteReplayFailure(ex);
            return;
        }
        if (pending.Count == 0)
        {
            return;
        }

        if (!await _deliverGate.WaitAsync(0))
        {
            return; // 正常路径正在投递，下个 tick 再看
        }
        try
        {
            foreach (var clip in pending)
            {
                if (_deliveredClipIds.Contains(clip.Id))
                {
                    // 正常路径已投过：只需补一个 ack，避免手机端永远显示未送达
                    await _phone.AckClipAsync(phone, clip.Id);
                    continue;
                }
                // 过时闸门（2026-12-06 用户要求）：掉线 / 手机冻结期间堆积的投递帧，
                // 超过窗口就只 ack 作废，不再下载重投 —— 用户当时没传成功的文件，
                // 晚几分钟再突然粘进输入框只会是垃圾。
                if (DropIfStale(DeliveryFreshness.StampOf(clip), "file", clip.Id,
                        $"names={clip.FileNames.Length}"))
                {
                    // 登记已投递 + 推进游标，避免同一帧被反复取出、反复判定
                    _deliveredClipIds.Add(clip.Id);
                    _lastClipId = Math.Max(_lastClipId, clip.Id);
                    await _phone.AckClipAsync(phone, clip.Id);
                    continue;
                }
                // 复用正常投递路径：只投这一次下发的文件名，不做「最近文件」兜底，
                // 因为补偿重放必须精确，否则会把无关的历史文件粘进输入框。
                await DeliverFilesAsync(phone, clip.FileNames);
                _deliveredClipIds.Add(clip.Id);
                _lastClipId = Math.Max(_lastClipId, clip.Id);
                // 逐帧 ack：只 ack 最后一帧会让前面的帧在手机端仍是未送达，
                // 托盘重启后（_deliveredClipIds 清空）会把它们再投一遍。
                await _phone.AckClipAsync(phone, clip.Id);
                Log($"补偿重放投递 id={clip.Id} 文件数={clip.FileNames.Length} 完成");
            }
        }
        catch (Exception ex)
        {
            NoteReplayFailure(ex);
        }
        finally
        {
            _deliverGate.Release();
        }
    }

    /// <summary>
    /// 中继推送来的文字/实时帧 → 立即注入（方案 A，2026-11-28）。
    ///
    /// 这条路径**完全不访问手机 HTTP**，所以手机被系统冻结时照样能工作——
    /// 这正是「边打边传失效」的根治点。文件投递除外：它需要从手机下载文件，
    /// 仍交给轮询路径（推送到达后会在去重集合里登记，轮询只补 ack 不重复注入）。
    /// </summary>
    /// <summary>
    /// 心跳里的「中继下行」读数：用来区分「socket 连着但早就不收帧」（僵尸连接）
    /// 与「链路正常、只是手机没发东西」。换网掉线排查时靠它一眼定性
    ///（中继每 30 秒有应用层心跳，读数持续变大 = 链路已死）。
    /// </summary>
    private string RelayDownlinkText()
    {
        var relay = _relay;
        if (relay is null)
        {
            return "未启动";
        }
        if (!relay.IsConnected)
        {
            return "未连接";
        }
        var sec = (int)(DateTime.UtcNow - relay.LastInboundUtc).TotalSeconds;
        return $"{sec}s前";
    }

    private void ApplyRelayClip(RelayClip c)
    {
        if (IsClipApplied(c.Id))
        {
            return; // 已处理过（轮询先到），直接忽略
        }
        // 过时闸门（2026-12-06 用户要求）：中继推送在极端情况下也可能延迟很久
        //（手机长时间冻结后一次性补发），过时帧一律不注入。
        // 中继路径没有 phone 句柄、无法直接 ack，因此只做本地登记；
        // 手机端那条记录仍是未送达，后续 HTTP 轮询会取到它并走同一闸门作废（含 ack）。
        if (DropIfStale(DeliveryFreshness.StampOf(c), c.FileDeliver ? "relay-file" : "relay-text", c.Id,
                $"realtime={c.Realtime} len={c.Text.Length} names={c.FileNames.Length}"))
        {
            MarkClipApplied(c.Id);
            return;
        }
        // 文件投递（手机「+」选的图片/文件，2026-11-28 修复）：
        // **必须在这里立刻下载投递**，不能交给轮询——此前是「先登记已处理再 return」，
        // 轮询路径看到 id 已登记就只补 ack 不投递，等于文件帧永远投不出去
        // （用户现象：文字边打边传正常，但 +号选的文件电脑端永远收不到）。
        if (c.FileDeliver)
        {
            _ = DeliverRelayFilesAsync(c);
            return;
        }
        // 手机端每条文字帧自带投递方式（clip.Mode）：clipboard 模式一律只写电脑剪贴板，
        // 不注入任何焦点窗口。此前中继路径忽略了 Mode，clipboard 模式的验证码会被
        // 实时差分敲进前台输入框（2026-12-15 真机 PoC 实测，与轮询路径语义不一致）。
        if (c.Text.Length > 0 && c.Mode == AppSettings.ClipModeClipboard)
        {
            if (!MarkClipApplied(c.Id))
            {
                return;
            }
            SetClipboardFromPhone(c.Text);
            Log($"[推送帧] 已写入电脑剪贴板 id={c.Id} len={c.Text.Length} mode=clipboard");
            var verificationCode = VerificationCode.Extract(c.Text);
            if (verificationCode is not null)
            {
                NotifyVerificationCode(verificationCode);
            }
            else
            {
                Notify("文字已复制到剪贴板", "可直接 Ctrl+V 粘贴到任意位置");
            }
            return;
        }
        if (!TextInjector.IsSupported || !_settings.IsClipInjectMode)
        {
            // 本机设为「仅剪贴板」：不在焦点输入框注入，但仍要写入剪贴板并登记已处理
            if (!MarkClipApplied(c.Id))
            {
                return;
            }
            if (c.Text.Length > 0)
            {
                SetClipboardFromPhone(c.Text);
                Notify("文字已复制到剪贴板", "可直接 Ctrl+V 粘贴到任意位置");
                Log($"[推送帧] 已写入电脑剪贴板（本机设置）id={c.Id} len={c.Text.Length}");
            }
            return;
        }
        if (!MarkClipApplied(c.Id))
        {
            return;
        }
        var target = TextInjector.DescribeForegroundWindow();
        Log($"[推送帧] id={c.Id} realtime={c.Realtime} enter={c.Enter} len={c.Text.Length} target=[{target}]");
        try
        {
            // 实时帧（打字中间态）只在「实时同步输入」打开时才落键盘。
            // 关闭时它只是中间态：整段键入会把「你好」变成「你好你好世界」，
            // 与轮询路径（PollClipAsync 里的同款判断）保持同一语义。
            if (c.Realtime && !_settings.RealtimeSync)
            {
                Log($"[推送帧] realtime 帧跳过（实时同步开关关闭）id={c.Id} len={c.Text.Length}");
                return;
            }
            if (_settings.RealtimeSync && !c.Enter)
            {
                ApplyRealtimeDiff(c.Text, target);
                return;
            }
            var typed = TextInjector.TypeText(c.Text);
            var entered = !c.Enter || TextInjector.PressEnter();
            if (typed && entered)
            {
                // 一键回输入框：中继推送路径成功键入后同样记忆目标窗口与光标位置
                InputReturnTarget.Record();
            }
            Log($"[推送帧] 键入 typed={typed} entered={entered} target=[{target}]");
        }
        catch (Exception ex)
        {
            Log($"[推送帧] 注入异常：{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// 中继推送来的「文件投递」帧：立刻从手机发件箱下载并粘贴到焦点输入框。
    ///
    /// 为什么放在推送路径而不复用轮询：手机「+」选完文件点发送时，手机一定在前台
    /// （HTTP 可用），此时推送帧一到就下载最可靠；等轮询则可能碰上手机被系统冻结，
    /// 一卡就是几十秒甚至永久收不到。文件本身仍走手机 HTTP 下载（推送帧只带文件名）。
    /// </summary>
    private async Task DeliverRelayFilesAsync(RelayClip c)
    {
        if (!MarkClipApplied(c.Id))
        {
            return;
        }
        // 二次判龄：从「收到帧」到「真正开始下载」之间可能已经耗掉不少时间
        //（通道链串行尝试 + 局域网试探），过时就不再下载、也不再交回轮询。
        if (DropIfStale(DeliveryFreshness.StampOf(c), "relay-file", c.Id, $"names={c.FileNames.Length}"))
        {
            return;
        }
        if (!FileInjector.IsSupported)
        {
            Log("[推送帧] 本机不支持文件粘贴，仅下载到下载目录");
        }

        // 通道链（2026-12-06 多平台铺路）：按优先级依次尝试，任一成功即完成。
        //
        // 顺序「局域网 → 云端」：
        //   · 同网走局域网更快、不耗云端额度；
        //   · 跨网时局域网会快速失败（各通道自己控超时），再落到云端。
        //
        // 为什么改成链式而不是原来的 if/else：原实现靠「有没有手机对象」决定分支，
        // 而 _lastKnownPhone 兜底会让过期的手机对象看起来永远可用 →
        // 跨网时走进局域网死路、云端分支执行不到（TC-031）。
        // 抽象成通道后，新增平台（Android/iOS）只需实现 IFileSource 并注册，
        // 本方法不用改。
        var chain = new FileSourceChain(Log, new LanFileSource(this), new CloudFileSource(this));
        if (await chain.DeliverAsync(c, CancellationToken.None))
        {
            return;
        }

        // 两路都没成功：交回轮询。
        // 同网时轮询能接手；跨网时轮询同样打不到手机，只能等用户重发或重扫配对。
        UnmarkClipApplied(c.Id);
        // 明确告知失败：否则用户只看到「正在接收」气泡后再无下文，更困惑
        Notify("文件接收失败", "云端上传未完成或网络中断，请在手机上重新发送");
        Log($"[推送帧] 文件投递未完成，交回轮询 id={c.Id} names={c.FileNames.Length} shareIds={(c.FileIds?.Length ?? 0)}");
    }

    /// <summary>
    /// 局域网通道：回连手机 HTTP 取文件（同网快路径）。
    ///
    /// 超时策略（2026-12-06 实测调优）：
    ///   · 帧里带 shareId（有云端兜底）→ 最多 5 秒。不可达时实测默认超时会白等 21 秒；
    ///   · 手机未被 mDNS 发现 → 2.5 秒快速试探；
    ///   · 确实被发现且无云端凭据 → 用默认超时（只能靠局域网）。
    /// </summary>
    private async Task<bool> DeliverViaLanAsync(RelayClip c, CancellationToken ct)
    {
        var phone = ResolvePhone();
        if (phone is null)
        {
            Log($"[推送帧] 未发现手机，跳过局域网 id={c.Id}");
            return false;
        }
        var shareIds = c.FileIds ?? Array.Empty<string>();
        var freshlyDiscovered = _discovery.Current is not null;

        // ===== 延迟优化（2026-12-06 用户反馈「跨网图片文件要 5-6 秒」）=====
        //
        // 跨网时 mDNS 一定扫不到手机（不同网络），但 _lastKnownPhone 还留着上次同网的对象，
        // 于是「试局域网」纯粹是白等。实测这 5 秒占了端到端延迟的绝大部分。
        //
        // 因此：**没被 mDNS 真发现 + 有云端凭据 → 直接跳过局域网**，立刻走云端。
        // 代价：极少数「mDNS 失效但局域网其实可达」的场景会走云端（慢一点但不失败）。
        // 收益：跨网延迟从 ~5-6 秒降到 ~1-2 秒，这是用户可感知的体验差异。
        if (!freshlyDiscovered && shareIds.Length > 0)
        {
            Log($"[推送帧] 手机未被 mDNS 发现且已有云端凭据，跳过局域网直连 id={c.Id}");
            return false;
        }

        // 真被发现时才试局域网。2026-12-06 实测：跨网时发现结果有 90 秒 TTL，
        // 会误判「手机还在」，于是白等 2000ms。这里压到 800ms——
        // 同网「列目录」只需几十毫秒，800ms 足够；超时就立刻转云端。
        // 注意：800ms 只约束「列目录」，文件下载本身不受此限制（见 DeliverFilesAsync）。
        var lanTimeoutMs = freshlyDiscovered
            ? (shareIds.Length > 0 ? 800 : 0)
            : 2500;
        if (!freshlyDiscovered)
        {
            Log($"[推送帧] 手机未被 mDNS 发现（疑似跨网），局域网仅快速试探 {lanTimeoutMs}ms id={c.Id}");
        }
        if (!await _deliverGate.WaitAsync(TimeSpan.FromSeconds(8), ct))
        {
            Log($"[推送帧] 局域网投递等锁超时，交给下一个通道 id={c.Id}");
            return false;
        }
        CancellationTokenSource? lanCts = null;
        try
        {
            lanCts = lanTimeoutMs > 0 ? new CancellationTokenSource(lanTimeoutMs) : null;
            var token = lanCts is null ? ct : lanCts.Token;
            Log($"[推送帧] 开始局域网投递 id={c.Id} count={c.FileNames.Length} names=[{string.Join(",", c.FileNames)}]");
            var lanOk = await DeliverFilesAsync(phone, c.FileNames, token);
            if (!lanOk)
            {
                return false;
            }
            await _phone.AckClipAsync(phone, c.Id);
            Log($"[推送帧] 文件投递完成（局域网）id={c.Id}");
            return true;
        }
        finally
        {
            lanCts?.Dispose();
            _deliverGate.Release();
        }
    }

    /// <summary>云端通道：凭手机上传时创建的 shareId 匿名取件（跨网主路径，也是 iOS 后台唯一可行路径）。</summary>
    private async Task<bool> DeliverViaCloudAsync(RelayClip c, CancellationToken ct)
    {
        var shareIds = c.FileIds ?? Array.Empty<string>();
        if (shareIds.Length == 0)
        {
            Log($"[推送帧] 帧内无云端凭据（手机版本过旧或未登录？）id={c.Id}");
            return false;
        }
        return await DeliverFromCloudWithGateAsync(shareIds, c.FileNames, c.Id);
    }

    /// <summary>局域网通道适配器（把 TrayContext 的内部能力暴露成 IFileSource）</summary>
    private sealed class LanFileSource : IFileSource
    {
        private readonly TrayContext _owner;

        public LanFileSource(TrayContext owner)
        {
            _owner = owner;
        }

        public string Name => "lan";

        public Task<bool> TryDeliverAsync(RelayClip clip, CancellationToken ct)
            => _owner.DeliverViaLanAsync(clip, ct);
    }

    /// <summary>云端通道适配器</summary>
    private sealed class CloudFileSource : IFileSource
    {
        private readonly TrayContext _owner;

        public CloudFileSource(TrayContext owner)
        {
            _owner = owner;
        }

        public string Name => "cloud";

        public Task<bool> TryDeliverAsync(RelayClip clip, CancellationToken ct)
            => _owner.DeliverViaCloudAsync(clip, ct);
    }

    /// <summary>
    /// 抢投递锁后执行云端取件，锁忙则重试（2026-12-06）。
    ///
    /// 为什么不能「锁忙就放弃」：跨网时手机实时输入会让「文字轮询」长时间占用投递锁，
    /// 而跨网没有局域网轮询可以兜底——一旦丢弃这条帧，文件就永久丢了
    /// （用户实测「跨网文字能传、文件卡住」正是这个原因）。
    /// 因此这里最多重试 6 次、每次等锁 5 秒，总约 30 秒窗口。
    /// </summary>
    private async Task<bool> DeliverFromCloudWithGateAsync(string[] shareIds, string[] expectedNames, long clipId)
    {
        const int maxAttempts = 6;
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            if (await _deliverGate.WaitAsync(TimeSpan.FromSeconds(5)))
            {
                try
                {
                    Log($"[推送帧] 云端取件开始 id={clipId} shareIds={shareIds.Length} 第{attempt}次");
                    return await DeliverFromCloudAsync(shareIds, expectedNames);
                }
                finally
                {
                    _deliverGate.Release();
                }
            }
            Log($"[推送帧] 云端取件等锁超时 id={clipId} 第{attempt}/{maxAttempts}次，稍后重试");
            await Task.Delay(1500);
        }
        return false;
    }

    private async Task<bool> DeliverFromCloudAsync(string[] shareIds, string[] expectedNames)
    {
        // 上传中提示（2026-12-06 用户要求修正）：
        // 只弹托盘气泡，**绝不往用户输入框里打文字**。
        // 原因：占位文字会残留在聊天框/输入框里，用户得手动删掉，体验更差；
        // 而且退格清除有误删用户内容的风险。气泡 4 秒自动消失，足够传达「正在传」。
        // 即时反馈：跨网大文件要等手机把文件传上云（几 MB 在热点上可能 20~60 秒）。
        // 这段时间电脑端如果毫无动静，用户会以为失败了。
        if (shareIds.Length > 0)
        {
            Notify($"正在接收 {shareIds.Length} 个文件", "云端上传中，完成后会自动送达…");
        }

        // ===== 阶段一：逐个解析（必须串行，因为要等每个分享就绪）=====
        var ready = new List<(string ShareId, CloudPickedFile File, long ResolveMs)>();
        var index = 0;
        foreach (var shareId in shareIds)
        {
            var name = index < expectedNames.Length ? expectedNames[index] : string.Empty;
            index++;
            var resolveStart = System.Diagnostics.Stopwatch.GetTimestamp();
            // 方案③（2026-12-06）：手机「先发帧、后建分享」，托盘收到帧时分享记录
            // 可能还不存在（SHARE_NOT_FOUND / FILE_NOT_FOUND）。这类错误是暂时性的，
            // 短间隔重试即可——等待期与手机上传并行，用户感知不到。
            // 终态错误（已过期/已撤销/非法）不重试，立即失败。
            CloudPickedFile? picked = null;
            string lastCode = string.Empty;
            var resolveDeadline = DateTime.UtcNow.AddMilliseconds(CloudPendingWaitMs);
            var attempt = 0;
            while (true)
            {
                attempt++;
                var outcome = await _cloudPickup.ResolveDetailedAsync(shareId);
                if (outcome.File is not null)
                {
                    picked = outcome.File;
                    break;
                }
                lastCode = outcome.Code;
                if (!outcome.Retryable || DateTime.UtcNow >= resolveDeadline)
                {
                    break;
                }
                // 退避轮询：前 5 秒用 250ms（小文件很快就好），之后逐步拉长。
                // 为什么不能一直 250ms：服务端对 resolve 限频 120 次/分钟，
                // 45 秒 × 250ms = 180 次会被限频，反而更慢。
                var waitedMs = (long)System.Diagnostics.Stopwatch.GetElapsedTime(resolveStart).TotalMilliseconds;
                var waitMs = waitedMs < 5000 ? 250 : (waitedMs < 15000 ? 600 : 1500);
                await Task.Delay(waitMs);
            }
            var resolveMs = (long)System.Diagnostics.Stopwatch.GetElapsedTime(resolveStart).TotalMilliseconds;
            if (picked is null)
            {
                Log($"云端取件：shareResolve 失败 shareId={shareId} name={name} "
                    + $"code={(lastCode.Length > 0 ? lastCode : "(网络错误)")} 尝试={attempt}次 耗时={resolveMs}ms");
                continue;
            }
            if (attempt > 1)
            {
                Log($"云端取件：分享已就绪 shareId={shareId} 等待={resolveMs}ms 尝试={attempt}次");
            }
            ready.Add((shareId, picked, resolveMs));
        }

        // ===== 阶段二：并行下载（2026-12-06）=====
        //
        // 为什么要并行：原先逐文件串行下载，每个文件都要付一次「首字节延迟」，
        // 实测单文件 TTFB 约 300ms，10 张图就白白多花 3 秒。
        // 下载地址各不相同、互不依赖，可安全并行；限并发 3 避免抢占上行/触发限流。
        // 结果按原顺序收集，保证粘贴顺序与手机端选择顺序一致。
        var saved = new List<string>();
        if (ready.Count > 0)
        {
            var paths = new string?[ready.Count];
            using var limit = new SemaphoreSlim(Math.Min(3, ready.Count));
            var downloadStart = System.Diagnostics.Stopwatch.GetTimestamp();
            var tasks = new List<Task>(ready.Count);
            for (var i = 0; i < ready.Count; i++)
            {
                var slot = i;
                var item = ready[slot];
                tasks.Add(Task.Run(async () =>
                {
                    await limit.WaitAsync();
                    try
                    {
                        var oneStart = System.Diagnostics.Stopwatch.GetTimestamp();
                        var path = await _cloudPickup.DownloadAsync(item.File, _settings.ResolvedDownloadFolder);
                        var oneMs = (long)System.Diagnostics.Stopwatch.GetElapsedTime(oneStart).TotalMilliseconds;
                        if (path is null)
                        {
                            Log($"云端取件：下载失败 name={item.File.Name} 解析={item.ResolveMs}ms 下载={oneMs}ms");
                            return;
                        }
                        paths[slot] = path;
                        Log($"云端取件成功 name={item.File.Name} 解析={item.ResolveMs}ms 下载={oneMs}ms → {path}");
                    }
                    finally
                    {
                        limit.Release();
                    }
                }));
            }
            await Task.WhenAll(tasks);
            var totalMs = (long)System.Diagnostics.Stopwatch.GetElapsedTime(downloadStart).TotalMilliseconds;
            if (ready.Count > 1)
            {
                Log($"云端取件：{ready.Count} 个文件并行下载完成 总耗时={totalMs}ms");
            }
            // 按原顺序收集，失败的跳过
            for (var i = 0; i < paths.Length; i++)
            {
                if (paths[i] is not null)
                {
                    _received.Add($"cloud:{ready[i].ShareId}");
                    saved.Add(paths[i]!);
                }
            }
        }
        if (saved.Count == 0)
        {
            return false;
        }
        // 粘贴前先清掉占位提示，文件才会落在刚才打提示的位置
        // 与局域网路径完全一致：粘贴到焦点输入框，失败则定位文件让用户拖入
        var target = TextInjector.DescribeForegroundWindow();
        if (FileInjector.IsSupported && FileInjector.PasteFiles(saved.ToArray()))
        {
            Notify($"已投递 {saved.Count} 个文件", "跨网云端送达，已粘贴到当前输入框");
            Log($"云端取件投递完成 count={saved.Count} 已粘贴 target=[{target}]");
        }
        else
        {
            FileInjector.RevealInExplorer(saved.ToArray());
            Notify($"已下载 {saved.Count} 个文件", "跨网云端送达，已保存到下载目录");
            Log($"云端取件投递完成 count={saved.Count} 未粘贴已定位文件 target=[{target}]");
        }
        return true;
    }

    /// <summary>登记已注入的帧 id；已存在返回 false（= 本次应跳过注入）</summary>
    private bool MarkClipApplied(long id)
    {
        lock (_appliedClipLock)
        {
            if (!_appliedClipIds.Add(id))
            {
                return false;
            }
            _appliedClipOrder.Enqueue(id);
            while (_appliedClipOrder.Count > AppliedClipCapacity)
            {
                _appliedClipIds.Remove(_appliedClipOrder.Dequeue());
            }
            return true;
        }
    }

    /// <summary>该帧是否已处理（推送与轮询两路并发查询，需加锁）</summary>
    private bool IsClipApplied(long id)
    {
        lock (_appliedClipLock)
        {
            return _appliedClipIds.Contains(id);
        }
    }

    /// <summary>撤销登记（文件投递失败/暂缓时交回轮询路径接手）</summary>
    private void UnmarkClipApplied(long id)
    {
        lock (_appliedClipLock)
        {
            _appliedClipIds.Remove(id);
        }
    }

    /// <summary>
    /// 当前生效的过时窗口（毫秒）。总开关关闭或秒数配成 0 时返回 0，
    /// 表示「永不过期」（等价于回滚到旧的补投行为）。
    /// </summary>
    private int StaleWindowMs =>
        _settings.DropStaleDeliveries ? Math.Max(0, _settings.StaleDeliveryWindowSeconds) * 1000 : 0;

    /// <summary>当前 UTC 毫秒时间戳（与手机端 Date.now() 同一量纲）。</summary>
    private static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    /// <summary>
    /// 过时投递闸门：判定 + 记账 + 日志。
    ///
    /// 返回 true 表示该帧已过期，调用方**必须只 ack / 登记，不得再注入或下载**。
    /// 判定规则集中在 <see cref="DeliveryFreshness"/>，本方法只负责副作用，
    /// 避免四处的调用点各写一套阈值（AGENTS §9 去重）。
    /// </summary>
    private bool DropIfStale(long stampMs, string kind, long id, string detail)
    {
        var window = StaleWindowMs;
        if (window <= 0)
        {
            return false; // 闸门关闭：保持旧行为
        }
        var now = NowMs();
        if (!DeliveryFreshness.IsStale(stampMs, now, window))
        {
            return false;
        }
        var age = DeliveryFreshness.AgeMs(stampMs, now);
        // 隐私约定不变：只记 id / 年龄 / 文件名数量，绝不记录文字内容
        Log($"[过时丢弃] id={id} age={age / 1000}s kind={kind} {detail}");
        NotifyStaleDropped();
        return true;
    }

    /// <summary>
    /// 「已丢弃过时消息」气泡：60 秒内最多一次，把这段时间累计的条数一次说清。
    /// 用 <see cref="UiNotify"/> 而非 <see cref="Notify"/>：中继推送路径跑在后台线程，
    /// 直接调托盘图标会抛跨线程异常。
    /// </summary>
    private void NotifyStaleDropped()
    {
        _staleDroppedCount++;
        var now = DateTime.UtcNow;
        if ((now - _staleNoticeAtUtc).TotalSeconds < 60)
        {
            return;
        }
        _staleNoticeAtUtc = now;
        var count = _staleDroppedCount;
        _staleDroppedCount = 0;
        UiNotify("已丢弃过时消息",
            $"{count} 条超过 {_settings.StaleDeliveryWindowSeconds} 秒的旧内容已作废，未补传");
    }

    /// <summary>
    /// 补偿重放失败：静默 + 指数退避（1,2,4,8,16,32 秒上限），成功一次即清零。
    /// 2026-11-26 实测：换网瞬间每 0.5 秒重试一次，日志被同一个错误刷屏几千行，
    /// 白白占 CPU 与磁盘。投递帧在手机端队列里不会丢，晚几秒重试完全没影响。
    /// </summary>
    private void NoteReplayFailure(Exception ex)
    {
        _replayFailures++;
        var delaySec = Math.Min(32, 1 << Math.Min(_replayFailures, 5));
        _replayNotBeforeUtc = DateTime.UtcNow.AddSeconds(delaySec);
        // 只在第 1 次与每 10 次时记日志，避免刷屏
        if (_replayFailures == 1 || _replayFailures % 10 == 0)
        {
            Log($"补偿重放失败（第 {_replayFailures} 次，{delaySec} 秒后重试）：{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// 实时同步的差分注入：把「手机当前完整文本」与「电脑已注入文本」比较，
    /// 只补发差异 —— 变短则连发退格删掉多出的字符，变长则键入新增部分。
    ///
    /// 为什么必须做差分：手机端每次推送的是输入框「完整内容」。
    /// 若每次都整段键入，电脑上会变成「你好你好你好」这样的重复堆叠；
    /// 做差分后才是真正的镜像效果（打字即出现、删字即消失）。
    /// </summary>
    private void ApplyRealtimeDiff(string text, string target)
    {
        if (text == _lastTypedText)
        {
            // 文本没变就不键入（幂等）。但必须留痕：否则「队列已空、屏幕无字」时
            // 完全看不出是走了这里（2026-11-28 排查时踩到）。
            Log($"[差分跳过] 文本未变 len={text.Length} target=[{target}]");
            return;
        }
        // 找出公共前缀长度：这部分电脑上已经有了，不需要动
        var prefix = 0;
        var maxPrefix = Math.Min(text.Length, _lastTypedText.Length);
        while (prefix < maxPrefix && text[prefix] == _lastTypedText[prefix])
        {
            prefix++;
        }
        // 需要删掉电脑上多出来的字符数（手机端变短或中间回改时产生）
        var toDelete = _lastTypedText.Length - prefix;
        var delOk = true;
        if (toDelete > 0)
        {
            delOk = TextInjector.PressBackspace(toDelete);
        }
        // 需要补键入的新增部分
        var toAppend = text.Substring(prefix);
        var typedOk = true;
        if (toAppend.Length > 0)
        {
            typedOk = TextInjector.TypeText(toAppend);
        }
        _lastTypedText = text;
        if (delOk && typedOk)
        {
            // 一键回输入框：实时同步差分成功后记忆目标窗口与光标位置
            InputReturnTarget.Record();
        }
        // 必须记录注入结果：SendInput 会「返回成功但目标应用静默忽略」
        //（典型：目标窗口以管理员权限运行被 UIPI 拦；或没有输入框获得焦点）。
        // 不记这个标志的话，「差分算对了但字没进去」完全看不出来（2026-11-28 踩到）。
        Log($"实时同步 差分 prefix={prefix} del={toDelete} add={toAppend.Length}"
            + $" delOk={delOk} typedOk={typedOk} target=[{target}]");
    }

    /// <summary>
    /// 拉取并执行手机触控板下发的鼠标指令。
    ///
    /// 只在触控板激活（_mouseActive）时才真正发请求：未激活时直接返回，
    /// 因此「每 tick 调一次」不会带来额外网络开销。
    /// 激活期间 _ticker 被切到 MousePollMs(30ms)，光标才能跟手；
    /// 手机端退出触控板后指令里 active=false，本方法随即恢复原轮询节奏。
    /// </summary>
    private async Task PollMouseAsync()
    {
        if (_exiting || _mousePolling)
        {
            return;
        }
        var phone = ResolvePhone();
        if (phone is null)
        {
            return;
        }
        // 说明：不能只在 _mouseActive 时才请求——那样「用户第一次打开触控板」
        // 时电脑根本不知道，永远进不了快轮询（真机踩过）。
        // 这里改为常态探测：未激活时用 30ms 间隔也仅在本方法内做一次轻量 GET，
        // 手机端无指令会立刻回 204，开销可忽略；一旦收到 active=true 就切快轮询。
        _mousePolling = true;
        try
        {
            // 同网带令牌轮询时始终下发本机当前房间号（rr），手机据此自动匹配电脑身份；
            // 配对密钥（rk）只在开启遥控时下发。密钥绝不写日志（2026-12-21 自动恢复）。
            var pairKey = _settings.RemoteControlEnabled ? _settings.RemoteControlKey : null;
            var cmd = await _phone.GetMouseCommandAsync(phone, default, pairKey, EnsureQrId());
            if (cmd is null)
            {
                return;
            }
            ExecuteMouseCommand(cmd);
        }
        catch
        {
            // 拉取失败静默：手机可能刚切后台，下个 tick 重试。
            // 兜底地址失败时验证（15 秒节流），ping 通则继续用，不通才丢弃。
            await VerifyLastKnownAsync(phone, "触控板轮询");
        }
        finally
        {
            _mousePolling = false;
        }
    }

    /// <summary>
    /// 执行一条触控板指令（LAN 轮询与跨网中继两条通道共用）：
    /// 位移优先执行（先把光标移到位再点击，避免「点在移动前的位置」），
    /// 随后处理点击，最后同步激活状态切换轮询节奏。
    /// </summary>
    private void ExecuteMouseCommand(RemoteMouse cmd)
    {
        if (cmd.Kind == MouseProtocol.KindRemote)
        {
            // 一键回输入框（2026-12-21）：独立 refocus 通道不要求电脑开启遥控配对，
            // 帧来自手机端队列、经带令牌的 /api/mouse/latest 拉取，与手机端 busy 语义一致。
            var isRefocus = cmd.Act == MouseProtocol.RemoteActRefocus;
            // 局域网直连帧（未经过中继验签）必须在这里补验签：电脑端需已开启遥控，且用配对密钥校验
            // 序号/时间窗/HMAC/防重放；未授权客户端伪造的 LAN remote 帧一律丢弃（2026-12-17）。
            if (!cmd.Verified && !isRefocus)
            {
                if (!_settings.RemoteControlEnabled)
                {
                    Log("[遥控] 电脑未开启遥控，丢弃局域网 remote 帧");
                    return;
                }
                if (!RemoteInput.VerifyLan(cmd, _settings.RemoteControlKey, out var reason))
                {
                    Log($"[遥控] 局域网 remote 帧验签失败，丢弃（{reason}）");
                    return;
                }
                // 局域网帧没有中继回执：收到已验签遥控帧即刷新「遥控页在线」时间，供菜单状态/断开通知使用
                _remoteLastSeenUtc = DateTime.UtcNow;
            }
            var actOk = RemoteInput.Execute(cmd);
            // FR-57：控制类动作（应用列表/切焦点）在局域网通道也必须进入与中继一致的处理器；
            // 且不能走输入注入，否则 RemoteInput.Execute 会以未知动作返回 false 且手机收不到结果帧。
            if (cmd.Act == MouseProtocol.RemoteActApps)
            {
                var payload = RemoteApps.BuildAppListJson();
                actOk = _relay?.SendRemoteReply(MouseProtocol.RemoteActAppsResult, "ok", payload) == true;
            }
            else if (cmd.Act == MouseProtocol.RemoteActFocus)
            {
                var focusResult = RemoteApps.FocusWindow(cmd.Key);
                actOk = _relay?.SendRemoteReply(MouseProtocol.RemoteActFocusResult, focusResult.Status, focusResult.Message) == true;
            }
            else if (cmd.Act == MouseProtocol.RemoteActRefocus)
            {
                // 一键回输入框：局域网通道同样切前台 + 移到记忆点单击，并回执 refocus_result
                var refocusResult = InputReturnTarget.ReturnToLast();
                var relayReplied = _relay?.SendRemoteReply(
                    MouseProtocol.RemoteActRefocusResult, refocusResult.Status, refocusResult.Message) == true;
                // 中继不在线时经局域网 HTTP 把状态回传给手机（/api/refocus/result）
                var refocusPhone = ResolvePhone();
                if (refocusPhone is not null)
                {
                    _ = _phone.PostRefocusResultAsync(refocusPhone, refocusResult.Status);
                }
                actOk = relayReplied || refocusPhone is not null;
                Log($"[回焦] 局域网通道 status={refocusResult.Status} detail={refocusResult.Message} relayReply={relayReplied}");
            }
            // 记录拖拽按下状态：中继断开/关闭开关时若仍按下，需要补发左键抬起
            if (cmd.Act == MouseProtocol.RemoteActDown)
            {
                _remoteDragDown = true;
            }
            else if (cmd.Act == MouseProtocol.RemoteActUp)
            {
                _remoteDragDown = false;
            }
            // 时延采样（PLAN 实测用）：只记离散动作，移动帧高频不刷屏；口径为手机发帧时间戳→托盘收到
            // 并准备注入，含双端时钟差；通道区分中继（已由中继验签）与局域网（本函数验签）。
            if (cmd.Act != MouseProtocol.RemoteActMove && cmd.Ts > 0)
            {
                var channelTag = cmd.Verified ? "中继" : "局域网";
                Log($"[遥控] 时延 act={cmd.Act} lagMs={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - cmd.Ts} 通道={channelTag}");
            }
            Log($"[遥控] act={cmd.Act} dx={cmd.Dx} dy={cmd.Dy} scroll={cmd.Scroll} key={cmd.Key} "
                + $"mods={cmd.Mods} len={(cmd.Text ?? string.Empty).Length} ok={actOk} active={cmd.Active} 通道={(cmd.Verified ? "中继" : "局域网")}");
            if (cmd.Active != _mouseActive)
            {
                SetMouseActive(cmd.Active);
            }
            return;
        }
        var channel = (_relay?.IsConnected == true && _discovery.Current is null) ? "中继" : "局域网";
        var moved = true;
        var clicked = true;
        if (cmd.Dx != 0 || cmd.Dy != 0)
        {
            moved = TextInjector.MoveMouse(cmd.Dx, cmd.Dy);
        }
        for (var i = 0; i < cmd.Clicks; i++)
        {
            clicked = TextInjector.LeftClick() && clicked;
        }
        // 记录注入结果：SendInput 返回 false 说明被系统拒绝（UIPI/权限/桌面隔离），
        // 返回 true 但光标不动则是 DPI 虚拟化或指针设置问题——两种情况处置完全不同。
        Log($"鼠标指令 kind={cmd.Kind} dx={cmd.Dx} dy={cmd.Dy} clicks={cmd.Clicks} active={cmd.Active} 通道={channel} MoveOk={moved} ClickOk={clicked} 光标={TextInjector.QueryCursorForLog()}" +
            (moved ? string.Empty : $" 错误={TextInjector.LastMouseError}"));
        // 同步激活状态：手机端退出触控板时这里收到 false，恢复轮询节奏
        if (cmd.Active != _mouseActive)
        {
            SetMouseActive(cmd.Active);
        }
    }

    /// <summary>切换触控板激活状态并调整轮询节奏（30ms ↔ 原设置）</summary>
    private void SetMouseActive(bool active)
    {
        _mouseActive = active;
        _ticker.Interval = active
            ? MousePollMs
            : (_settings.RealtimeSync ? RealtimePollMs : NormalPollMs);
        Log($"触控板 -> {(active ? "激活" : "退出")} 轮询={_ticker.Interval}ms");
    }

    private void ToggleAutoClip()
    {
        _settings.AutoReceiveClip = !_settings.AutoReceiveClip;
        _autoClipItem.Checked = _settings.AutoReceiveClip;
        _settings.Save();
    }

    /// <summary>当前遥控状态码：未开启=off，已开启但无密钥=unpaired，可遥控=ok</summary>
    private string CurrentRemoteState()
    {
        if (!_settings.RemoteControlEnabled)
        {
            return MouseProtocol.RemoteStateOff;
        }
        return string.IsNullOrEmpty(_settings.RemoteControlKey)
            ? MouseProtocol.RemoteStateUnpaired
            : MouseProtocol.RemoteStateOk;
    }

    /// <summary>
    /// 切换「实时同步输入（边打边传）」。
    /// 打开后：手机端打字停顿约 300ms 自动推送；电脑端轮询提速到 500ms，
    /// 并对内容做差分注入（新增补键入、删除补退格），实现真正的镜像。
    /// 关闭后恢复 2 秒轮询与「点发送才传」的常规模式。
    /// </summary>
    private void ToggleRealtimeSync()
    {
        _settings.RealtimeSync = !_settings.RealtimeSync;
        _realtimeItem.Checked = _settings.RealtimeSync;
        _settings.Save();
        // 立即生效，不必重启：定时器间隔按开关切换
        _ticker.Interval = _settings.RealtimeSync ? RealtimePollMs : NormalPollMs;
        // 切换模式时清空差分基线：避免上一次会话的残留内容与新文本算错差分
        _lastTypedText = string.Empty;
        Notify(_settings.RealtimeSync ? "已开启实时同步输入" : "已关闭实时同步输入",
            _settings.RealtimeSync ? "手机打字会实时出现在电脑当前输入框" : "恢复为点「发送」才传");
        Log($"实时同步输入 -> {_settings.RealtimeSync} 轮询={_ticker.Interval}ms");
    }

    /// <summary>
    /// 切换「允许手机遥控这台电脑」（2026-12-16 P0，默认关闭）。
    /// 开启：生成 64 位 hex 配对密钥并立即快轮询一次，让同网手机尽快经 rk 参数拿到密钥；
    /// 关闭：清空密钥，遥控页帧一律拒绝；旧触控板中继通道恢复历史行为（房间号即凭据）。
    /// </summary>
    private void ToggleRemoteControl()
    {
        var wasConnected = IsRemoteConnected();
        _settings.RemoteControlEnabled = !_settings.RemoteControlEnabled;
        _settings.RemoteControlKey = _settings.RemoteControlEnabled
            ? Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant()
            : string.Empty;
        _settings.Save();
        if (_relay is not null)
        {
            _relay.RequireAuthForLegacy = _settings.RemoteControlEnabled;
        }
        _remoteItem.Checked = _settings.RemoteControlEnabled;
        // FR-59（2026-12-25）：网页会话与手机遥控共用开关；关闭立即暂停网页会话并定向通知 off。
        _webRemote?.OnRemoteEnabledChanged(_settings.RemoteControlEnabled);
        // 立刻推一帧状态，已打开遥控页的手机会在下一个心跳周期前看到开关变化
        _relay?.SendRemoteState(CurrentRemoteState(),
            _settings.RemoteControlEnabled ? Environment.MachineName : string.Empty);
        if (_settings.RemoteControlEnabled)
        {
            _remoteLastSeenUtc = DateTime.MinValue;
            Notify("已允许手机遥控这台电脑", "手机打开「遥控电脑」即可使用；跨网前需先在同一 Wi-Fi 下配对一次");
            Log("[遥控] 已开启 遥控页=允许 配对密钥=已生成");
            _ = PollMouseAsync();
        }
        else
        {
            _remoteLastSeenUtc = DateTime.MinValue;
            ReleaseRemoteDrag();
            RefreshRemoteMenu();
            if (wasConnected)
            {
                NotifyRemoteDisconnected();
            }
            else
            {
                Notify("已关闭手机的遥控权限", "来自中继的遥控与触控板指令都会被拒绝");
            }
            Log("[遥控] 已关闭");
        }
    }

    /// <summary>
    /// FR-59 第二批（2026-12-25）：打开「手机网页遥控」二维码配对弹窗（非模态，重复点菜单只激活）。
    /// 每次新建窗口取一枚新码；关窗立即作废未使用 pending，已建立网页会话不受影响。
    /// </summary>
    private void ShowWebRemotePairing()
    {
        if (_exiting)
        {
            return;
        }
        var service = _webRemote;
        if (service is null)
        {
            Notify("手机网页遥控暂不可用", "中继尚未就绪，请稍后再试");
            return;
        }
        if (_webRemoteForm is { IsDisposed: false } existing)
        {
            if (!existing.Visible)
            {
                existing.Show();
            }
            existing.Activate();
            return;
        }
        WebPairingForm form;
        try
        {
            form = new WebPairingForm(() => service.RefreshPairing(), SiteBase, service.Room);
        }
        catch (Exception ex)
        {
            // 不把可能含内部细节的异常写进气泡；窗口创建/二维码生成失败给出可重试提示。
            Log($"[网页遥控] 打开配对弹窗失败：{ex.GetType().Name}");
            Notify("打开手机网页遥控失败", "请稍后重试");
            return;
        }
        _webRemoteForm = form;
        form.FormClosed += (_, _) =>
        {
            try
            {
                if (ReferenceEquals(_webRemote, service))
                {
                    service.InvalidatePairing();
                }
            }
            catch
            {
                // 退出路径下失效清理失败不阻断关闭
            }
            if (ReferenceEquals(_webRemoteForm, form))
            {
                _webRemoteForm = null;
            }
        };
        form.Show();
        form.Activate();
    }

    /// <summary>
    /// FR-59（2026-12-25）：把已验签且过白名单的网页动作封送到 UI 线程，用既有注入 API 真实执行。
    /// 只支持 text / key；返回值严格取注入 API 的真实结果，不伪造成功，不自动重试。
    /// </summary>
    private void ExecuteWebRemoteCommand(string act, string text, string key, string mods, Action<bool> done)
    {
        var replied = 0;
        void Reply(bool ok)
        {
            if (Interlocked.Exchange(ref replied, 1) != 0)
            {
                return;
            }
            try
            {
                done(ok);
            }
            catch
            {
                // 回执发送失败不影响托盘
            }
        }
        if (_exiting)
        {
            Reply(false);
            return;
        }
        try
        {
            RunOnUi(() =>
            {
                var ok = false;
                try
                {
                    // 验签到执行之间开关可能被关闭：执行前再查一次，关闭即零注入。
                    if (!_exiting && _settings.RemoteControlEnabled)
                    {
                        if (string.Equals(act, WebRemoteService.ActText, StringComparison.Ordinal))
                        {
                            ok = TextInjector.TypeText(text);
                        }
                        else if (string.Equals(act, WebRemoteService.ActKey, StringComparison.Ordinal))
                        {
                            ok = TextInjector.PressRemoteKey(key, mods);
                        }
                    }
                }
                catch
                {
                    ok = false;
                }
                Reply(ok);
            });
        }
        catch
        {
            Reply(false);
        }
    }

    /// <summary>当前是否已连接手机遥控页（开关开启且 5 秒内收到过已验签心跳）</summary>
    private bool IsRemoteConnected()
        => _settings.RemoteControlEnabled && (DateTime.UtcNow - _remoteLastSeenUtc).TotalSeconds <= 5;

    /// <summary>断开或关闭遥控时释放挂起的左键，避免拖拽中途断连导致电脑端左键卡死</summary>
    private void ReleaseRemoteDrag()
    {
        if (!_remoteDragDown)
        {
            return;
        }
        _remoteDragDown = false;
        var ok = TextInjector.LeftUp();
        Log($"[遥控] 断开时释放挂起的左键 ok={ok}");
    }

    /// <summary>UI 线程：刷新顶部「手机遥控：已连接」状态行与「断开手机遥控」项，并在连接/断开时弹气泡（60 秒节流）</summary>
    private void RefreshRemoteMenu()
    {
        var connected = IsRemoteConnected();
        if (_remoteMenuShown == connected)
        {
            return;
        }
        _remoteMenuShown = connected;
        _remoteConnItem.Visible = connected;
        _remoteDisconnectItem.Visible = connected;
        if (connected)
        {
            Log("[遥控] 手机遥控页已连接");
            if ((DateTime.UtcNow - _lastRemoteConnectNoticeUtc).TotalSeconds >= 60)
            {
                _lastRemoteConnectNoticeUtc = DateTime.UtcNow;
                Notify("手机已连接遥控", "手机正在遥控这台电脑；可在手机或托盘随时断开。");
            }
        }
        else
        {
            ReleaseRemoteDrag();
            Log("[遥控] 手机遥控页已断开");
            NotifyRemoteDisconnected();
        }
    }

    /// <summary>UI 线程：手机遥控断开气泡，60 秒内只提示一次</summary>
    private void NotifyRemoteDisconnected()
    {
        if ((DateTime.UtcNow - _lastRemoteDisconnectNoticeUtc).TotalSeconds < 60)
        {
            return;
        }
        _lastRemoteDisconnectNoticeUtc = DateTime.UtcNow;
        Notify("手机遥控已断开", "电脑端已停止接受遥控指令。");
    }


    /// <summary>
    /// 切换「云端文件到达时自动打开取件页」（2026-12-01，默认开）。
    /// 关闭后仍可从菜单手动「打开云端取件页」，只是不再自动弹浏览器抢焦点。
    /// </summary>
    private void ToggleAutoOpenCloud()    {
        _settings.AutoOpenCloudPage = !_settings.AutoOpenCloudPage;
        _autoOpenCloudItem.Checked = _settings.AutoOpenCloudPage;
        _settings.Save();
        Notify(_settings.AutoOpenCloudPage ? "已开启「云端文件到达自动打开取件页」" : "已关闭自动打开取件页",
            _settings.AutoOpenCloudPage
                ? "手机上传到云端后会自动在浏览器打开取件页"
                : "手机上传后只会弹提示，需要时手动打开");
        Log($"云端自动打开取件页 -> {_settings.AutoOpenCloudPage}");
    }

    // ===== 语音输入（2026-12-07 定稿：单进程内嵌）=====
    //
    // 用户要求「一个托盘图标、一个程序」，因此语音回到本进程内实现。
    // 前提：必须以**非打包（绿色单文件）**方式运行 —— 实测 MSIX 打包进程里
    // 麦克风被拒（E_ACCESSDENIED）、全局钩子回调被静默丢弃，
    // 详见 docs\开发说明书.md §5.5 与 §6。打包形态下本菜单会明确提示不可用。

    /// <summary>语音输入总开关：装/卸钩子、热键与识别链路。</summary>
    private void ToggleVoiceInput()
    {
        if (_dictation is not null)
        {
            StopVoiceInput();
            _settings.VoiceInputEnabled = false;
            _settings.Save();
            _voiceItem.Checked = false;
            Notify("语音输入已关闭", "鼠标中键恢复原来的功能");
            return;
        }

        _settings.VoiceInputEnabled = true;
        _settings.Save();
        _voiceItem.Checked = StartVoiceInput();
    }

    /// <summary>
    /// 装配并启动语音链路。返回是否成功。
    /// 失败原因一律落日志 + 气泡，绝不静默。
    /// </summary>
    private bool StartVoiceInput()
    {
        try
        {
            StopVoiceInput(); // 幂等

            // 打包形态下麦克风与全局钩子都不可用，直接告知，避免用户以为坏了
            if (IsPackagedRun())
            {
                Notify("语音输入无法在安装版中使用",
                    "安装版受系统限制拿不到麦克风与鼠标钩子。请改用绿色版 PengchuanTray.exe");
                Log("语音输入：检测到打包形态运行，拒绝启动（麦克风/钩子会被系统拒绝）");
                return false;
            }

            var modelRoot = _settings.ResolveVoiceModelDir();
            _modelStore = new VoiceInput.Infrastructure.ModelStore(modelRoot, _settings.VoiceModelBaseUrl, Log);

            var recognizer = new VoiceInput.Infrastructure.SherpaRecognizer(
                Path.Combine(_modelStore.ModelDirectory, "model.int8.onnx"),
                Path.Combine(_modelStore.ModelDirectory, "tokens.txt"),
                Math.Clamp(Environment.ProcessorCount - 1, 2, 8));
            recognizer.SetLanguage(_settings.VoiceLanguage);

            VoiceInput.Domain.ITextSink sink = new VoiceInput.Infrastructure.TextInjectorSink
            {
                SendKeyKind = _settings.VoiceSendKey,
            };
            // 批注会话期间把转写写进当前标记说明（会话外原样交回注入器，行为不变）
            if (_annotation is not null)
            {
                sink = new ScreenAnnotation.Infrastructure.RoutingTextSink(sink, _annotation);
            }

            _indicator = new VoiceInput.Infrastructure.VoiceIndicator(Log);

            var controller = new VoiceInput.Application.DictationController(
                new VoiceInput.Infrastructure.WasapiAudioSource(),
                new VoiceInput.Infrastructure.SileroVadGate(_modelStore.VadModelPath),
                recognizer, sink, Log)
            {
                ToggleMode = _settings.VoiceTriggerMode == AppSettings.VoiceModeToggle,
                AddTrailingSpace = _settings.VoiceAddTrailingSpace,
                MaxSeconds = _settings.VoiceMaxSeconds,
                SendArmWindowMs = _settings.VoiceSendArmWindowMs,
            };
            controller.StateChanged += OnVoiceStateChanged;
            controller.Completed += OnDictationCompleted;
            _dictation = controller;

            // 鼠标：中键长按说话 + 双击左键发送
            var gesture = new VoiceInput.Infrastructure.LowLevelMouseGestureSource(
                controller.OnGesture, Log)
            {
                HoldThresholdMs = _settings.VoiceHoldThresholdMs,
                ToggleMode = _settings.VoiceTriggerMode == AppSettings.VoiceModeToggle,
                TakeOverMiddleClick = _settings.VoiceTakeOverMiddleClick,
                IsSendArmed = () => _settings.VoiceSendOnDoubleClick && controller.IsSendArmed(),
            };
            gesture.Install();
            _gesture = gesture;

            // 键盘兜底：中键被别的程序（如 Scribe）抢走时仍能用
            if (_settings.HasFallbackKey && TryParseKey(_settings.VoiceFallbackKey, out var talkVk))
            {
                var talk = new VoiceInput.Infrastructure.HotkeyTrigger(
                    talkVk, controller.OnGesture, Log)
                {
                    HoldThresholdMs = _settings.VoiceHoldThresholdMs,
                    ToggleMode = _settings.VoiceTriggerMode == AppSettings.VoiceModeToggle,
                };
                talk.Install();
                _talkHotkey = talk;
            }
            if (!string.IsNullOrWhiteSpace(_settings.VoiceSendHotkey)
                && TryParseKey(_settings.VoiceSendHotkey, out var sendVk))
            {
                var send = new VoiceInput.Infrastructure.HotkeyTrigger(
                    sendVk, _ => controller.SendKeyExplicitly(), Log) { ToggleMode = true };
                send.Install();
                _sendHotkey = send;
            }

            Log($"语音输入已启动：鼠标钩子={gesture.IsInstalled} 说话键={_settings.VoiceFallbackKey} "
                + $"发送键={_settings.VoiceSendHotkey} 模式={_settings.VoiceTriggerMode} "
                + $"双击发送窗口={_settings.VoiceSendArmWindowMs}ms "
                + $"模型={( _modelStore.IsReady ? "就绪" : "缺失")} 目录={_modelStore.ModelDirectory}");

            if (!_modelStore.IsReady)
            {
                Notify("语音模型缺失",
                    $"缺少 {string.Join('、', _modelStore.MissingFiles)}，请放到 {_modelStore.ModelDirectory}");
            }
            if (Process.GetProcessesByName("Scribe").Length > 0)
            {
                Log("检测到 Scribe：它也会抢鼠标中键，建议改用说话键");
            }
            return true;
        }
        catch (Exception ex)
        {
            Log($"语音输入启动失败：{ex.GetType().Name}: {ex.Message}");
            Notify("语音输入启动失败", ex.Message);
            StopVoiceInput();
            return false;
        }
    }

    /// <summary>拆除语音链路：先摘钩子再释放模型（顺序关键，回调不能打到已释放对象）。</summary>
    private void StopVoiceInput()
    {
        var talk = _talkHotkey;
        _talkHotkey = null;
        try { talk?.Dispose(); } catch { /* 退出路径忽略 */ }

        var send = _sendHotkey;
        _sendHotkey = null;
        try { send?.Dispose(); } catch { /* 同上 */ }

        var gesture = _gesture;
        _gesture = null;
        try { gesture?.Dispose(); } catch { /* 同上 */ }

        var indicator = _indicator;
        _indicator = null;
        try { indicator?.Dispose(); } catch { /* 同上 */ }

        var controller = _dictation;
        _dictation = null;
        if (controller is not null)
        {
            controller.StateChanged -= OnVoiceStateChanged;
            controller.Completed -= OnDictationCompleted;
            try { controller.Dispose(); } catch { /* 同上 */ }
        }
    }

    /// <summary>状态变化 → 指示器。这是用户能看见「正在听」的唯一反馈，必须有。</summary>
    private void OnVoiceStateChanged(VoiceInput.Domain.DictationState state)
    {
        // 批注覆盖层自己显示「正在听 / 识别中」；会话内不再弹全局指示器，避免两层提示打架
        _annotation?.NotifyVoiceState(state);
        if (_annotation?.IsNoteSessionActive == true)
        {
            return;
        }
        switch (state)
        {
            case VoiceInput.Domain.DictationState.Recording:
                _indicator?.ShowListening();
                break;
            case VoiceInput.Domain.DictationState.Decoding:
                _indicator?.ShowDecoding();
                break;
            case VoiceInput.Domain.DictationState.Idle:
                // Idle 由 Completed 决定显示什么，这里不急着隐藏
                break;
        }
    }

    /// <summary>识别结果：成功显示「已输入」并自动消失；失败显示原因并兜底剪贴板。</summary>
    private void OnDictationCompleted(VoiceInput.Application.DictationOutcome outcome)
    {
        // 批注会话内：交给覆盖层处理（写入当前标记说明 / 提示没识别出内容），不走全局指示器与剪贴板兜底
        if (_annotation?.IsNoteSessionActive == true)
        {
            _annotation.NotifyVoiceOutcome(outcome.Ok);
            return;
        }
        if (outcome.Ok)
        {
            _indicator?.ShowResult(true, "已输入");
            return;
        }
        if (!string.IsNullOrEmpty(outcome.Text))
        {
            try { Clipboard.SetDataObject(outcome.Text, true); } catch { /* 剪贴板被占用 */ }
        }
        _indicator?.ShowResult(false, string.IsNullOrEmpty(outcome.Reason) ? "没识别出内容" : outcome.Reason, 2200);
    }

    // ───────────────────────────── 屏幕批注（FR-61） ─────────────────────────────

    /// <summary>装配屏幕批注控制器（FR-61；只建一次，内部线程与全局热键由控制器自己管理）。</summary>
    private void StartScreenAnnotation()
    {
        try
        {
            StopScreenAnnotation();
            _annotation = new ScreenAnnotation.Application.ScreenAnnotationController(
                _settings,
                Log,
                (title, text) => Notify(title, text),
                () => _dictation is not null && (_modelStore?.IsReady ?? false),
                StopAnnotationVoice,
                gesture => _dictation?.OnGestureOrdered(gesture),
                RequestVoiceModelDownload,
                OnAnnotationSavedNotify,
                RunOnUiSync);
            Log($"屏幕批注已启动：热键={_settings.ScreenAnnotationHotkey} 保存目录={_settings.ResolvedScreenAnnotationDir} "
                + $"自动清理天数={_settings.ScreenAnnotationAutoCleanDays} 语音写说明={_settings.ScreenAnnotationVoiceNoteEnabled}");
        }
        catch (Exception ex)
        {
            Log($"屏幕批注启动失败：{ex.GetType().Name}: {ex.Message}");
            Notify("屏幕批注不可用", ex.Message);
        }
    }

    /// <summary>释放屏幕批注控制器（幂等；热键与独立 STA 线程由控制器自己收尾）。</summary>
    private void StopScreenAnnotation()
    {
        var controller = _annotation;
        _annotation = null;
        try { controller?.Dispose(); } catch (Exception ex) { Log($"屏幕批注释放异常：{ex.GetType().Name}: {ex.Message}"); }
        var materials = _materialsForm;
        _materialsForm = null;
        try { materials?.Close(); materials?.Dispose(); } catch { /* 退出路径忽略 */ }
        var tray = _materialsTray;
        _materialsTray = null;
        try { tray?.Close(); tray?.Dispose(); } catch { /* 退出路径忽略 */ }
        var settings = _settingsForm;
        _settingsForm = null;
        try { settings?.Close(); settings?.Dispose(); } catch { /* 同上 */ }
    }

    /// <summary>批注会话收尾时清理未完成的说话：录音中就丢弃，其余情况按正常松手处理。</summary>
    private void StopAnnotationVoice()
    {
        var dictation = _dictation;
        if (dictation is null)
        {
            return;
        }
        if (dictation.State == VoiceInput.Domain.DictationState.Recording)
        {
            dictation.CancelRecording();
            return;
        }
        dictation.OnGesture(new VoiceInput.Domain.VoiceGesture(VoiceInput.Domain.VoiceGestureKind.MiddlePressEnd, TimeSpan.Zero));
    }

    /// <summary>打开「批注素材」浮动托盘（收起 260×48 / 展开 320×360）；「+」与「预览」再打开列表窗。</summary>
    private void ShowAnnotationMaterials(bool autoShow = false)
    {
        try
        {
            if (_materialsTray is null || _materialsTray.IsDisposed)
            {
                var store = new ScreenAnnotation.Infrastructure.AnnotationStore(_settings);
                var shareService = new AnnotationShare.AnnotationShareService(
                    store,
                    ResolvePhone,
                    () => _discovery.ProbeHttpAsync(),
                    _phone,
                    _settings.ApiBaseUrl,
                    Log,
                    UiNotify);
                _annotationShare = shareService;
                var trayForm = new ScreenAnnotation.Infrastructure.AnnotationMaterialsTrayForm(
                    store,
                    doc => ShowAnnotationMaterialsList(doc, store),
                    (title, text) => Notify(title, text),
                    Log,
                    RefreshAnnotationMaterialsViews,
                    doc => shareService.SendToPhone(doc),
                    doc => shareService.UploadToCloud(doc),
                    () => ResolvePhone() is not null);
                trayForm.FormClosed += (_, _) =>
                {
                    if (!_suppressMaterialsTrayCloseFlag && ReferenceEquals(_materialsTray, trayForm))
                    {
                        _annotationMaterialsClosedByUser = true;
                    }
                };
                _materialsTray = trayForm;
            }
            _materialsTray.ShowTray(autoShow, autoShow);
            Log("屏幕批注: 已显示批注素材托盘");
        }
        catch (Exception ex)
        {
            Log($"打开批注素材托盘失败：{ex.GetType().Name}: {ex.Message}");
            Notify("屏幕批注", "打开批注素材失败");
        }
    }

    /// <summary>托盘菜单/设置/气泡共用的热键文案源（全屏截图项）。</summary>
    private string AnnotationFullItemText() =>
        string.IsNullOrWhiteSpace(_settings.ScreenAnnotationHotkey)
            ? "屏幕批注：全屏截图"
            : $"屏幕批注：全屏截图（{_settings.ScreenAnnotationHotkey}）";

    /// <summary>覆盖层下载胶囊请求：切回托盘 UI 线程，与菜单「语音输入：下载模型」共用 DownloadVoiceModel。</summary>
    private void RequestVoiceModelDownload()
    {
        try
        {
            var ctx = _uiContext;
            if (ctx is null)
            {
                DownloadVoiceModel();
                return;
            }
            ctx.Post(_ => DownloadVoiceModel(), null);
        }
        catch (Exception ex)
        {
            Log($"请求下载语音模型失败：{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>批注保存成功通知（批注线程调用）：切回托盘 UI 线程，弹可点击气泡并自动显示素材浮窗。</summary>
    private void OnAnnotationSavedNotify(string title, string text)
    {
        var ctx = _uiContext;
        if (ctx is null)
        {
            HandleAnnotationSaved(title, text);
            return;
        }
        ctx.Post(_ => HandleAnnotationSaved(title, text), null);
    }

    /// <summary>托盘 UI 线程：保存气泡点击可打开素材浮窗；保存后自动弹一次（用户关闭后本次不再自动弹）。</summary>
    private void HandleAnnotationSaved(string title, string text)
    {
        Notify(title, text);
        _balloonAnnotationMaterials = true;
        if (!_annotationMaterialsClosedByUser)
        {
            ShowAnnotationMaterials(true);
        }
    }

    /// <summary>打开「批注素材」列表窗（左侧列表 + 右侧预览 + 复制/打包/删除/拖出）；doc 非空时选中该条。</summary>
    private void ShowAnnotationMaterialsList(
        ScreenAnnotation.Domain.AnnotationDocument? doc,
        ScreenAnnotation.Infrastructure.AnnotationStore store)
    {
        try
        {
            if (_materialsForm is null || _materialsForm.IsDisposed)
            {
                _materialsForm = new ScreenAnnotation.Infrastructure.AnnotationMaterialsForm(
                    store,
                    dir => OpenFolder(dir),
                    () =>
                    {
                        store.Clear();
                        RefreshAnnotationMaterialsViews();
                    },
                    (title, text) => Notify(title, text),
                    RefreshAnnotationMaterialsViews,
                    Log);
            }
            _materialsForm.RefreshList(doc?.Id);
            _materialsForm.Show();
            _materialsForm.Activate();
        }
        catch (Exception ex)
        {
            Log($"打开批注素材列表失败：{ex.GetType().Name}: {ex.Message}");
            Notify("屏幕批注", "打开批注素材失败");
        }
    }

    /// <summary>素材删除/清空后，刷新已打开的列表窗与浮动托盘。</summary>
    private void RefreshAnnotationMaterialsViews()
    {
        try
        {
            if (_materialsForm is not null && !_materialsForm.IsDisposed)
            {
                _materialsForm.RefreshList();
            }
            if (_materialsTray is not null && !_materialsTray.IsDisposed)
            {
                _materialsTray.RefreshDocs();
            }
        }
        catch (Exception ex)
        {
            Log($"刷新批注素材视图异常：{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>打开「屏幕批注设置」窗口（热键 / 保存位置 / 自动清理 / 语音写说明）。</summary>
    private void ShowAnnotationSettings()
    {
        try
        {
            if (_settingsForm is null || _settingsForm.IsDisposed)
            {
                _settingsForm = new ScreenAnnotation.Infrastructure.AnnotationSettingsForm(
                    _settings,
                    OnAnnotationSettingsSaved,
                    dir => OpenFolder(dir),
                    () => ShowAnnotationMaterials());
            }
            _settingsForm.Show();
            _settingsForm.Activate();
        }
        catch (Exception ex)
        {
            Log($"打开批注设置失败：{ex.GetType().Name}: {ex.Message}");
            Notify("屏幕批注", "打开批注设置失败");
        }
    }

    /// <summary>批注设置保存后：刷新热键注册与托盘菜单文案。</summary>
    private void OnAnnotationSettingsSaved()
    {
        _annotation?.RefreshHotkey();
        _annoFullItem.Text = AnnotationFullItemText();
        // 保存目录可能变化：关掉旧的素材窗/托盘，下次打开按新目录重建
        var materials = _materialsForm;
        _materialsForm = null;
        try { materials?.Close(); materials?.Dispose(); } catch { /* 忽略 */ }
        var tray = _materialsTray;
        _materialsTray = null;
        _suppressMaterialsTrayCloseFlag = true;
        try { tray?.Close(); tray?.Dispose(); } catch { /* 忽略 */ }
        finally { _suppressMaterialsTrayCloseFlag = false; }
        Log($"屏幕批注设置已保存：热键={_settings.ScreenAnnotationHotkey} 保存目录={_settings.ResolvedScreenAnnotationDir} "
            + $"自动清理天数={_settings.ScreenAnnotationAutoCleanDays} 语音写说明={_settings.ScreenAnnotationVoiceNoteEnabled}");
    }

    /// <summary>当前是否以 MSIX 打包形态运行（该形态下语音不可用）。</summary>
    private static bool IsPackagedRun()
    {
        try
        {
            var length = 0;
            return GetCurrentPackageFullName(ref length, null) != 15700;
        }
        catch
        {
            return false;
        }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int GetCurrentPackageFullName(ref int packageFullNameLength, System.Text.StringBuilder? name);

    /// <summary>切换触发模式：按住说话 / 按一下开始结束（立即生效，无需重启）。</summary>
    private void ToggleVoiceMode()
    {
        var toggle = _settings.VoiceTriggerMode != AppSettings.VoiceModeToggle;
        _settings.VoiceTriggerMode = toggle ? AppSettings.VoiceModeToggle : AppSettings.VoiceModeHold;
        _settings.Save();
        _voiceModeItem.Checked = toggle;

        if (_dictation is not null) { _dictation.ToggleMode = toggle; }
        if (_gesture is not null) { _gesture.ToggleMode = toggle; }
        if (_talkHotkey is not null) { _talkHotkey.ToggleMode = toggle; }

        Notify(toggle ? "已改为「按一下开始/结束」" : "已改为「按住说话」",
            toggle ? "按一下中键开始，再按一下结束" : "长按中键说话，松开出字");
        Log($"语音触发模式 -> {_settings.VoiceTriggerMode}");
    }

    /// <summary>把配置里的键名（"F8" / "ScrollLock"）转成虚拟键码。</summary>
    private static bool TryParseKey(string name, out int virtualKey)
    {
        virtualKey = 0;
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }
        if (Enum.TryParse<Keys>(name.Trim(), ignoreCase: true, out var keys))
        {
            virtualKey = (int)keys;
            return virtualKey != 0;
        }
        return int.TryParse(name.Trim(), out virtualKey) && virtualKey is > 0 and < 256;
    }

    /// <summary>菜单打开时同步语音项的勾选状态（开关/模式）。</summary>
    private void RefreshVoiceMenuState()
    {
        try
        {
            _voiceItem.Checked = _dictation is not null;
            _voiceModeItem.Checked = _settings.VoiceTriggerMode == AppSettings.VoiceModeToggle;

            // 下载项：已就绪时改成「模型已就绪」并保持可点（点了会打开目录）；
            // 下载中不改文字，否则会把进度覆盖掉
            if (!_voiceModelDownloading)
            {
                var store = _modelStore;
                var ready = store?.IsReady == true;
                _voiceDownloadItem.Text = ready ? "语音输入：模型已就绪" : "语音输入：下载模型";
            }
        }
        catch
        {
            // 刷新失败不影响菜单可用
        }
    }

    /// <summary>语音输入诊断：把「到底卡在哪一环」直接摆给用户看。</summary>
    private void ShowVoiceDiagnostics()
    {
        var lines = new List<string>();
        lines.Add($"运行形态：{(IsPackagedRun() ? "MSIX 安装版（语音不可用）" : "绿色版（语音可用）")}");
        lines.Add($"语音状态：{(_dictation is null ? "未开启" : "已开启")}");
        lines.Add($"触发模式：{_settings.VoiceTriggerMode}（阈值 {_settings.VoiceHoldThresholdMs}ms）");
        lines.Add($"说话热键：{_settings.VoiceFallbackKey}    发送热键：{_settings.VoiceSendHotkey}");

        if (_gesture is not null)
        {
            var (buttons, middle, injected, _) = _gesture.Diagnostics;
            lines.Add($"鼠标钩子：{(_gesture.IsInstalled ? "已安装" : "未安装")}");
            lines.Add($"收到按钮事件：{buttons}（中键 {middle}，注入通道 {injected}）");
            if (buttons == 0)
            {
                lines.Add("⚠ 一个事件都没收到：中键可能被其他程序（如 Scribe）抢先吞掉，请改用热键");
            }
        }
        else
        {
            lines.Add("鼠标钩子：未安装");
        }

        lines.Add($"模型：{(_modelStore?.IsReady == true ? "就绪" : "未就绪")}");
        if (_modelStore is not null)
        {
            lines.Add($"目录：{_modelStore.ModelDirectory}");
        }
        var scribe = Process.GetProcessesByName("Scribe").Length > 0;
        lines.Add($"Scribe 运行中：{(scribe ? "是（会抢鼠标中键）" : "否")}");

        var text = string.Join(Environment.NewLine, lines);
        Log("[语音诊断] " + text.Replace(Environment.NewLine, " | "));
        MessageBox.Show(text, "语音输入诊断", MessageBoxButtons.OK,
            scribe || _dictation is null ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
    }

    /// <summary>
    /// 一键下载语音模型（2026-12-07 新增）。
    ///
    /// 这是「首次使用」的唯一门槛：模型 155 MB（解压后 228 MB）不在安装包里，
    /// 以前只能靠用户自己找地址下载，等于功能不可用。现在菜单点一下就完成
    /// 下载 + 解压 + 校验，进度直接显示在菜单项文字上。
    ///
    /// 走并行分段下载（见 ModelStore.DownloadAsync）：GitHub 对单连接限速很低，
    /// 单流要几十分钟，8 段并行实测 51 秒。
    /// </summary>
    private async void DownloadVoiceModel()
    {
        if (_voiceModelDownloading)
        {
            Notify("模型正在下载中", "请稍候，进度显示在菜单项上");
            return;
        }

        var store = _modelStore ??= new VoiceInput.Infrastructure.ModelStore(
            _settings.ResolveVoiceModelDir(), Log);

        if (store.IsReady)
        {
            // 覆盖层可能刚点过「下载模型」：同步为成功态，避免停留在「下载中 0%」
            _annotation?.NotifyVoiceDownloadCompleted(true);
            Notify("语音模型已就绪", store.ModelDirectory);
            OpenVoiceFolder();
            return;
        }

        _voiceModelDownloading = true;
        _voiceDownloadItem.Enabled = false;
        _annotation?.NotifyVoiceDownloadStarted();
        var missing = string.Join('、', store.MissingFiles);
        Notify("开始下载语音模型",
            $"缺失 {missing}；约 155 MB，下载完成后自动解压，请保持网络畅通");
        Log($"语音模型下载开始：目标={store.ModelDirectory} 缺失=[{missing}]");

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var downloadOk = false;
        try
        {
            var lastPercent = -1;
            // Progress 在 UI 线程创建，回调会自动回到 UI 线程，可直接改菜单文字
            var progress = new Progress<double>(p =>
            {
                var percent = (int)Math.Round(p * 100);
                if (percent == lastPercent)
                {
                    return;
                }
                lastPercent = percent;
                _voiceDownloadItem.Text = $"语音输入：下载模型 {percent}%";
                // 进度双通道：覆盖层引导条与托盘菜单项文字实时一致
                _annotation?.NotifyVoiceDownloadProgress(percent);
            });

            var ok = await Task.Run(() => store.EnsureAsync(progress, CancellationToken.None));
            downloadOk = ok;
            sw.Stop();

            if (ok)
            {
                Notify("语音模型下载完成", "现在可以长按中键说话了");
                Log($"语音模型下载完成，耗时 {sw.Elapsed.TotalSeconds:F0}s，目录={store.ModelDirectory}");
            }
            else
            {
                Notify("语音模型下载失败", "请检查网络后重试；也可手动下载后放进模型目录");
                Log($"语音模型下载失败（EnsureAsync 返回 false），耗时 {sw.Elapsed.TotalSeconds:F0}s");
            }
        }
        catch (Exception ex)
        {
            sw.Stop();
            Notify("语音模型下载失败", ex.Message);
            Log($"语音模型下载异常：{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            _voiceModelDownloading = false;
            _voiceDownloadItem.Enabled = true;
            RefreshVoiceMenuState();
            _annotation?.NotifyVoiceDownloadCompleted(downloadOk);
        }
    }

    // ===== LocalSend 互传（2026-12-12）=====
    //
    // 为什么接：LocalSend 是 AirDrop 替代的事实标准（GitHub 10 万+ star）。
    // 开启后任何装了 LocalSend 的手机/电脑都能在「附近设备」里看到本机并直接发文件，
    // 不需要装贴传 App —— 这是把贴传接入开放生态，而不是只服务自家用户。
    //
    // 实现见 LocalSend/：多播发现 + 自建 HTTPS 接收端（TcpListener+SslStream，
    // 不用 HttpListener 是因为它做 HTTPS 需要管理员 + netsh 绑定证书）。

    /// <summary>LocalSend 开关：开则监听 53317 接收附近设备发来的文件。</summary>
    private void ToggleLocalSend()
    {
        if (_localSend is not null)
        {
            StopLocalSend();
            _settings.LocalSendEnabled = false;
            _settings.Save();
            _localSendItem.Checked = false;
            Notify("LocalSend 互传已关闭", "附近设备将看不到本机");
            return;
        }
        _settings.LocalSendEnabled = true;
        _settings.Save();
        _localSendItem.Checked = StartLocalSend();
    }

    /// <summary>生成 4 位数字 PIN（避开 0000 这类无意义组合无所谓，位数决定强度足够局域网用）</summary>
    private static string GenerateLocalSendPin()
        => Random.Shared.Next(1000, 10000).ToString();

    /// <summary>切换 LocalSend 的 PIN 保护，并在菜单里显示当前 PIN。</summary>
    private void ToggleLocalSendPin()
    {
        _settings.LocalSendRequirePin = !_settings.LocalSendRequirePin;
        _settings.Save();
        RefreshLocalSendPinMenuText();
        if (_localSend is not null)
        {
            // PIN 变了要重建接收端，否则新 PIN 不生效
            StopLocalSend();
            _localSendItem.Checked = StartLocalSend();
        }
        Notify(_settings.LocalSendRequirePin ? "PIN 保护已开启" : "PIN 保护已关闭",
            _settings.LocalSendRequirePin
                ? $"当前 PIN：{_settings.LocalSendPin}"
                : "同网段任何人都可以给你发文件");
    }

    /// <summary>重新生成 PIN（怀疑泄露时用）。</summary>
    private void RegenerateLocalSendPin()
    {
        _settings.LocalSendPin = GenerateLocalSendPin();
        _settings.Save();
        RefreshLocalSendPinMenuText();
        if (_localSend is not null)
        {
            StopLocalSend();
            _localSendItem.Checked = StartLocalSend();
        }
        Notify("已重新生成 PIN", $"新 PIN：{_settings.LocalSendPin}");
    }

    /// <summary>把当前 PIN 状态写进菜单文字，用户随时能看到。</summary>
    private void RefreshLocalSendPinMenuText()
    {
        _localSendPinItem.Text = _settings.LocalSendRequirePin
            ? $"LocalSend：PIN 保护（开）· {_settings.LocalSendPin}"
            : "LocalSend：PIN 保护（关）";
        _localSendPinItem.Checked = _settings.LocalSendRequirePin;
    }

    /// <summary>启动 LocalSend 接收端；返回是否成功。</summary>
    private bool StartLocalSend()
    {
        try
        {
            StopLocalSend();
            // PIN：默认开启。首次启用时生成 4 位数字并落盘，之后固定不变（便于对端记住）
            if (string.IsNullOrEmpty(_settings.LocalSendPin))
            {
                _settings.LocalSendPin = GenerateLocalSendPin();
                _settings.Save();
            }
            var pin = _settings.LocalSendRequirePin ? _settings.LocalSendPin : null;

            var service = new LocalSend.LocalSendService(
                LocalSend.LocalSendProtocol.DefaultPort,
                _settings.ResolvedLocalSendAlias,
                _settings.ResolvedLocalSendSaveDir,
                Log,
                (path, alias) => UiNotify("收到文件", $"{alias} 发来 {Path.GetFileName(path)}"),
                pin);

            if (!service.Start())
            {
                Notify("LocalSend 启动失败", "端口 53317 可能被占用，或防火墙阻止；详见托盘日志");
                return false;
            }

            _localSend = service;
            RefreshLocalSendPinMenuText();
            Log($"LocalSend 已开启：别名={_settings.ResolvedLocalSendAlias} "
                + $"保存={_settings.ResolvedLocalSendSaveDir} 指纹={service.Fingerprint[..12]}… "
                + $"PIN={(_settings.LocalSendRequirePin ? _settings.LocalSendPin : "未启用")}");
            Notify("LocalSend 互传已开启",
                _settings.LocalSendRequirePin
                    ? $"对方发送时需要输入 PIN：{_settings.LocalSendPin}"
                    : "PIN 保护已关闭：同网段任何人可发文件给你");
            return true;
        }
        catch (Exception ex)
        {
            Log($"LocalSend 启动异常：{ex.GetType().Name}: {ex.Message}");
            Notify("LocalSend 启动失败", ex.Message);
            StopLocalSend();
            return false;
        }
    }

    /// <summary>关闭 LocalSend：释放 53317 端口与多播成员身份。</summary>
    private void StopLocalSend()
    {
        var service = _localSend;
        _localSend = null;
        if (service is null)
        {
            return;
        }
        try { service.Dispose(); } catch { /* 退出路径忽略 */ }
        Log("LocalSend 已关闭");
    }

    /// <summary>打开 LocalSend 接收目录（并顺手补上菜单项的勾选态）。</summary>
    private void OpenLocalSendFolder()
    {
        _localSendItem.Checked = _localSend is not null;
        var dir = _settings.ResolvedLocalSendSaveDir;
        try
        {
            Directory.CreateDirectory(dir);
            OpenFolder(dir);
        }
        catch (Exception ex)
        {
            Notify("打不开接收目录", ex.Message);
        }
    }

    /// <summary>打开模型目录（放模型、便于排查）。</summary>
    private void OpenVoiceFolder()
    {
        var dir = _settings.ResolveVoiceModelDir();
        try
        {
            if (Directory.Exists(dir))
            {
                OpenFolder(dir);
            }
            else
            {
                Notify("模型目录不存在", dir);
            }
        }
        catch (Exception ex)
        {
            Notify("打不开目录", ex.Message);
        }
    }
    private void ToggleAutoOpen()
    {
        _settings.AutoOpenBrowser = !_settings.AutoOpenBrowser;
        _autoOpenItem.Checked = _settings.AutoOpenBrowser;
        _settings.Save();
    }

    private void ToggleAutoDownload()
    {
        _settings.AutoDownloadOutbox = !_settings.AutoDownloadOutbox;
        _autoDownloadItem.Checked = _settings.AutoDownloadOutbox;
        _settings.Save();
    }

    /// <summary>生成并打开本机扫码贴纸二维码（可直接打印贴在电脑上）</summary>
    private void ShowQrSticker()
    {
        try
        {
            var id = EnsureQrId();
            var pageUrl = SiteBase + "/s/?id=" + Uri.EscapeDataString(id);
            using var generator = new QRCodeGenerator();
            using var qrData = generator.CreateQrCode(pageUrl, QRCodeGenerator.ECCLevel.Q);
            var png = new PngByteQRCode(qrData);
            var bytes = png.GetGraphic(20);
            var path = Path.Combine(Path.GetTempPath(), "pengchuan-qr-sticker.png");
            File.WriteAllBytes(path, bytes);
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            Notify("扫码贴纸已生成", $"打印后贴在电脑上；手机系统相机扫码即可连接。\nID：{id}");
        }
        catch (Exception ex)
        {
            Notify("生成扫码贴纸失败", ex.Message);
        }
    }

    /// <summary>
    /// 生成并打开「通用贴纸码」：内容就是云端取件页地址，手机系统相机扫码即可直达贴传；
    /// 电脑侧不用扫码——托盘发现手机会自动接管（同一网络开局域网页，不同一网络开云端取件页）。
    /// </summary>
    private void ShowUniversalSticker()
    {
        try
        {
            var pageUrl = SiteBase + "/t/?from=sticker";
            using var generator = new QRCodeGenerator();
            using var qrData = generator.CreateQrCode(pageUrl, QRCodeGenerator.ECCLevel.Q);
            var png = new PngByteQRCode(qrData);
            var bytes = png.GetGraphic(20);
            var path = Path.Combine(Path.GetTempPath(), "pengchuan-qr-universal.png");
            File.WriteAllBytes(path, bytes);
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            Notify("通用贴纸码已生成", "打印后贴在电脑上：手机系统相机扫码即可直达贴传 App。\n" +
                "电脑不用扫码——托盘发现手机会自动接管：同一网络开局域网页，不同一网络开云端取件页。");
        }
        catch (Exception ex)
        {
            Notify("生成通用贴纸码失败", ex.Message);
        }
    }

    private void ToggleQrListen()
    {
        _settings.QrListenEnabled = !_settings.QrListenEnabled;
        _qrListenItem.Checked = _settings.QrListenEnabled;
        _settings.Save();
        Notify("贴传", _settings.QrListenEnabled ? "已开启扫码贴纸监听" : "已关闭扫码贴纸监听");
    }

    /// <summary>贴纸 ID 首次使用时生成并持久化：pc_&lt;机器码&gt;_&lt;随机密钥&gt;</summary>
    private string EnsureQrId()
    {
        // 2026-12-21（未连上电脑自动恢复）：房间号整机唯一——始终以 MachineGuid 派生值为准，
        // 覆盖历史数据目录（release\framework、release\win-x64 等）各自残留的旧/随机房间号。
        var stable = AppSettings.DeriveStableQrId();
        if (stable.Length > 0)
        {
            if (_settings.PcQrId != stable)
            {
                _settings.PcQrId = stable;
                _settings.Save();
            }
            return stable;
        }
        if (!string.IsNullOrWhiteSpace(_settings.PcQrId))
        {
            return _settings.PcQrId;
        }
        // 极端情况读不到 MachineGuid（注册表被锁等）：退回随机并持久化一次，保证功能不阻塞
        var random = AppSettings.NewRandomQrId();
        _settings.PcQrId = random;
        _settings.Save();
        return random;
    }

    /// <summary>
    /// 启动跨网鼠标中继（方案 A）。房间号 = 本机 PcQrId：
    /// 手机扫「显示/打印扫码贴纸」的码后入同一房间，异地也能收触控板指令。
    /// 回调封送到 UI 线程执行（TextInjector/_ticker 都不是线程安全的）。
    /// </summary>
    private void StartRelay()
    {
        try
        {
            var room = EnsureQrId();
            // 中继地址来自 settings.json（默认值见 AppSettings.RelayUrl，权威源 relay-config.json）
            _relay = new MouseRelayClient(room, _settings.RelayUrl, cmd =>
            {
                RunOnUi(() =>
                {
                    if (!_exiting)
                    {
                        ExecuteMouseCommand(cmd);
                    }
                });
            }, Log);
            // 中继注入帧验签（2026-12-16）：关闭遥控或密钥为空时一律拒绝
            _relay.VerifyRemote = root => RemoteInput.VerifyFrame(
                root, _settings.RemoteControlEnabled ? _settings.RemoteControlKey : string.Empty, out _);
            // 遥控开关开启后旧触控板帧也必须带配对密钥签名；关闭时保留历史行为
            _relay.RequireAuthForLegacy = _settings.RemoteControlEnabled;
            // 手机遥控页心跳（ping）的状态回执（2026-12-16）：返回真实开关状态，
            // 让手机在「未开启 / 未配对 / 已连接」之间切换而不是只靠超时。
            _relay.RemoteStateProvider = () => (CurrentRemoteState(), Environment.MachineName);
            // 中继配对（2026-12-23）：遥控开启时允许同一中继房间的手机取当前配对密钥，
            // 不再依赖 LAN 轮询下发；关闭时返回空串，由 MouseRelayClient 回 remote_state。
            _relay.PairKeyProvider = () => _settings.RemoteControlEnabled
                && !string.IsNullOrEmpty(_settings.RemoteControlKey)
                ? _settings.RemoteControlKey
                : string.Empty;
            // FR-59 第二批（2026-12-25）：网页配对与内存会话。会话密钥每会话独立于手机遥控密钥，
            // 不落盘、不写日志；只接收中继标记 _fromRole="webremote" 的帧。
            var webRemote = new WebRemoteService(
                room,
                () => _settings.RemoteControlEnabled,
                () => Environment.MachineName);
            webRemote.SendFrame = frame => _relay?.SendWebFrame(frame);
            webRemote.ExecuteRemote = ExecuteWebRemoteCommand;
            _webRemote = webRemote;
            _relay.OnWebRemoteFrame = root => _webRemote?.HandleFrame(root);
            // 已验签的遥控页心跳：托盘刷新连接状态行/断开菜单（后台线程写时间戳，Tick 在 UI 线程读取）
            _relay.OnRemoteActive = () => { _remoteLastSeenUtc = DateTime.UtcNow; };
            // FR-57 控制类动作（2026-12-19）：应用列表枚举与一键切焦点。
            // 已由 MouseRelayClient 验签；这里封送 UI 线程后处理并主动回一帧结果给手机。
            _relay.OnRemoteRequest = (act, key, _text) =>
            {
                RunOnUi(() =>
                {
                    if (_exiting)
                    {
                        return;
                    }
                    if (act == MouseProtocol.RemoteActApps)
                    {
                        var payload = RemoteApps.BuildAppListJson();
                        _relay?.SendRemoteReply(MouseProtocol.RemoteActAppsResult, "ok", payload);
                    }
                    else if (act == MouseProtocol.RemoteActFocus)
                    {
                        var result = RemoteApps.FocusWindow(key);
                        _relay?.SendRemoteReply(MouseProtocol.RemoteActFocusResult, result.Status, result.Message);
                    }
                    else if (act == MouseProtocol.RemoteActRefocus)
                    {
                        // 一键回输入框：按记忆回焦并单击，回执 refocus_result（key=ok/no_record/uipi/fail）
                        var result = InputReturnTarget.ReturnToLast();
                        var sent = _relay?.SendRemoteReply(MouseProtocol.RemoteActRefocusResult, result.Status, result.Message) == true;
                        Log($"[回焦] 中继通道 status={result.Status} detail={result.Message} reply={sent}");
                    }
                });
            };
            // OnConnected / OnPhoneOnline 都用 ForcePref：这两个时机都是「新对端刚接入、
            // 还不知道当前通道偏好」，必须无条件发一次，不能被去重逻辑跳过。
            _relay.OnConnected = () => _relay?.ForcePref(_discovery.Current is not null);
            _relay.OnPhoneOnline = () => _relay?.ForcePref(_discovery.Current is not null);
            // 文字推送帧（方案 A）：收到即注入，不依赖能否访问手机 HTTP。
            // 注入的目标是「当时的前台窗口」，必须在 UI 线程上做（SendInput 与窗口焦点
            // 都属 UI 线程语义）；这里用同步 RunOnUi 保证顺序，避免连续帧乱序。
            _relay.OnClip = clip =>
            {
                RunOnUi(() =>
                {
                    if (!_exiting)
                    {
                        ApplyRelayClip(clip);
                    }
                });
            };
            // 演示遥控键（2026-11-30）：手机点 ←/→/F5/B/ESC，电脑按键注入到当前焦点窗口
            //（用户需先把 PPT/放映窗口切到前台，SendInput 走的是键盘焦点）。
            _relay.OnKey = semantic =>
            {
                RunOnUi(() =>
                {
                    if (_exiting)
                    {
                        return;
                    }
                    var ok = TextInjector.PressPresentationKey(semantic);
                    Log($"[遥控] key={semantic} ok={ok} target=[{TextInjector.DescribeForegroundWindow()}]");
                });
            };
            // 云端文件到达（2026-12-01）：手机云端上传成功后经中继推一帧，
            // 这里自动打开云端取件页，用户不用再手动点菜单。
            // 只在「真的上传成功」时才会收到该帧；托盘不在线时手机不推，也不做任何轮询补偿
            //（轮询会把云函数账单打起来，历史上已踩过）。
            _relay.OnCloudArrived = (count, firstName) =>
            {
                RunOnUi(() =>
                {
                    if (_exiting || !_settings.AutoOpenCloudPage)
                    {
                        Log($"[云端] 收到到达通知但自动打开已关闭，忽略 count={count}");
                        return;
                    }
                    // 去重：同一批上传可能连推几帧，10 秒内只开一次浏览器，避免反复抢焦点
                    var now = DateTime.UtcNow;
                    if ((now - _lastCloudOpenUtc).TotalSeconds < 10)
                    {
                        Log($"[云端] 10 秒内已打开过取件页，跳过本次 count={count}");
                        return;
                    }
                    _lastCloudOpenUtc = now;
                    var detail = count > 0
                        ? $"{count} 个文件已上传到云端" + (firstName.Length > 0 ? $"（{firstName}）" : string.Empty)
                        : "文件已上传到云端";
                    Log($"[云端] 自动打开取件页：{detail}");
                    Notify(detail, "已在浏览器打开云端取件页，登录同一账号即可下载。");
                    OpenUrl(CloudPickupPageUrl);
                });
            };
            _relay.Start();
            Log($"跨网中继已启动 room={room} url={_settings.RelayUrl}");
        }
        catch (Exception ex)
        {
            // 中继失败不影响 LAN 主链路：触控板同网照常可用
            Log($"跨网中继启动失败：{ex.Message}");
        }
    }

    // ===== 电脑 → 手机剪贴板自动同步（2026-12-16 新增）=====

    /// <summary>
    /// 开始监听 Windows 剪贴板变化（AddClipboardFormatListener 消息驱动，空闲零开销）。
    /// 启动时把当前已有内容记为「已观察」，避免托盘刚启动就把用户旧剪贴板推给手机。
    /// </summary>
    private void StartClipboardSyncMonitor()
    {
        try
        {
            // 启动前先看当前剪贴板，只作为去重基线，不发送
            try
            {
                _lastObservedClipboardText = Clipboard.ContainsText() ? Clipboard.GetText() : string.Empty;
            }
            catch
            {
                // 剪贴板被占用时放弃基线，首条变化照常发送
                _lastObservedClipboardText = null;
            }
            _clipboardMonitor = new ClipboardMonitor();
            _clipboardMonitor.ClipboardChanged += OnClipboardChanged;
            Log(_clipboardMonitor.IsListening
                ? "[剪贴板] 已监听电脑剪贴板变化（电脑 → 手机自动同步）"
                : "[剪贴板] 注册 WM_CLIPBOARDUPDATE 监听失败，电脑 → 手机自动同步不可用");
        }
        catch (Exception ex)
        {
            Log($"[剪贴板] 启动监听失败：{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// 系统剪贴板变化回调（UI 线程）：过滤本进程写入的回环与重复消息后，
    /// 把新文本交给后台任务发送——优先局域网 /api/clipsync，失败再走中继 pcsync 帧。
    /// 绝不在本回调里同步等待网络，避免阻塞消息泵（历史事故已证明会拖垮整条链路）。
    /// </summary>
    private void OnClipboardChanged()
    {
        if (_exiting)
        {
            return;
        }
        string text;
        try
        {
            if (!Clipboard.ContainsText())
            {
                return; // 图片/文件等非文本不参与本功能
            }
            text = Clipboard.GetText();
        }
        catch
        {
            // 剪贴板被占用读取失败：本次忽略，等下一次变化
            return;
        }
        if (text.Length == 0)
        {
            return;
        }
        lock (_clipboardSyncLock)
        {
            var suppressed = _pendingPhoneClipboardText;
            // 无论本次变化是否来自本进程的手机→电脑写入，都消费掉登记：
            // 若内容不同，说明随后发生了新的系统复制，不能留下旧标记误伤以后的事件
            _pendingPhoneClipboardText = string.Empty;
            if (suppressed.Length > 0 && text == suppressed)
            {
                // 手机→电脑写入回环：不同步回手机，也不更新基线
                return;
            }
        }
        if (text == _lastObservedClipboardText)
        {
            // 同一次复制可能触发多条消息，文本未变不重复同步
            return;
        }
        _lastObservedClipboardText = text;
        var byteCount = System.Text.Encoding.UTF8.GetByteCount(text);
        if (byteCount > 100 * 1024)
        {
            Log($"[剪贴板] 文本超过 100KB，不同步 len={text.Length} bytes={byteCount}");
            return;
        }
        var syncId = NextClipboardSyncId();
        var ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var pcName = Environment.MachineName;
        if (string.IsNullOrWhiteSpace(pcName))
        {
            pcName = "电脑";
        }
        var phone = ResolvePhone();
        _ = Task.Run(async () =>
        {
            var lanOk = false;
            if (phone is not null)
            {
                lanOk = await _phone.PostClipboardSyncAsync(phone, text, syncId, pcName, ts).ConfigureAwait(false);
            }
            var relayOk = false;
            if (!lanOk)
            {
                relayOk = _relay?.SendPcSync(syncId, text, pcName, ts) == true;
            }
            if (lanOk || relayOk)
            {
                // 只记长度与 id，不把剪贴板正文写进日志（隐私边界）
                Log($"[剪贴板] 已同步到手机 id={syncId} len={text.Length} 通道={(lanOk ? "lan" : "relay")}");
            }
            else
            {
                Log($"[剪贴板] 同步到手机失败 id={syncId} len={text.Length} bytes={byteCount}");
                NotifyClipboardSyncFailureThrottled();
            }
        });
    }

    /// <summary>
    /// 手机→电脑写入剪贴板前调用：先登记文本，让监听器把随后的 WM_CLIPBOARDUPDATE
    /// 识别为回环并跳过上行同步，避免「收到手机文字又立刻传回手机」的乒乓。
    /// </summary>
    private void SetClipboardFromPhone(string text)
    {
        lock (_clipboardSyncLock)
        {
            _pendingPhoneClipboardText = text;
        }
        try
        {
            Clipboard.SetDataObject(text, true);
        }
        catch
        {
            // 写入失败时清掉登记，避免留下无效抑制标记
            lock (_clipboardSyncLock)
            {
                if (_pendingPhoneClipboardText == text)
                {
                    _pendingPhoneClipboardText = string.Empty;
                }
            }
            throw;
        }
    }

    /// <summary>生成单调递增的剪贴板同步 id（毫秒时间戳基准，同毫秒内 +1）</summary>
    private long NextClipboardSyncId()
    {
        var id = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (id <= _lastClipboardSyncId)
        {
            id = _lastClipboardSyncId + 1;
        }
        _lastClipboardSyncId = id;
        return id;
    }

    /// <summary>
    /// 剪贴板同步失败气泡：60 秒内只弹一次（UI 规范 §2.4），文案固定；
    /// 经 RunOnUi 回到托盘线程，避免后台线程直接操作 NotifyIcon 抛跨线程异常。
    /// </summary>
    private void NotifyClipboardSyncFailureThrottled()
    {
        RunOnUi(() =>
        {
            var now = DateTime.UtcNow;
            if ((now - _clipSyncFailNoticeAtUtc).TotalSeconds < 60)
            {
                return;
            }
            _clipSyncFailNoticeAtUtc = now;
            Log("[剪贴板] 弹出同步失败提示（60 秒节流）");
            Notify("同步失败", "同步到手机失败，请确认手机贴传已打开");
        });
    }

    /// <summary>上次云端会合 URL（避免手机续期会合时反复打开浏览器）</summary>
    private string? _lastQrUrl;

    /// <summary>托盘 ticker 里顺带检查一次扫码会合（不额外新增定时器）</summary>
    private async Task CheckQrOfferAsync()
    {
        if (!_settings.QrListenEnabled || _qrChecking || string.IsNullOrWhiteSpace(_settings.PcQrId))
        {
            return;
        }
        _qrChecking = true;
        try
        {
            var url = await _qrClient.TakeAsync(_settings.PcQrId);
            if (!string.IsNullOrWhiteSpace(url))
            {
                // 云端会合提供手机局域网地址（含 token）——不依赖组播/mDNS，
                // 是发现手机的第三条通道（2026-11-24 根因修复：组播被 AP 丢弃、
                // 广播被鸿蒙拒绝、mDNS 被 5353 占用，三条通道全废导致托盘永远发现不到手机）。
                // 解析 URL 记入兜底，让轮询直接用它。
                if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
                {
                    var token = string.Empty;
                    var q = uri.Query;
                    if (!string.IsNullOrEmpty(q))
                    {
                        foreach (var pair in q.TrimStart('?').Split('&'))
                        {
                            var kv = pair.Split('=', 2);
                            if (kv.Length == 2 && kv[0] == "t")
                            {
                                token = Uri.UnescapeDataString(kv[1]);
                                break;
                            }
                        }
                    }
                    if (token.Length > 0 && uri.Port > 0)
                    {
                        var phone = new DiscoveredPhone(uri.Host, uri.Port, token, url);
                        RememberPhone(phone);
                        Log($"云端会合发现手机 {phone.Display}（已记入兜底）");
                    }
                }
                // 只在 URL 变化时打开浏览器，避免手机每 60 秒续期会合时反复弹页
                if (_lastQrUrl != url)
                {
                    _lastQrUrl = url;
                    OpenUrl(url);
                    Notify("扫码连接", "已打开手机的局域网地址");
                }
            }
        }
        catch
        {
            // 网络抖动不影响托盘主流程，下个 tick 再试
        }
        finally
        {
            _qrChecking = false;
        }
    }

    /// <summary>计划任务名（登录触发，延时 30 秒启动，避免开机瞬间抢资源）</summary>
    private const string StartupTaskName = "贴传助手";

    /// <summary>
    /// 首次运行/从旧版本升级：自动写入登录自启，用户无需手动操作。
    /// 只执行一次；之后用户在菜单里取消，不会在下次启动时强行恢复。
    /// </summary>
    private void EnsureDefaultStartup()
    {
        var command = StartupCommand();
        if (!_settings.StartupDefaultApplied)
        {
            if (SetStartup(true))
            {
                _settings.StartupDefaultApplied = true;
                _settings.Save();
            }
        }
        else if (!AppRuntime.IsPackaged && IsStartupEnabled())
        {
            // 只要计划任务还在，就在每次启动时重写一次，确保它的 Execute 始终指向当前 exe。
            // 不能只比对 StartupTaskTarget：该值记录的是「我们上次写了什么」，任务本身可能被
            // 旧版本或另一个副本改写（2026-12-15 实测：本机任务指向 D:\outputs\release-smoke\
            // 的旧 0.4.3，旧 exe 先占住进程名，新版本每次启动都静默退出、表现为打不开）。
            if (!string.Equals(_settings.StartupTaskTarget, command, StringComparison.OrdinalIgnoreCase))
            {
                Log($"自启任务目标与当前路径不一致（记录={_settings.StartupTaskTarget}），重写为：{command}");
            }
            if (SetStartup(true))
            {
                _settings.Save();
            }
        }
        // 统一登录自启入口为计划任务，顺手清掉旧版本/手工遗留的启动文件夹快捷方式
        ClearLegacyStartupShortcut();
        _startupItem.Checked = IsStartupEnabled();
    }

    /// <summary>
    /// 写入/删除**计划任务**（登录触发 + 延时 30 秒），成功返回 true。
    ///
    /// 为什么用计划任务而不是 HKCU\...\Run：
    ///   · Run 键值 + 未签名 exe 是杀软/企业 EDR 判定「可疑自启动」最典型的组合，
    ///     本机就发生过 EDR 把宿主程序整个隔离的事故；
    ///   · 计划任务 `onlogon` 语义明确（登录后一次性触发，不是周期轮询），
    ///     还能用 `/delay` 避开开机高峰，观感与行为都更接近正规软件。
    ///   · 兼容既有安装：写入新任务的同时清掉历史 Run 键，避免开机被拉起两份。
    /// </summary>
    private bool SetStartup(bool enabled)
    {
        // MSIX（Microsoft Store）形态：登录自启由包清单声明的 startupTask 扩展负责。
        // 沙箱内注册 schtasks 计划任务会被 Store 审核拒绝，因此这里必须分流，
        // 不能沿用免安装版的计划任务写法。
        if (AppRuntime.IsPackaged)
        {
            return SetStartupPackaged(enabled);
        }
        try
        {
            if (enabled)
            {
                var command = StartupCommand();
                // 用任务 XML 导入，而不是 schtasks /create /tr /sc onlogon：
                // 命令行创建的任务默认带 DisallowStartIfOnBatteries=true / StopIfGoingOnBatteries=true，
                // 笔记本用电池时登录自启和手动触发都会被任务计划静默排队不执行
                //（2026-12-15 实测：电池供电下 schtasks /run 返回成功，任务 State 停在 Queued，
                //  没有产生任何进程；同时默认 ExecutionTimeLimit=PT72H 会在 72 小时后强杀常驻托盘）。
                // XML 里显式关闭电池限制并把执行时限设为 PT0S（无限制）。
                var xmlPath = Path.Combine(AppSettings.DataDirectory(), "startup-task.xml");
                try
                {
                    File.WriteAllText(
                        xmlPath,
                        BuildStartupTaskXml(),
                        new System.Text.UnicodeEncoding(false, true));
                    var psi = new ProcessStartInfo("schtasks.exe")
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true
                    };
                    psi.ArgumentList.Add("/create");
                    psi.ArgumentList.Add("/tn");
                    psi.ArgumentList.Add(StartupTaskName);
                    psi.ArgumentList.Add("/xml");
                    psi.ArgumentList.Add(xmlPath);
                    psi.ArgumentList.Add("/f");
                    using var create = Process.Start(psi);
                    if (create is null)
                    {
                        return false;
                    }
                    create.WaitForExit(15000);
                    if (create.ExitCode != 0)
                    {
                        Log($"创建计划任务失败 code={create.ExitCode} {create.StandardError.ReadToEnd()}");
                        return false;
                    }
                }
                finally
                {
                    try
                    {
                        if (File.Exists(xmlPath))
                        {
                            File.Delete(xmlPath);
                        }
                    }
                    catch
                    {
                        // 临时 XML 删除失败不影响主流程
                    }
                }
            }
            else
            {
                var psi = new ProcessStartInfo("schtasks.exe")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                psi.ArgumentList.Add("/delete");
                psi.ArgumentList.Add("/tn");
                psi.ArgumentList.Add(StartupTaskName);
                psi.ArgumentList.Add("/f");
                using var del = Process.Start(psi);
                del?.WaitForExit(15000);
            }
            // 记录本次落库的启动命令，供启动时判断任务是否指向旧路径
            _settings.StartupTaskTarget = enabled ? StartupCommand() : string.Empty;
            // 无论开还是关，都顺手清掉历史 Run 键与旧版启动文件夹快捷方式（留着会重复拉起）
            ClearLegacyRunEntry();
            ClearLegacyStartupShortcut();
            return true;
        }
        catch (Exception ex)
        {
            Log("设置自启动失败 " + ex.Message);
            return false;
        }
    }

    /// <summary>清理旧版本写进 HKCU Run 的条目（含指向 Temp 的失效副本）</summary>
    private static void ClearLegacyRunEntry()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
            key?.DeleteValue("PengchuanTray", throwOnMissingValue: false);
        }
        catch
        {
            // 清理失败不影响主流程
        }
    }

    /// <summary>
    /// 删除启动文件夹里的旧版快捷方式「贴传助手.lnk」。
    /// 登录自启统一走计划任务；快捷方式留着会与任务同时拉起两个实例，
    /// 其中一个只能静默退出（2026-12-15 排查时本机两者并存）。
    /// </summary>
    private static void ClearLegacyStartupShortcut()
    {
        try
        {
            var startup = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
            if (string.IsNullOrWhiteSpace(startup))
            {
                return;
            }
            var shortcut = Path.Combine(startup, "贴传助手.lnk");
            if (File.Exists(shortcut))
            {
                File.Delete(shortcut);
            }
        }
        catch
        {
            // 清理失败不影响主流程
        }
    }

    private void ToggleStartup()
    {
        if (!SetStartup(!IsStartupEnabled()))
        {
            if (AppRuntime.IsPackaged)
            {
                // MSIX 形态下最常见的原因：用户已在任务管理器里禁用了启动项，
                // 此时程序无权强行恢复，只能如实告知并指路。
                Notify("无法修改自启", StartupStateText(GetStartupStatePackaged()));
            }
            else
            {
                Notify("设置失败", "无法修改开机启动计划任务");
            }
            return;
        }
        _settings.StartupDefaultApplied = true;
        _settings.Save();
        _startupItem.Checked = IsStartupEnabled();
        if (AppRuntime.IsPackaged)
        {
            Notify("贴传", $"登录自启：{StartupStateText(GetStartupStatePackaged())}");
        }
        else
        {
            Notify("贴传", _startupItem.Checked ? "已设置为登录后自动启动" : "已取消登录自动启动");
        }
    }

    /// <summary>
    /// 勾选/取消「资源管理器右键菜单（发送到手机）」。
    /// 装的是 HKCU 用户级注册表项，不需要管理员；卸载精确删除自己写的整棵子键。
    /// </summary>
    private void ToggleShellIntegration()
    {
        var installed = ShellIntegration.IsInstalled();
        if (installed)
        {
            var off = ShellIntegration.Uninstall();
            if (off.Ok)
            {
                Log("已卸载资源管理器右键菜单");
                _shellItem.Checked = false;
                Notify("贴传", "已移除右键「发送到手机」");
            }
            else
            {
                Log($"卸载右键菜单失败：{off.Message}");
                Notify("移除失败", off.Message);
            }
            return;
        }

        var on = ShellIntegration.Install();
        if (on.Ok)
        {
            Log("已安装资源管理器右键菜单");
            _shellItem.Checked = true;
            Notify("贴传", "已添加右键「发送到手机」，右键任意文件即可使用");
        }
        else
        {
            Log($"安装右键菜单失败：{on.Message}");
            Notify("安装失败", on.Message);
        }
    }

    /// <summary>是否已注册登录自启（MSIX 形态看 startupTask，免安装版看计划任务）</summary>
    private static bool IsStartupEnabled()
    {
        if (AppRuntime.IsPackaged)
        {
            return GetStartupStatePackaged() == Windows.ApplicationModel.StartupTaskState.Enabled;
        }
        try
        {
            var psi = new ProcessStartInfo("schtasks.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("/query");
            psi.ArgumentList.Add("/tn");
            psi.ArgumentList.Add(StartupTaskName);
            using var query = Process.Start(psi);
            if (query is null)
            {
                return false;
            }
            query.WaitForExit(8000);
            return query.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// MSIX 形态：用包清单里声明的 startupTask 控制登录自启。
    ///
    /// 必须尊重的三个平台限制（官方文档明确写了，会直接影响 UX）：
    ///   1. 用户必须手动启动过本应用至少一次，该 startupTask 才会注册；
    ///   2. 用户可在任务管理器「启动」标签里自行禁用；
    ///   3. 一旦被用户禁用（DisabledByUser），程序**无法**用代码强行恢复，
    ///      只能引导用户自己去任务管理器打开——不要试图绕过，那既做不到也不合规。
    ///
    /// WinRT 的 StartupTask API 是异步的，而菜单回调是同步的，
    /// 这里用 Task.Run 包一层再同步等待，避免在 UI 线程上直接等 IAsyncOperation 造成死锁。
    /// </summary>
    private static bool SetStartupPackaged(bool enabled)
    {
        try
        {
            var work = Task.Run(async () =>
            {
                var task = await Windows.ApplicationModel.StartupTask.GetAsync(AppRuntime.StartupTaskId);
                if (enabled)
                {
                    var state = await task.RequestEnableAsync();
                    return state == Windows.ApplicationModel.StartupTaskState.Enabled;
                }
                task.Disable();
                return task.State != Windows.ApplicationModel.StartupTaskState.Enabled;
            });
            return work.Wait(TimeSpan.FromSeconds(8)) && work.Result;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>MSIX 形态下查询 startupTask 当前状态（可能被用户或策略禁用）</summary>
    private static Windows.ApplicationModel.StartupTaskState? GetStartupStatePackaged()
    {
        try
        {
            var work = Task.Run(async () =>
            {
                var task = await Windows.ApplicationModel.StartupTask.GetAsync(AppRuntime.StartupTaskId);
                return task.State;
            });
            return work.Wait(TimeSpan.FromSeconds(8)) ? work.Result : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>MSIX 形态下把 startupTask 状态翻译成给用户看的中文说明</summary>
    private static string StartupStateText(Windows.ApplicationModel.StartupTaskState? state)
    {
        if (state is null)
        {
            return "状态未知";
        }
        return state switch
        {
            Windows.ApplicationModel.StartupTaskState.Enabled => "已开启",
            Windows.ApplicationModel.StartupTaskState.Disabled => "未开启",
            Windows.ApplicationModel.StartupTaskState.DisabledByUser =>
                "已被你在任务管理器中关闭，需到「任务管理器 → 启动」里重新打开",
            Windows.ApplicationModel.StartupTaskState.DisabledByPolicy => "已被系统策略禁用",
            Windows.ApplicationModel.StartupTaskState.EnabledByPolicy => "已由系统策略开启",
            _ => state.ToString() ?? "状态未知",
        };
    }

    /// <summary>开机启动命令：用 dotnet 主机加载 DLL，避免 Smart App Control 拦截未签名 exe</summary>
    private static string StartupCommand()
    {
        var process = Environment.ProcessPath ?? string.Empty;
        var entry = Environment.GetCommandLineArgs().FirstOrDefault() ?? string.Empty;
        if (process.EndsWith("dotnet.exe", StringComparison.OrdinalIgnoreCase) &&
            entry.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            return $"\"{process}\" \"{entry}\"";
        }
        return $"\"{process}\"";
    }

    /// <summary>
    /// 构建登录自启计划任务 XML：
    ///   · LogonTrigger + PT30S 延时，登录后一次性触发（不是周期轮询）；
    ///   · 仅当前用户交互令牌、最低权限；
    ///   · DisallowStartIfOnBatteries=false / StopIfGoingOnBatteries=false（电池供电也启动）；
    ///   · ExecutionTimeLimit=PT0S（常驻托盘不被 72 小时默认时限强杀）。
    /// </summary>
    private static string BuildStartupTaskXml()
    {
        var process = Environment.ProcessPath ?? string.Empty;
        var entry = Environment.GetCommandLineArgs().FirstOrDefault() ?? string.Empty;
        var arguments = process.EndsWith("dotnet.exe", StringComparison.OrdinalIgnoreCase) &&
                        entry.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
            ? $"\"{entry}\""
            : string.Empty;
        var exeXml = EscapeXml(process);
        var argumentXml = EscapeXml(arguments);
        return "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\r\n" +
               "<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">\r\n" +
               "  <RegistrationInfo><Description>贴传助手登录自启</Description></RegistrationInfo>\r\n" +
               "  <Triggers><LogonTrigger><Enabled>true</Enabled><Delay>PT30S</Delay></LogonTrigger></Triggers>\r\n" +
               "  <Principals><Principal id=\"Author\"><LogonType>InteractiveToken</LogonType>" +
               "<RunLevel>LeastPrivilege</RunLevel></Principal></Principals>\r\n" +
               "  <Settings>\r\n" +
               "    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>\r\n" +
               "    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>\r\n" +
               "    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>\r\n" +
               "    <AllowHardTerminate>true</AllowHardTerminate>\r\n" +
               "    <StartWhenAvailable>false</StartWhenAvailable>\r\n" +
               "    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>\r\n" +
               "    <IdleSettings><StopOnIdleEnd>false</StopOnIdleEnd><RestartOnIdle>false</RestartOnIdle></IdleSettings>\r\n" +
               "    <AllowStartOnDemand>true</AllowStartOnDemand>\r\n" +
               "    <Enabled>true</Enabled>\r\n" +
               "    <Hidden>false</Hidden>\r\n" +
               "    <RunOnlyIfIdle>false</RunOnlyIfIdle>\r\n" +
               "    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>\r\n" +
               "    <Priority>7</Priority>\r\n" +
               "  </Settings>\r\n" +
               "  <Actions Context=\"Author\"><Exec>\r\n" +
               $"    <Command>{exeXml}</Command>\r\n" +
               (argumentXml.Length > 0 ? $"    <Arguments>{argumentXml}</Arguments>\r\n" : string.Empty) +
               "  </Exec></Actions>\r\n" +
               "</Task>\r\n";
    }

    /// <summary>XML 文本转义（只处理会破坏元素文本的 &amp; &lt; &gt;）</summary>
    private static string EscapeXml(string value) =>
        value.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

    private void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Notify("打开浏览器失败", ex.Message);
        }
    }

    private void OpenFolder(string folder)
    {
        try
        {
            Directory.CreateDirectory(folder);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Notify("打开文件夹失败", ex.Message);
        }
    }

    /// <summary>轻量诊断日志：只记时间与主机，不写令牌/URL（便于排查打开失败与延迟）</summary>
    private static void Log(string message)
    {
        try
        {
            // 与 Program.Log 一致：走 DataDirectory()，兼容 MSIX 只读安装目录
            File.AppendAllText(
                Path.Combine(AppSettings.DataDirectory(), "tray.log"),
                $"{DateTime.Now:HH:mm:ss.fff} {message}{Environment.NewLine}");
        }
        catch
        {
            // 日志失败不影响主流程
        }
    }

    /// <summary>
    /// 托盘菜单「发送文件到手机…」：弹文件选择框，选中后走与右键菜单完全相同的上传路径。
    ///
    /// 与右键菜单共用 <see cref="SendFilesToPhoneAsync"/>，不重复实现上传逻辑（AGENTS §9）。
    /// 这是 Windows 11 上的「可靠入口」——不依赖资源管理器的「显示更多选项」。
    /// </summary>
    private async Task SendFilesPickedAsync()
    {
        try
        {
            using var dialog = new OpenFileDialog
            {
                Title = "选择要发送到手机的文件",
                Multiselect = true,
                CheckFileExists = true,
                Filter = "所有文件|*.*"
            };
            if (dialog.ShowDialog() != DialogResult.OK)
            {
                return;
            }
            var picked = dialog.FileNames;
            if (picked.Length == 0)
            {
                return;
            }
            Log($"托盘选文件发送：{picked.Length} 个");
            await SendFilesToPhoneAsync(picked);
        }
        catch (Exception ex)
        {
            Log($"托盘发送文件失败：{ex.GetType().Name}: {ex.Message}");
            Notify("发送失败", ex.Message);
        }
    }

    /// <summary>
    /// 右键「发送到手机」：启动命名管道监听（2026-11-26）。
    /// 外部信使进程把路径投递进来后，切到线程池执行上传（不阻塞 UI 线程）。
    /// </summary>
    private void StartSendListener()
    {
        try
        {
            IpcBridge.StartServer(paths =>
            {
                // 回调在后台线程，用同步上下文切回 UI 线程做气泡提示；
                // 上传本身是 IO 密集，留在后台线程跑即可。
                _ = Task.Run(() => SendFilesToPhoneAsync(paths));
            }, _sendCts.Token);
            Log("右键发送通道已就绪（--send 可用）");
        }
        catch (Exception ex)
        {
            Log($"启动右键发送通道失败：{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// 把本地文件上传到手机（右键「发送到手机」的核心逻辑，2026-11-26）。
    ///
    /// 复用现有能力，不新增手机端接口：
    ///   · 发现结果 ← ResolvePhone()（与文字/文件接收同一条通道）
    ///   · 上传契约 ← PhoneClient.UploadAsync()（照搬网页版 /dav/ PUT 分片）
    ///
    /// 手机不在线时**不清空、不重试到死**：右键是一次性交互，
    /// 直接气泡告知「请确认手机在同一 Wi-Fi」比静默重试更有用。
    /// </summary>
    private async Task SendFilesToPhoneAsync(string[] paths)
    {
        if (paths.Length == 0)
        {
            return;
        }
        var phone = ResolvePhone();
        if (phone is null)
        {
            // 主动探测一次：右键场景常常是「刚换网、还没等到下一轮 tick」
            try
            {
                await _discovery.ProbeHttpAsync();
            }
            catch
            {
                // 探测失败不影响下面的统一提示
            }
            phone = ResolvePhone();
        }
        if (phone is null)
        {
            Log($"右键发送失败：未发现手机（{paths.Length} 个文件）");
            UiNotify("发送失败", "未发现手机，请确认手机贴传已打开且与本机在同一 Wi-Fi");
            return;
        }

        var ok = 0;
        var failedNames = new List<string>();
        foreach (var path in paths)
        {
            var name = Path.GetFileName(path);
            try
            {
                Log($"右键发送开始：{name} -> {phone.Display}");
                await _phone.UploadAsync(phone, path);
                ok++;
                Log($"右键发送完成：{name}");
            }
            catch (Exception ex)
            {
                failedNames.Add(name);
                Log($"右键发送失败：{name} — {ex.GetType().Name}: {ex.Message}");
            }
        }

        if (failedNames.Count == 0)
        {
            UiNotify("已发送到手机", ok == 1
                ? $"「{Path.GetFileName(paths[0])}」已发送，在手机贴传「接收文件」里查看"
                : $"{ok} 个文件已发送，在手机贴传「接收文件」里查看");
        }
        else if (ok == 0)
        {
            UiNotify("发送失败", $"{failedNames.Count} 个文件未送达，请检查手机连接后重试");
        }
        else
        {
            UiNotify("部分发送成功", $"成功 {ok} 个，失败 {failedNames.Count} 个");
        }
    }

    /// <summary>
    /// 从后台线程安全弹托盘气泡（切回 WinForms 同步上下文）。
    /// 直接在工作线程调 _icon.ShowBalloonTip 会抛跨线程访问异常。
    /// </summary>
    private void UiNotify(string title, string text)
    {
        try
        {
            // 优先用构造时缓存的 UI 上下文：后台线程的 Current 是 null，
            // 只用 Current 会让所有「后台来的通知」静默消失（真机踩过）。
            var ctx = SynchronizationContext.Current ?? _uiContext;
            if (ctx is null)
            {
                // 完全没有 UI 上下文（例如自检模式）：退化为日志，不抛异常
                Log($"通知：{title} — {text}");
                return;
            }
            ctx.Post(_ => Notify(title, text), null);
        }
        catch (Exception ex)
        {
            Log($"弹出通知失败：{ex.GetType().Name}");
        }
    }

    /// <summary>
    /// 收到含验证码的文字并已写入电脑剪贴板后调用：更新菜单兜底行并（60 秒内同码只推一次）
    /// 弹「收到验证码」气泡。所有 UI 操作切回托盘线程执行。
    /// </summary>
    private void NotifyVerificationCode(string code)
    {
        try
        {
            var ctx = SynchronizationContext.Current ?? _uiContext;
            if (ctx is null)
            {
                Log("[验证码] 无 UI 上下文，跳过气泡推送");
                return;
            }
            ctx.Post(_ => HandleVerificationCode(code), null);
        }
        catch (Exception ex)
        {
            Log($"[验证码] 排队气泡失败：{ex.GetType().Name}");
        }
    }

    /// <summary>UI 线程：同码 60 秒节流、刷新菜单兜底行、弹可点击的「收到验证码」气泡</summary>
    private void HandleVerificationCode(string code)
    {
        var now = DateTime.UtcNow;
        if (code == _lastCodeNotified && (now - _lastCodeNotifiedUtc).TotalSeconds < 60)
        {
            return;
        }
        _lastCodeNotified = code;
        _lastCodeNotifiedUtc = now;
        _lastCode = code;
        _lastCodeItem.Text = $"验证码 {code}（点击复制）";
        _lastCodeItem.Visible = true;
        _lastCodeSeparator.Visible = true;
        // 只记录长度，不把验证码写进日志（规范 §6 隐私边界）
        Log($"[验证码] 已弹气泡 len={code.Length}");
        NotifyCode(code);
    }

    /// <summary>UI 线程：弹「收到验证码」气泡并登记点击动作为复制该验证码</summary>
    private void NotifyCode(string code)
    {
        Notify("收到验证码", $"{code} 来自手机贴传 · 点击本气泡复制到剪贴板");
        // 须在 Notify 之后设置：普通 Notify 会清空点击动作
        _balloonActionCode = code;
    }

    /// <summary>UI 线程：点击托盘气泡。只有验证码气泡才响应；写剪贴板后弹「已复制」确认气泡</summary>
    private void OnBalloonClicked()
    {
        var code = _balloonActionCode;
        if (!string.IsNullOrEmpty(code))
        {
            try
            {
                Clipboard.SetDataObject(code, true);
                Notify("已复制", $"{code} 已复制，可直接粘贴");
                Log("[验证码] 点击气泡已复制到剪贴板");
            }
            catch (Exception ex)
            {
                Notify("复制失败", "请打开贴传托盘菜单手动复制");
                Log($"[验证码] 气泡复制失败：{ex.GetType().Name}");
            }
            return;
        }
        if (_balloonAnnotationMaterials)
        {
            _balloonAnnotationMaterials = false;
            ShowAnnotationMaterials();
        }
    }

    /// <summary>UI 线程：右键菜单「验证码 xxx（点击复制）」兜底入口</summary>
    private void CopyLastCode()
    {
        if (_lastCode.Length == 0)
        {
            return;
        }
        try
        {
            Clipboard.SetDataObject(_lastCode, true);
            Notify("已复制", $"{_lastCode} 已复制，可直接粘贴");
            Log("[验证码] 菜单已复制到剪贴板");
        }
        catch (Exception ex)
        {
            Notify("复制失败", "剪贴板被占用，请稍后重试");
            Log($"[验证码] 菜单复制失败：{ex.GetType().Name}");
        }
    }

    private void Notify(string title, string text)
    {
        _balloonActionCode = string.Empty; // 普通气泡不响应点击（验证码气泡在 NotifyCode 里单独登记）
        _balloonAnnotationMaterials = false; // 普通气泡不响应点击（保存气泡在 Notify 之后单独登记）
        try
        {
            _icon.BalloonTipTitle = title;
            _icon.BalloonTipText = Truncate(text, 250);
            _icon.ShowBalloonTip(4000);
        }
        catch
        {
            // 通知失败不影响主流程
        }
    }

    private static string Truncate(string text, int max) =>
        text.Length <= max ? text : text[..(max - 1)] + "…";

    /// <summary>程序内生成托盘图标（蓝底 + 白色「碰」字提示），避免额外图标资源</summary>
    private static Icon BuildIcon()
    {
        using var bitmap = new Bitmap(32, 32);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.Clear(Color.Transparent);
            using var brush = new SolidBrush(Color.FromArgb(31, 111, 235));
            graphics.FillEllipse(brush, 1, 1, 30, 30);
            using var font = new Font("Microsoft YaHei", 15, FontStyle.Bold, GraphicsUnit.Pixel);
            using var textBrush = new SolidBrush(Color.White);
            var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            graphics.DrawString("碰", font, textBrush, new RectangleF(0, 0, 32, 34), format);
        }
        var handle = bitmap.GetHicon();
        return Icon.FromHandle(handle);
    }

    private void ExitApp()
    {
        if (_exiting)
        {
            return;
        }
        _exiting = true;
        // 先写「主动退出」标记，再真正退出：看门狗进程据此区分
        //「用户点了退出」与「托盘崩溃/被杀」——前者不该被拉起，后者必须拉起。
        // 用 try 包住并失败不阻断退出：标记写不出来时宁可让看门狗多拉一次，
        // 也比把用户主动退出变成「关不掉的进程」要好。
        try
        {
            File.WriteAllText(WatchdogIntentPath(), DateTimeOffset.Now.ToString("O"));
        }
        catch
        {
            // 标记写入失败不阻断退出
        }
        _ticker.Stop();
        _discovery.Changed -= OnPhoneChanged;
        try
        {
            System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
        }
        catch
        {
            // 已注销或从未注册成功，忽略
        }
        _discovery.Dispose();
        StopLocalSend(); // 先关 LocalSend 端口，再放其它资源
        StopScreenAnnotation(); // 关批注遮罩/热键线程；再停语音，避免回调打到已释放对象
        _clipboardMonitor?.Dispose();
        _clipboardMonitor = null;
        // FR-59（2026-12-25）：退出即关配对弹窗并作废旧码；会话只存内存，随进程结束失效。
        try
        {
            _webRemoteForm?.Close();
        }
        catch
        {
            // 退出路径忽略关窗异常
        }
        _webRemote?.InvalidatePairing();
        _relay?.Dispose();
        _phone.Dispose();
        _icon.Visible = false;
        _icon.Dispose();
        ExitThread();
    }

    /// <summary>
    /// 「用户主动退出」意图标记的路径。看门狗启动托盘前会检查并删除它；
    /// 托盘正常退出时写入它，崩溃时不会写——看门狗据此决定是否拉起。
    /// </summary>
    internal static string WatchdogIntentPath() =>
        Path.Combine(AppSettings.DataDirectory(), "quit-intent.marker");
}
