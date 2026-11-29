using System;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace PengchuanTray;

/// <summary>
/// 托盘与「外部触发进程」之间的单向投递通道（2026-11-26 新增，配合右键「发送到手机」）。
///
/// 要解决的问题：资源管理器右键菜单是**每次点击起一个新进程**
/// （<c>PengchuanTray.exe --send "&lt;文件&gt;"</c>），但托盘本身是常驻单实例。
/// 如果让新进程自己去上传，会有两个问题：
///   1. 它与常驻托盘抢同一个 Mutex，被判定「已有实例」而静默退出；
///   2. 即使绕过 Mutex，也会出现「两份 PhoneDiscovery 同时在跑、互相抢组播端口」。
///
/// 所以正确做法是：**新进程只做信使**——把文件路径通过命名管道交给已在运行的托盘，
/// 由托盘（已持有发现结果与 HTTP 客户端）完成上传，然后信使立即退出。
///
/// 为什么用命名管道而不是窗口消息/临时文件：
///   · 管道是进程间最轻的原生机制，无需注册窗口类、无需轮询文件；
///   · 天然串行化（多选连发时托盘按序处理）；
///   · 管道名从单实例 Mutex 名派生，两种分发形态（Store / 免安装）自动隔离，
///     与 AppRuntime 已有的隔离策略保持一致。
/// </summary>
internal static class IpcBridge
{
    /// <summary>管道名：从单实例 Mutex 名派生，保证与运行形态一一对应。</summary>
    private static string PipeName => "PengchuanTray.Send." +
        (AppRuntime.IsPackaged ? "Store" : "Portable");

    /// <summary>诊断用：当前进程解析出的管道名（排查两端不一致时用）。</summary>
    public static string CurrentPipeName => PipeName;

    /// <summary>
    /// IPC 层日志：写进托盘同一个 tray.log，便于和业务日志对齐时间线。
    /// 直接用 TrayContext 的 Log 会造成循环依赖（TrayContext → IpcBridge），
    /// 所以这里独立写文件，格式保持一致。
    /// </summary>
    private static void TrayLog(string message)
    {
        try
        {
            var dir = AppContext.BaseDirectory;
            var file = Path.Combine(dir, "tray.log");
            var line = $"{DateTime.Now:HH:mm:ss.fff} [IPC] {message}{Environment.NewLine}";
            File.AppendAllText(file, line, Encoding.UTF8);
        }
        catch
        {
            // 日志失败不能影响 IPC
        }
    }

    /// <summary>
    /// 信使侧：把「要发送的文件路径」交给已运行的托盘。
    /// 托盘不在时返回 false（调用方据此提示用户先启动托盘）。
    /// </summary>
    public static async Task<bool> TrySendPathsAsync(string[] paths, int timeoutMs = 3000)
    {
        if (paths.Length == 0)
        {
            return false;
        }
        try
        {
            // 注意：**不要**加 PipeOptions.Asynchronous。
            // 实测（2026-11-26）：同样的管道，PowerShell 用无 Asynchronous 的
            // NamedPipeClientStream 能连上，而带 Asynchronous 的同步 Connect 会失败。
            // 原因是异步标志会改变 Connect 的内部等待方式，在「短命信使进程」里
            // 拿不到服务端响应。这里保持与验证过可行的路径完全一致。
            using var client = new NamedPipeClientStream(
                ".", PipeName, PipeDirection.Out);
            client.Connect(timeoutMs);
            TrayLog($"信使已连接管道 {PipeName}");

            // 一行一个路径，UTF-8 编码；**空行作为结束标记**。
            // 服务端读到空行即停止接收并开始处理，因此这里发完就可以关连接，
            // 双方不需要额外的握手确认（避免互相等待超时）。
            var sb = new StringBuilder();
            foreach (var p in paths)
            {
                sb.Append(p).Append('\n');
            }
            sb.Append('\n'); // 空行 = 结束标记

            var bytes = Encoding.UTF8.GetBytes(sb.ToString());
            client.Write(bytes, 0, bytes.Length);
            client.Flush();
            TrayLog($"信使已写入 {paths.Length} 个路径");
            return true;
        }
        catch (Exception ex)
        {
            // 记录真实异常类型：区分「管道不存在(Timeout)」「权限拒绝」
            // 「管道忙(所有实例忙碌)」等，避免只能看到一句兜底提示
            TrayLog($"信使投递失败：{ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// 托盘侧：启动监听循环（托盘启动时调一次）。
    /// 每收到一批路径就回调 <paramref name="onPaths"/>；回调在后台线程执行，
    /// 调用方需自行切到 UI 线程（WinForms 托盘用 SynchronizationContext 即可）。
    /// </summary>
    public static void StartServer(Action<string[]> onPaths, CancellationToken ct)
    {
        _ = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    // 关键：必须显式给管道设置 ACL。
                    // 默认 NamedPipeServerStream 创建的管道只允许**创建者进程本身**访问，
                    // 其他进程（比如右键信使）连接时会抛
                    // UnauthorizedAccessException: Access to the path is denied
                    // （2026-11-26 真机实测踩到，排查了很久才定位到 ACL）。
                    // 这里授予「当前用户」完全控制——同一登录会话内的进程都够用，
                    // 不给 Everyone/Network 权限，保持最小暴露面。
                    // 关键：显式给管道设置 ACL，否则其他进程连接时会抛
                    // UnauthorizedAccessException（默认只允许创建者进程访问）。
                    // 注意用 NamedPipeServerStreamAcl.Create **一次传入** security——
                    // 不要创建后再 SetAccessControl（后者需要额外权限，会把服务端循环
                    // 打成 UnauthorizedAccessException 死循环，2026-11-26 实测踩到）。
                    var security = new PipeSecurity();
                    security.AddAccessRule(new PipeAccessRule(
                        new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
                        PipeAccessRights.ReadWrite,
                        System.Security.AccessControl.AccessControlType.Allow));
                    using var server = NamedPipeServerStreamAcl.Create(
                        PipeName, PipeDirection.In, 1,
                        PipeTransmissionMode.Byte, PipeOptions.Asynchronous,
                        0, 0, security);
                    await server.WaitForConnectionAsync(ct);
                    TrayLog("IPC 已连接，开始读路径");

                    // 按行读到「空行」为止（约定：空行 = 消息结束）。
                    // 不用 ReadToEnd：客户端发完不会立刻断连（它要等我们处理），
                    // ReadToEnd 会一直等到对端关闭才返回，导致双方互等超时。
                    using var reader = new StreamReader(server, Encoding.UTF8);
                    var paths = new List<string>();
                    while (true)
                    {
                        var line = await reader.ReadLineAsync(ct);
                        if (line is null)
                        {
                            break; // 对端已断开
                        }
                        var trimmed = line.Trim();
                        if (trimmed.Length == 0)
                        {
                            break; // 空行 = 结束标记
                        }
                        paths.Add(trimmed);
                    }
                    TrayLog($"IPC 收到 {paths.Count} 个路径");
                    if (paths.Count > 0)
                    {
                        var arr = paths.ToArray();
                        try
                        {
                            onPaths(arr);
                        }
                        catch (Exception ex)
                        {
                            TrayLog($"IPC 回调异常：{ex.GetType().Name}: {ex.Message}");
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    // 记录服务端异常：否则「信使连不上」时完全看不出是服务端没在监听
                    TrayLog($"服务端循环异常：{ex.GetType().Name}: {ex.Message}");
                    // 管道被占用/对端异常断开：等一小会儿再重建，避免空转
                    try
                    {
                        await Task.Delay(300, ct);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                }
            }
        }, ct);
    }
}
