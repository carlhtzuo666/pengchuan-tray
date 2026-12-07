using System;

namespace PengchuanTray;

/// <summary>
/// 投递新鲜度闸门（2026-12-06 用户要求）。
///
/// 要治的问题：托盘离线、手机被系统冻结、或换网期间，手机端队列里会堆积一批
/// 「当时就没传成功」的文字与文件投递帧。旧的补偿重放 / 轮询逻辑会在重新连上后
/// 把它们逐条补投进电脑当前输入框 —— 对用户来说这些已经是垃圾信息，
/// 他要的是「当时就传成功」，而不是十分钟后突然冒出一堆旧内容。
///
/// 因此统一规定：帧从**手机端创建时刻**算起，超过窗口（默认 30 秒）仍未送达，
/// 就只 ack 作废，不再补投、不再重新下载。
///
/// 时间基准：手机端 ClipItem 同时带 ts（Date.now() 毫秒）与 id（毫秒时间戳，
/// 同毫秒碰撞时 +1），两者都是毫秒；ts 缺失时用 id 兜底，精度足够。
/// 手机端 ack 只把 delivered 置真、不删除记录，所以作废不影响「回看 / 重发」。
/// </summary>
internal static class DeliveryFreshness
{
    /// <summary>默认窗口：30 秒（用户明确要求的数值）。</summary>
    internal const int DefaultWindowMs = 30_000;

    /// <summary>
    /// 帧年龄（毫秒）。
    ///
    /// 手机时钟超前会算出负值：一律夹到 0，按「刚发生」处理 —— 宁可不丢，
    /// 也不能因为两台设备时钟差几十秒就把用户刚发的内容误判成垃圾。
    /// </summary>
    internal static long AgeMs(long stampMs, long nowMs)
    {
        if (stampMs <= 0)
        {
            return 0; // 没有时间基准：当作最新，交给既有去重逻辑处理
        }
        var age = nowMs - stampMs;
        return age > 0 ? age : 0;
    }

    /// <summary>
    /// 是否已过期。
    /// windowMs &lt;= 0 表示闸门关闭（永远不过期），用于回滚到旧的补投行为。
    /// </summary>
    internal static bool IsStale(long stampMs, long nowMs, int windowMs)
    {
        if (windowMs <= 0)
        {
            return false;
        }
        return AgeMs(stampMs, nowMs) > windowMs;
    }

    /// <summary>取 HTTP 帧的时间基准：优先 ts，缺失时退回 id（手机端 id 即毫秒时间戳）。</summary>
    internal static long StampOf(RemoteClip clip) => clip.Ts > 0 ? clip.Ts : clip.Id;

    /// <summary>取中继帧的时间基准：relay 只下发 clipId，而 clipId 就是手机端毫秒时间戳。</summary>
    internal static long StampOf(RelayClip clip) => clip.Id;
}
