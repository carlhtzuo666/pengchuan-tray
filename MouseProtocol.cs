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

    // ---- 通道值 ----
    /// <summary>局域网轮询（同网）</summary>
    public const string ChannelLan = "lan";
    /// <summary>公网中继推送（跨网）</summary>
    public const string ChannelRelay = "relay";

    // ---- 角色值（连接参数 ?role=）----
    /// <summary>电脑托盘</summary>
    public const string RolePc = "pc";
    /// <summary>手机 App</summary>
    public const string RolePhone = "phone";
}
