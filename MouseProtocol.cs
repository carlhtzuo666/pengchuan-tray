namespace PengchuanTray;

/// <summary>
/// 鼠标 / 中继帧协议常量（托盘端单一事实源）。
///
/// 跨端权威协议表：D:\tools\harness-personal\pengchuan-relay\README.md；
/// 手机端镜像：D:\tools\harness-personal\harmony-share\entry\src\main\ets\
/// domain\port\LanPorts.ets（RELAY_KIND_* / RELAY_CHANNEL_* / RELAY_ROLE_* / MOUSE_KIND_*）。
/// 三处必须一致——改任何一处都要同步另外两处，否则跨网触控板会因帧类型
/// 对不上而静默失效（历史上已踩过：改一端漏另一端）。
/// </summary>
internal static class MouseProtocol
{
    // ---- 指令帧（手机 → 电脑；同名 kind 也用于局域网 /api/mouse/latest 响应）----
    /// <summary>移动光标（dx/dy 为累计位移）</summary>
    public const string KindMove = "move";
    /// <summary>左键单击（clicks 为次数）</summary>
    public const string KindClick = "click";
    /// <summary>仅同步触控板开关状态</summary>
    public const string KindActive = "active";

    // ---- 遥控指令帧（手机 → 电脑，2026-12-16 新增）----
    /// <summary>
    /// 手机「遥控电脑」页发出的统一指令帧：一根 kind=remote，act 区分动作
    /// （move/click/right/scroll/key/text/active）。字段：seq、ts、dx、dy、clicks、scroll、
    /// text、key、mods、active、sig（对配对密钥做 HMAC-SHA256）。
    /// 为什么不再为每种动作各起一种 kind：语义键名 + 动作名集中在同一帧里，
    /// 中继一端只多一个 kind 分支，后续加动作不改路由；旧触控板 move/click/active 保持原样兼容。
    /// 手机端镜像：LanPorts.ets 的 RELAY_KIND_REMOTE 与 REMOTE_ACT_*。
    /// </summary>
    public const string KindRemote = "remote";
    public const string RemoteActMove = "move";
    public const string RemoteActClick = "click";
    public const string RemoteActRight = "right";
    public const string RemoteActScroll = "scroll";
    public const string RemoteActKey = "key";
    public const string RemoteActText = "text";
    public const string RemoteActActive = "active";
    /// <summary>长按拖动：按下左键不松开（随后由 move 帧移动光标，最后由 up 松开）</summary>
    public const string RemoteActDown = "down";
    /// <summary>长按拖动：松开左键</summary>
    public const string RemoteActUp = "up";
    /// <summary>手机查询电脑当前遥控状态（仅查询、不执行任何本机动作，用于遥控页状态机）</summary>
    public const string RemoteActPing = "ping";
    /// <summary>手机请求电脑可见顶层窗口应用列表（FR-57，2026-12-19 新增；不注入输入）</summary>
    public const string RemoteActApps = "apps";
    /// <summary>手机请求把指定窗口切到前台（FR-57，2026-12-19 新增；key 为窗口句柄十六进制）</summary>
    public const string RemoteActFocus = "focus";
    /// <summary>电脑 → 手机：应用列表回复（沿用 kind=remote，text 为紧凑 JSON，key 为 ok/fail）</summary>
    public const string RemoteActAppsResult = "apps_result";
    /// <summary>电脑 → 手机：切焦点结果（沿用 kind=remote，key 为 ok/uipi/fail，text 为应用名）</summary>
    public const string RemoteActFocusResult = "focus_result";
    /// <summary>一键回输入框请求帧（手机 → 电脑，2026-12-21）：房间级、不要求电脑开启遥控配对</summary>
    public const string KindRefocus = "refocus";
    /// <summary>手机请求电脑回到上次收到文字时的应用窗口与输入光标位置并点击聚焦（2026-12-21 一键回输入框）</summary>
    public const string RemoteActRefocus = "refocus";
    /// <summary>电脑 → 手机：回焦结果（沿用 kind=remote，key 为 ok/no_record/uipi/fail，text 为说明）</summary>
    public const string RemoteActRefocusResult = "refocus_result";

    // ---- 遥控状态回执帧（电脑 → 手机，2026-12-16 新增）----
    /// <summary>
    /// 电脑回给手机遥控页的状态：字段 state（ok/off/unpaired）、pcName、ts。
    /// 为什么不复用 pref：pref 管的是局域网/中继通道选择，与遥控开关状态无关。
    /// 手机端镜像：RemoteProtocol.ets 的 RELAY_KIND_REMOTE_STATE 与 REMOTE_STATE_*。
    /// </summary>
    public const string KindRemoteState = "remote_state";
    /// <summary>遥控已开启且已生成配对密钥</summary>
    public const string RemoteStateOk = "ok";
    /// <summary>托盘未开启「允许手机遥控这台电脑」</summary>
    public const string RemoteStateOff = "off";
    /// <summary>遥控已开启但还没有配对密钥（正常不会出现，防御性返回）</summary>
    public const string RemoteStateUnpaired = "unpaired";

    // ---- 中继配对帧（手机 ↔ 电脑，2026-12-23 中继做配对主通道）----
    /// <summary>
    /// 手机经中继请求当前遥控配对密钥（手机 → 电脑，未签名）：中继配对不再依赖 LAN 轮询。
    /// 仅托盘开启遥控时回 pair_grant，未开启时回 remote_state（off/unpaired）。
    /// </summary>
    public const string KindPairReq = "pair_req";
    /// <summary>
    /// 电脑 → 手机：当前遥控配对密钥（字段 key、pcName、ts）。
    /// 仅同一中继房间内回复，手机保存后立即用新密钥发签名心跳完成配对。
    /// </summary>
    public const string KindPairGrant = "pair_grant";

