using System;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Windows.Forms;

namespace PengchuanTray;

/// <summary>
/// 右键「发送到手机（贴传）」的信使入口（2026-11-26 新增）。
///
/// 调用方式（由 ShellIntegration 写进注册表）：
///   <c>PengchuanTray.exe --send "C:\path\file.pdf"</c>
///
/// 设计要点：**这个进程不负责上传**。它只做两件事——把路径交给已在运行的托盘，
/// 然后立刻退出。理由见 IpcBridge 的注释（单实例冲突 + 双份发现器抢组播端口）。
///
/// 托盘没在跑时的行为：**明确提示用户先启动托盘**，而不是自己偷偷起一个临时实例去上传。
/// 因为临时实例完成上传后就要退出，而它启动的 PhoneDiscovery 会占用组播端口一段时间，
/// 用户紧接着再右键第二个文件就会出现「端口被占、发现不到手机」的诡异现象。
/// </summary>
internal static class SendCommand
{
    public static async Task<int> RunAsync(string[] args)
    {
        // args[0] == "--send"，其后是要发送的文件路径（第一步只处理单个，
        // 但按数组接收，批量那一步不用改这里的签名）
        var paths = args.Skip(1)
            .Where(a => !a.StartsWith("--", StringComparison.Ordinal))
            .Where(a => !string.IsNullOrWhiteSpace(a))
            .ToArray();

        if (paths.Length == 0)
        {
            Balloon("没有收到要发送的文件路径");
            return 2;
        }

        // 过滤掉不存在的路径，并给出明确提示（避免用户以为点了没反应）
        var existing = paths.Where(File.Exists).ToArray();
        Diag($"原始 {paths.Length} 个路径，存在 {existing.Length} 个；管道={IpcBridge.CurrentPipeName}");
        if (existing.Length == 0)
        {
            Balloon($"文件不存在：{Path.GetFileName(paths[0])}");
            return 2;
        }

        var delivered = await IpcBridge.TrySendPathsAsync(existing);
        Diag($"投递结果={delivered}");
        if (delivered)
        {
            // 托盘接手：它已持有发现结果与 HTTP 客户端，上传更快且能弹进度气泡
            return 0;
        }

        // 管道不通时的自主上传（2026-11-26）：
        // 实测在部分环境（非交互式启动、不同完整性级别）下跨进程命名管道会被拒绝
        // （UnauthorizedAccessException），此时**不让功能失效**——信使自己做一次
        // 短发现 + 上传，做完就退出。相比「提示用户托盘没开」体验好得多。
        Diag("管道不可用，改为信使自主上传");
        return await UploadDirectlyAsync(existing);
    }

    /// <summary>
    /// 信使自主上传（管道不通时的路径）。做一次短促发现，找到手机后直接上传。
    /// 限制发现时长为 8 秒：右键操作必须快速给反馈，不能无限等。
    /// </summary>
    private static async Task<int> UploadDirectlyAsync(string[] paths)
    {
        try
        {
            using var discovery = new PhoneDiscovery();
            discovery.Start();
            var deadline = DateTime.UtcNow.AddSeconds(8);
            DiscoveredPhone? phone = null;
            while (DateTime.UtcNow < deadline)
            {
                phone = discovery.Current;
                if (phone is not null)
                {
                    break;
                }
                // 主动探测比等组播快得多（组播在很多 AP 上被禁用）
                await discovery.ProbeHttpAsync();
                phone = discovery.Current;
                if (phone is not null)
                {
                    break;
                }
                await Task.Delay(400);
            }
            if (phone is null)
            {
                Diag("自主上传：8 秒内未发现手机");
                ShowBalloon("发送失败", "未发现手机，请确认手机贴传已打开且与本机在同一 Wi-Fi");
                return 4;
            }

            using var client = new PhoneClient();
            foreach (var path in paths)
            {
                var name = Path.GetFileName(path);
                Diag($"自主上传开始：{name} -> {phone.Display}");
                await client.UploadAsync(phone, path);
                Diag($"自主上传完成：{name}");
            }
            // 自主上传路径不经过托盘，用户没有任何可视化反馈，必须弹气泡。
            ShowBalloon("已发送到手机",
                paths.Length == 1
                    ? $"「{Path.GetFileName(paths[0])}」已发送，在手机贴传「接收文件」里查看"
                    : $"{paths.Length} 个文件已发送，在手机贴传「接收文件」里查看");
            return 0;
        }
        catch (Exception ex)
        {
            Diag($"自主上传失败：{ex.GetType().Name}: {ex.Message}");
            ShowBalloon("发送失败", ex.Message);
            return 5;
        }
    }

    /// <summary>
    /// 信使诊断日志：写进托盘同目录 tray.log，前缀 [SEND]。
    /// 排查「右键没反应」时必须能看出信使走到了哪一步（2026-11-26 排查用）。
    /// </summary>
    private static void Diag(string message)
    {
        try
        {
            var file = Path.Combine(AppContext.BaseDirectory, "tray.log");
            File.AppendAllText(file,
                $"{DateTime.Now:HH:mm:ss.fff} [SEND] {message}{Environment.NewLine}");
        }
        catch
        {
            // 日志失败不影响主流程
        }
    }

    /// <summary>
    /// 托盘不在时的用户反馈：临时挂一个托盘图标弹气泡，约 4 秒后自动清理。
    ///
    /// 为什么需要它：从资源管理器右键触发时**没有控制台窗口**，
    /// 只写日志/Console.Error 用户完全看不到；而弹 MessageBox 又会打断当前工作。
    /// 临时 NotifyIcon 气泡是 Windows 上最贴合「外壳一次性操作」的反馈方式。
    /// </summary>
    private static void ShowBalloon(string title, string text)
    {
        try
        {
            using var icon = new NotifyIcon
            {
                Icon = SystemIcons.Information,
                Visible = true,
                BalloonTipTitle = title,
                // 气泡正文有长度上限，超长会被截断，这里主动压到 240 字符
                BalloonTipText = text.Length > 240 ? text.Substring(0, 240) : text
            };
            icon.ShowBalloonTip(4000);
            // 保持图标存活到气泡消失，否则气泡会瞬间消失
            Thread.Sleep(4200);
        }
        catch
        {
            // 气泡失败不影响功能（日志里仍有记录）
            Balloon(text);
        }
    }

    /// <summary>
    /// 无 UI 场景的兜底输出（控制台 / 日志）。
    /// </summary>
    private static void Balloon(string message)
    {
        try
        {
            Console.Error.WriteLine(message);
        }
        catch
        {
            // 无控制台时忽略
        }
    }
}
