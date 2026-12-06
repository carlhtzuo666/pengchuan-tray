using System;
using System.Threading;
using System.Threading.Tasks;

namespace PengchuanTray;

/// <summary>
/// 文件获取通道抽象（2026-12-06 多平台铺路）。
///
/// 为什么需要它：原先「手机发来文件」只有一条路——回连手机局域网 HTTP 取文件，
/// 于是跨网必失败（TC-028/TC-031），接 Android/iOS 时还要再加分支。
/// 抽象之后托盘只认「按优先级排列的若干条通道」，每条自己判断能否用、自己取文件：
///
///   局域网 HTTP（快、不耗流量） → 云端分享（跨网、iOS 后台唯一可行路径） → 未来可加中继分块
///
/// 新增平台只需实现自己的通道并注册，托盘主流程不用改。
/// </summary>
public interface IFileSource
{
    /// <summary>通道名（写日志用，如 "lan" / "cloud"）</summary>
    string Name { get; }

    /// <summary>
    /// 尝试用本通道投递这一批文件。返回 true 表示**已经取到文件并完成落地/粘贴**。
    ///
    /// 实现约定：
    ///   · 返回 false 表示本通道不可用或取不到，调用方会继续试下一个通道；
    ///   · 抛异常视为本通道失败，调用方同样继续下一个（不要在这里吞掉致命错误）；
    ///   · 超时应由实现自己控制，且**有后续通道时要短**（避免用户长时间无反馈）。
    /// </summary>
    Task<bool> TryDeliverAsync(RelayClip clip, CancellationToken ct);
}

/// <summary>
/// 通道选择器：按注册顺序尝试，第一个成功的通道胜出。
///
/// 顺序由调用方决定，典型是「局域网 → 云端」：同网走局域网更快且不耗云端额度，
/// 跨网时局域网会快速失败（实现里限制超时）再落到云端。
/// </summary>
public sealed class FileSourceChain
{
    private readonly IFileSource[] _sources;
    private readonly Action<string> _log;

    public FileSourceChain(Action<string> log, params IFileSource[] sources)
    {
        _log = log;
        _sources = sources;
    }

    /// <summary>依次尝试各通道；任一成功即返回 true。全部失败返回 false。</summary>
    public async Task<bool> DeliverAsync(RelayClip clip, CancellationToken ct)
    {
        // 端到端耗时埋点（2026-12-06 延迟优化）：用户反馈跨网图片要 5-6 秒，
        // 必须能一眼看出时间花在哪一段（局域网白等 / 云端解析 / 下载）。
        var chainStart = System.Diagnostics.Stopwatch.GetTimestamp();
        foreach (var source in _sources)
        {
            ct.ThrowIfCancellationRequested();
            var oneStart = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                _log($"[投递通道] 尝试 {source.Name} id={clip.Id}");
                if (await source.TryDeliverAsync(clip, ct))
                {
                    var totalMs = ElapsedMs(chainStart);
                    _log($"[投递通道] {source.Name} 成功 id={clip.Id} "
                        + $"本段={ElapsedMs(oneStart)}ms 端到端={totalMs}ms");
                    return true;
                }
                _log($"[投递通道] {source.Name} 未取到，换下一个 id={clip.Id} 本段={ElapsedMs(oneStart)}ms");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // 单通道失败不应中断整条链（跨网时局域网超时就是常态）
                _log($"[投递通道] {source.Name} 异常，换下一个 id={clip.Id} "
                    + $"本段={ElapsedMs(oneStart)}ms：{ex.GetType().Name}: {ex.Message}");
            }
        }
        _log($"[投递通道] 全部通道失败 id={clip.Id} 端到端={ElapsedMs(chainStart)}ms");
        return false;
    }

    /// <summary>从某个时间戳到现在的毫秒数（Stopwatch 时间戳，避免系统时钟跳变）</summary>
    private static long ElapsedMs(long sinceTimestamp)
        => (long)System.Diagnostics.Stopwatch.GetElapsedTime(sinceTimestamp).TotalMilliseconds;
}