    // ---- 中继控制帧 ----
    /// <summary>通道偏好（电脑 → 手机：lan/relay）</summary>
    public const string KindPref = "pref";
    /// <summary>手机就位打招呼（手机 → 电脑，电脑收到后回一次 pref）</summary>
    public const string KindHello = "hello";
    /// <summary>对端上下线通知（中继 → 双端）</summary>
    public const string KindPeer = "peer";
    /// <summary>应用层心跳（中继 → 双端，每 30 秒，仅用于链路判活）</summary>
    public const string KindPing = "ping";

    // ---- 文字推送帧（手机 → 电脑，方案 A 推送架构）----
    /// <summary>
    /// 文字/实时帧推送（手机 → 电脑，2026-11-28 新增）。
    ///
    /// 背景：电脑端原本靠轮询手机 /api/clip/latest 接收文字，而手机进后台会被系统冻结
    /// （真机日志实证 FROZEN_AFTER_ENTER_BG），HTTP 不再应答 → 轮询全超时 →
    /// 用户表现为「边打边传完全不生效」。改为复用已在线的中继长连接主动推送。
    /// 手机端镜像常量：LanPorts.ets（RELAY_KIND_CLIP = 'clip'）。
    /// 两条投递路径（推送 / 轮询）按帧 id 去重，绝不重复注入。
    /// </summary>
    public const string KindClip = "clip";

    // ---- 电脑剪贴板自动同步帧（电脑 → 手机，2026-12-16 新增）----
    /// <summary>
    /// 电脑剪贴板自动同步（电脑 → 手机）：电脑端复制文字后，若手机未发现走局域网
    /// POST /api/clipsync，发现不到则经中继下发本帧。手机按 syncId 去重，
    /// 只保留最近 100KB 内的文本；单帧 UTF-8 序列化后不得超过中继 8192 字节上限。
    /// 字段：syncId（长整型单调递增）、text（剪贴板原文）、pcName（电脑名）、ts（毫秒时间戳）。
    /// 手机端镜像常量：LanPorts.ets（RELAY_KIND_PCSYNC = 'pcsync'）。
    /// </summary>
    public const string KindPcSync = "pcsync";

    // ---- 演示遥控帧（手机 → 电脑，2026-11-30 新增）----
    /// <summary>
    /// 演示遥控：手机当作 PPT 遥控器，中继转发一个语义键名给电脑，电脑转成真实按键。
    ///
    /// 为什么传「语义键名」而不是键码：跨端键码表不一致（ArkTS 与 Win32 VK 不同），
    /// 语义名（next/prev/start/black/exit）是唯一稳定契约；新增按键只加映射不改协议。
    /// 手机端镜像：LanPorts.ets 的 RELAY_KIND_KEY。
    /// </summary>
    public const string KindKey = "key";

    // ---- 云端到达帧（手机 → 电脑，2026-12-01 新增）----
    /// <summary>
    /// 云端文件到达通知：手机把文件传到云端成功后推一帧，电脑据此自动打开云端取件页
    /// （https://share.ailinkfree.com/t/），用户不用再手动点菜单。
    ///
    /// 为什么不再做「电脑轮询云端列表」：轮询是每用户每分钟多次云函数调用，
    /// 历史上已经把账单打过一次（页面里 LAN 轮询那段注释记着同一教训）。
    /// 走已在线的中继推一帧，云成本为 0，延迟 &lt; 1 秒。
    ///
    /// 字段：count（本批文件数）、firstName（首个文件名，用于气泡提示）、
    /// fileUrls（可选，云端下载直链数组；有它网页才能直接给「下载」按钮）。
    /// 手机端镜像：LanPorts.ets 的 RELAY_KIND_CLOUD。
    /// </summary>
    public const string KindCloud = "cloud";

    // ---- 通道值 ----
    /// <summary>局域网轮询（同网）</summary>
    public const string ChannelLan = "lan";
    /// <summary>公网中继推送（跨网）</summary>
    public const string ChannelRelay = "relay";

    // ---- 角色值（连接参数 ?role=）----
    /// <summary>电脑托盘</summary>
    // ---- 协议版本与能力协商（2026-12-06 多平台铺路）----
    //
    // 目的：同一份托盘要服务鸿蒙/Android/iOS/网页等多个客户端，
    // 而各平台能力并不一致（iOS 后台不能提供局域网 HTTP 服务）。
    // 客户端在 hello 帧里声明 {v, platform, caps}，托盘据此选择传输路径，
    // 而不是靠「猜」——这样新增平台不需要改托盘的判断逻辑。
    public const string FieldVersion = "v";
    public const string FieldPlatform = "platform";
    public const string FieldCaps = "caps";
    /// <summary>当前协议版本。客户端低于此版本仍可工作，但托盘按最小能力集处理。</summary>
    public const int ProtocolVersion = 2;
    /// <summary>能力：能提供局域网 HTTP 服务（鸿蒙/Android 前台、iOS 前台）</summary>
    public const string CapLanHttp = "lan-http";
    /// <summary>能力：能把文件上传到云端并给出分享 id（跨网投递的前提）</summary>
    public const string CapCloudShare = "cloud-share";
    /// <summary>能力：能维持长连中继（几乎所有平台都有）</summary>
    public const string CapRelay = "relay";

    public const string RolePc = "pc";
    /// <summary>手机 App</summary>
    public const string RolePhone = "phone";
}
