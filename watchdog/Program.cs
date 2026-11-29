using System.Diagnostics;

namespace PengchuanWatchdog;

/// <summary>
/// 贴传托盘看门狗：事件驱动保活，空闲零 CPU、零定时轮询。
///
/// 设计要点（严格遵循用户 §16「禁止周期性强制拉起」规范）：
///   · **完全事件驱动**：只在被监视的目标进程**真正退出**后才动作，
///     中间用 Process.WaitForExit() 阻塞等待（内核事件，不消耗 CPU）；
///   · **不做定时轮询**：没有任何 Timer / Sleep 循环，不周期唤醒；
///   · **区分主动退出与崩溃**：托盘正常退出会写 quit-intent.marker；
///     看到该标记就退出看门狗自身，不再拉起（用户点「退出」要能真正退出）；
///   · **崩溃退避**：短时间内反复崩溃时指数退避（1s→60s 封顶），避免
///     「崩溃-重启-再崩溃」把机器拖死（这是保活脚本最危险的反模式）；
///   · **自身单实例**：同名互斥体，避免多个看门狗互相拉起。
///
/// 用法：PengchuanWatchdog.exe --target &lt;dll路径&gt; [--host &lt;dotnet路径&gt;]
/// </summary>
internal static class Program
{
    /// <summary>崩溃退避上限（毫秒）：连续崩溃时最多等这么久再拉起</summary>
    private const int MaxBackoffMs = 60_000;

    /// <summary>判定「短时间内反复崩溃」的窗口（毫秒）：该窗口内退出视为崩溃循环</summary>
    private const int CrashWindowMs = 120_000;

    private static void Main(string[] args)
    {
        var target = ReadOption(args, "--target");
        var host = ReadOption(args, "--host") ?? FindDotnet();
        var workingDir = ReadOption(args, "--working-dir");

        if (string.IsNullOrWhiteSpace(target) || !File.Exists(target))
        {
            Log($"目标不存在：{target}");
            return;
        }
        if (host is null || !File.Exists(host))
        {
            Log($"找不到 dotnet 宿主：{host}");
            return;
        }

        // 看门狗自身单实例：用 WaitOne 实抢锁，不用 createdNew（见托盘同款教训）
        using var single = new Mutex(false, @"Local\PengchuanTrayWatchdog.SingleInstance");
        var acquired = false;
        try
        {
            acquired = single.WaitOne(TimeSpan.FromMilliseconds(200), false);
        }
        catch (AbandonedMutexException)
        {
            acquired = true;
        }
        if (!acquired)
        {
            Log("已有看门狗实例在运行，本实例退出");
            return;
        }

        try
        {
            RunLoop(host, target, workingDir);
        }
        finally
        {
            try
            {
                single.ReleaseMutex();
            }
            catch (ApplicationException)
            {
                // 未持有时忽略
            }
        }
    }

    /// <summary>
    /// 主循环：启动托盘 → 阻塞等待其退出（内核事件，不耗 CPU）→ 判断是否该拉起。
    /// 整个循环只有「等待进程退出」这一个阻塞点，没有定时器。
    /// </summary>
    private static void RunLoop(string host, string target, string? workingDir)
    {
        var intentPath = ResolveIntentPath(target);
        var backoffMs = 1000;
        var lastStartAt = DateTime.UtcNow;

        while (true)
        {
            // 启动前清掉上一轮的「主动退出」标记：否则本轮会被误判为用户主动退出
            TryDelete(intentPath);

            var psi = new ProcessStartInfo(host)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = workingDir ?? Path.GetDirectoryName(target) ?? AppContext.BaseDirectory
            };
            psi.ArgumentList.Add(target);

            Process? child;
            try
            {
                child = Process.Start(psi);
            }
            catch (Exception ex)
            {
                // 启动失败（被 EDR 拦、宿主缺失等）：退避后重试，但要记日志
                Log($"启动托盘失败：{ex.Message}");
                Thread.Sleep(backoffMs);
                backoffMs = Math.Min(backoffMs * 2, MaxBackoffMs);
                continue;
            }

            if (child is null)
            {
                Log("启动托盘返回 null");
                Thread.Sleep(backoffMs);
                backoffMs = Math.Min(backoffMs * 2, MaxBackoffMs);
                continue;
            }

            lastStartAt = DateTime.UtcNow;
            Log($"托盘已启动 pid={child.Id}，等待其退出…");

            // ★ 唯一阻塞点：内核对象等待，进程存活期间零 CPU 占用
            child.WaitForExit();
            var exitCode = child.ExitCode;
            child.Dispose();

            // 用户主动退出：托盘写了意图标记 → 看门狗也跟着退出，不再拉起
            if (File.Exists(intentPath))
            {
                TryDelete(intentPath);
                Log($"检测到主动退出标记（exitCode={exitCode}），看门狗退出");
                return;
            }

            // 崩溃判断：短窗口内反复退出才退避，偶发一次立即重启（用户无感）
            var ranMs = (int)(DateTime.UtcNow - lastStartAt).TotalMilliseconds;
            if (ranMs < CrashWindowMs)
            {
                Log($"托盘异常退出 exitCode={exitCode} 运行仅 {ranMs}ms，{backoffMs}ms 后重启");
                Thread.Sleep(backoffMs);
                backoffMs = Math.Min(backoffMs * 2, MaxBackoffMs);
            }
            else
            {
                // 稳定运行过一段时间才退出：当作偶发故障，立即重启并重置退避
                Log($"托盘退出 exitCode={exitCode}（已稳定运行 {ranMs}ms），立即重启");
                backoffMs = 1000;
            }
        }
    }

    /// <summary>
    /// 意图标记路径：必须与托盘 ExitApp 写入的路径一致。
    /// 托盘用 AppSettings.DataDirectory()，这里按同规则推导（MSIX 用 LocalApplicationData）。
    /// </summary>
    private static string ResolveIntentPath(string targetDll)
    {
        var baseDir = Path.GetDirectoryName(targetDll) ?? AppContext.BaseDirectory;
        // 与 AppSettings.DataDirectory() 保持一致的优先级：先在 exe 目录试写，失败退 LocalAppData
        try
        {
            var probe = Path.Combine(baseDir, ".write-test");
            File.WriteAllText(probe, "x");
            File.Delete(probe);
            return Path.Combine(baseDir, "quit-intent.marker");
        }
        catch
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "PengchuanTray");
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "quit-intent.marker");
        }
    }

    /// <summary>
    /// 探测 dotnet 宿主：先扫 PATH（等价 `where dotnet`），再查机器级安装目录。
    ///
    /// 2026-11-18 修正：原实现把开发机专属路径 D:\dotnet-sdk\dotnet.exe 放在候选首位，
    /// 换机器后该路径不存在、探测顺序也被掩盖。生产代码里不写任何开发机绝对路径——
    /// 真正的启动入口（计划任务 / start-tray-watchdog.cmd）本就通过 --host 显式传入，
    /// 本方法只在漏传时兜底。
    /// </summary>
    private static string? FindDotnet()
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(dir.Trim(), "dotnet.exe");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }
        var machineWide = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "dotnet.exe");
        return File.Exists(machineWide) ? machineWide : null;
    }

    private static string? ReadOption(string[] args, string name)
    {
        var i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // 删除失败忽略
        }
    }

    private static void Log(string message)
    {
        try
        {
            File.AppendAllText(
                Path.Combine(AppContext.BaseDirectory, "watchdog.log"),
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}");
        }
        catch
        {
            // 日志失败不影响保活
        }
    }
}
