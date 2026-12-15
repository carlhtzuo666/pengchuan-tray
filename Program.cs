using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace PengchuanTray;

/// <summary>
/// 应用入口：单实例 + 托盘常驻。
/// 另提供 <c>--probe &lt;秒数&gt;</c> 调试模式：只做 mDNS 发现并把结果写到 probe.json 后退出，
/// 便于在没有界面的环境下验证局域网发现逻辑。
/// 启动异常写入 startup.log（同目录），便于无控制台时排查。
/// </summary>
internal static class Program
{
    private static Mutex? _singleInstance;

    /// <summary>
    /// 本进程是否带 MSIX 包标识（打包版返回 true；开发版 dotnet 启动返回 false）。
    /// 15700 = APPMODEL_ERROR_NO_PACKAGE。
    /// </summary>
    private static bool IsPackaged()
    {
        try
        {
            var length = 0;
            var rc = GetCurrentPackageFullName(ref length, null);
            return rc != 15700;
        }
        catch
        {
            // 老系统没有该 API：按「未打包」处理即可
            return false;
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetCurrentPackageFullName(ref int packageFullNameLength, System.Text.StringBuilder? packageFullName);

    private static void Log(string message)
    {
        try
        {
            // 日志走 AppSettings.DataDirectory()：MSIX 形态下安装目录只读，
            // 直接写 AppContext.BaseDirectory 会抛异常（已被 catch 吞掉，表现为"日志消失"）。
            File.AppendAllText(
                Path.Combine(AppSettings.DataDirectory(), "startup.log"),
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}");
        }
        catch
        {
            // 日志失败不影响主流程
        }
    }

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            Log($"start args=[{string.Join(' ', args)}] base={AppContext.BaseDirectory}");

            // 排查开关：强制走 mDNS 降级单播模式，用于验证「5353 抢不到」时的兜底路径
            if (args.Any(a => a.Equals("--force-unicast", StringComparison.OrdinalIgnoreCase)))
            {
                MdnsClient.ForceUnicastForTesting = true;
                Log("--force-unicast：强制 mDNS 单播降级模式");
            }

            if (args.Length > 0 && args[0] == "--probe")
            {
                return ProbeCommand.Run(args);
            }

            // 右键菜单安装/卸载（2026-11-27）：同样在单实例判定之前分流，
            // 因为这两个操作只是一次性改注册表，不需要托盘在跑，也不该被
            // 「已有实例」挡掉（用户很可能先装菜单再开托盘）。
            if (args.Length > 0 &&
                (args[0] == "--install-shell" || args[0] == "--uninstall-shell"))
            {
                var isInstall = args[0] == "--install-shell";
                var r = isInstall ? ShellIntegration.Install() : ShellIntegration.Uninstall();
                Console.WriteLine(r.Message);
                return r.Ok ? 0 : 1;
            }

            // 右键「发送到手机」的信使模式（2026-11-26）：
            // 必须在**单实例判定之前**分流——信使进程本来就该是第二个进程，
            // 走单实例逻辑会被判「已有实例」而静默退出（用户表现为点了右键没反应）。
            if (args.Length > 0 && args[0] == "--send")
            {
                return SendCommand.RunAsync(args).GetAwaiter().GetResult();
            }

            // 右键「发到附近设备（LocalSend）」的信使模式（2026-12-13）：
            // 同样必须在单实例判定之前分流，否则第二个进程会被判「已有实例」而静默退出。
            if (args.Length > 0 && args[0] == "--localsend-send")
            {
                return LocalSend.LocalSendSendCommand.Run(args.Skip(1).ToArray());
            }

            // 重复实例让位（2026-12-07 修）：
            // 这段原本用来让「开发实例」给「MSIX 打包实例」让路，判据是
            // GetProcessesByName("PengchuanTray").Length > 0 —— **它把自己也算进去了**，
            // 于是任何非打包（绿色/开发）实例启动 3 秒后必然判定「打包版在跑」并退出。
            // 现在已改为只发绿色单版本（不再有 MSIX），这段让步逻辑既无必要也有害，
            // 改为「排除自身」的正确判据：真有另一个同名进程时才退出。
            if (!IsPackaged() && !args.Any(a => a.Equals("--allow-dev", StringComparison.OrdinalIgnoreCase)))
            {
                var self = Environment.ProcessId;
                var currentExe = Environment.ProcessPath ?? string.Empty;
                var others = Process.GetProcessesByName("PengchuanTray")
                    .Where(p => p.Id != self)
                    .ToList();
                if (others.Count > 0)
                {
                    // 同名但不同路径 = 另一个安装副本（典型：旧版本仍由旧的登录自启任务拉起）。
                    // 它先占住进程名时，新版本的每次启动都会在这里静默退出，用户表现为
                    // 「双击没反应 / 托盘又打不开了」（2026-12-15 真实故障：计划任务指向
                    // D:\outputs\release-smoke\PengchuanTray.exe 的旧 0.4.3）。
                    // 同路径多实例（启动文件夹 + 计划任务同时触发）仍按原逻辑静默让位；
                    // 不同路径时由当前新启动的版本结束旧副本并接管。
                    var replaced = 0;
                    foreach (var other in others)
                    {
                        string? otherPath = null;
                        try
                        {
                            otherPath = other.MainModule?.FileName;
                        }
                        catch
                        {
                            // 取不到路径时保守按「同路径」处理，避免误杀
                        }
                        if (string.IsNullOrEmpty(otherPath) ||
                            string.Equals(otherPath, currentExe, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }
                        Log($"发现另一路径的托盘实例 pid={other.Id} path={otherPath}，尝试结束旧副本");
                        try
                        {
                            other.Kill();
                            other.WaitForExit(3000);
                            replaced++;
                        }
                        catch (Exception ex)
                        {
                            Log($"结束旧副本失败：{ex.Message}");
                        }
                    }
                    var remaining = Process.GetProcessesByName("PengchuanTray")
                        .Count(p => p.Id != self);
                    if (remaining > 0)
                    {
                        Log($"已有一个托盘实例在运行（另有 {remaining} 个），本次启动退出");
                        return 0;
                    }
                    if (replaced > 0)
                    {
                        Log($"已结束 {replaced} 个旧路径实例，由当前版本继续启动");
                    }
                }
            }

            // 单实例判定的正确做法：
            // 不能用 `new Mutex(true, name, out isFirst)` 的 isFirst 判断——isFirst 只表示
            // 「互斥体对象是否本次创建」，与「锁是否被占用」是两件事。托盘上次异常退出
            // （被强杀、EDR 结束进程）时互斥体内核对象可能短暂残留，此后每次启动 isFirst
            // 都是 false，程序直接「another instance is running」静默退出，用户表现为
            // 「双击没反应、托盘再也起不来」（2026-11-16 真机复现：日志连刷两条
            //  another instance is running，而 Get-Process 查不到任何 PengchuanTray 进程）。
            //
            // 正确语义：先尝试**实际获取锁**（WaitOne 短超时），拿到才是唯一实例；
            // 拿不到说明真有一个活着的实例持有锁。
            _singleInstance = new Mutex(false, AppRuntime.MutexName);
            var acquired = false;
            try
            {
                acquired = _singleInstance.WaitOne(TimeSpan.FromMilliseconds(200), false);
            }
            catch (AbandonedMutexException)
            {
                // 上一个持有者异常死亡：系统把互斥体标记为已放弃，此时我们**拿到了**锁
                acquired = true;
            }
            if (!acquired)
            {
                // 开机自启可能由「启动文件夹 + 计划任务 + Run 键」同时触发；
                // 多实例时静默退出，避免弹窗打扰用户，只保留第一个托盘实例。
                Log("another instance is running, exit silently");
                return 0;
            }

            InitializeWinForms();
            Log("winforms initialized");
            RegisterRestartOnUpdate();
            using var context = new TrayContext();
            Current = context;
            Log("tray context created");
            // 消息泵启动后才存在 SynchronizationContext：首个 Idle 即表示泵已在跑，
            // 中继回调要靠它把指令封送回 UI 线程（否则 Post 到 null 会静默丢帧）。
            Application.Idle += OnFirstIdleMarkPumpReady;
            Application.Run(context);
            Log("application exited");
            return 0;
        }
        catch (Exception ex)
        {
            Log("FATAL " + ex);
            MessageBox.Show($"贴传托盘助手启动失败：{ex.Message}", "贴传",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
        finally
        {
            // 正常退出时释放并销毁互斥体：让下一次启动能立刻拿到锁。
            // 异常/被强杀时系统会把互斥体标记为 Abandoned，下次启动由
            // AbandonedMutexException 分支接管，同样能恢复。
            try
            {
                if (_singleInstance is not null)
                {
                    try
                    {
                        _singleInstance.ReleaseMutex();
                    }
                    catch (ApplicationException)
                    {
                        // 本进程并不持有锁（启动即退出分支），忽略
                    }
                    _singleInstance.Dispose();
                    _singleInstance = null;
                }
            }
            catch
            {
                // 释放失败不应影响退出码
            }
        }
    }

    /// <summary>首个 Idle：消息泵已就绪，把 UI 上下文交给托盘上下文（只执行一次）</summary>
    private static void OnFirstIdleMarkPumpReady(object? sender, EventArgs e)
    {
        Application.Idle -= OnFirstIdleMarkPumpReady;
        if (Current is not null)
        {
            Current.MarkPumpReady();
        }
    }

    /// <summary>当前托盘上下文（供 Idle 回调访问）</summary>
    private static TrayContext? Current;

    /// <summary>
    /// 注册「应用因更新/系统更新被关闭后自动重启」。
    ///
    /// 为什么 MSIX 版必须加：Microsoft Store 自动更新时会关闭正在运行的应用。
    /// 不注册这个，用户更新完会发现托盘不见了，必须手动再打开一次——
    /// 官方文档明确要求：想让应用在更新后续命，每个需要重启的进程都要调用
    /// RegisterApplicationRestart（并在收到 WM_QUERYENDSESSION 时可再次调用以更新命令行）。
    ///
    /// 时机很关键：实测在 Application.Run 之前直接调用会返回 false，
    /// 因为此时进程还没有消息泵/顶层窗口。改为挂在 Application.Idle 上，
    /// 等消息循环跑起来、NotifyIcon 也已创建后再注册，并且只执行一次。
    /// </summary>
    private static void RegisterRestartOnUpdate()
    {
        Application.Idle += OnFirstIdleRegisterRestart;
    }

    private static void OnFirstIdleRegisterRestart(object? sender, EventArgs e)
    {
        Application.Idle -= OnFirstIdleRegisterRestart;
        try
        {
            var ok = RegisterApplicationRestart(null, 0);
            if (ok)
            {
                Log("RegisterApplicationRestart ok");
            }
            else
            {
                var err = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
                Log($"RegisterApplicationRestart failed, lastError={err}");
            }
        }
        catch (Exception ex)
        {
            Log("RegisterApplicationRestart threw: " + ex.Message);
        }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern bool RegisterApplicationRestart(string? pwzCommandline, int dwFlags);

    /// <summary>DPI_AWARENESS_CONTEXT_UNAWARE = -1：与 Windows 输入系统同一坐标空间</summary>
    private static readonly IntPtr DPI_AWARENESS_CONTEXT_UNAWARE = new(-1);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr dpiContext);

    /// <summary>
    /// WinForms 初始化。
    /// 单文件发布时 WinForms 的 EnableVisualStyles 偶尔取不到程序清单
    /// （Assembly.Location 为空 → 打开清单文件流失败），会让托盘助手整个起不来。
    /// 这里对初始化做降级：清单取不到就退回手工设置 DPI 感知，保证托盘仍能起来。
    ///
    /// **DPI 必须在 ApplicationConfiguration.Initialize() 之前强制设为 Unaware**：
    /// 该 Initialize() 内部会按「项目属性/应用清单」配置 DPI（默认 PerMonitorV2），
    /// 而 SetHighDpiMode 只在「尚未决定 DPI 上下文」时有效——放在 Initialize() 之后
    /// 调用会被忽略（真机实测：程序报屏幕 1920x1200 物理尺寸，而注入侧要求
    /// 1280x800 逻辑尺寸，两者错位导致 SetCursorPos 失败、光标完全不动）。
    /// 另注：以 `dotnet PengchuanTray.dll` 方式启动时，app.manifest 属于 dotnet.exe
    /// 宿主而非本程序，清单里的 dpiAwareness 不会生效，所以只能靠这里设。
    /// </summary>
    private static void InitializeWinForms()
    {
        // 1) 最早期把线程 DPI 上下文钉成 Unaware（比 SetHighDpiMode 更底层、更可靠）
        try
        {
            SetThreadDpiAwarenessContext(DPI_AWARENESS_CONTEXT_UNAWARE);
        }
        catch
        {
            // 老系统没有该 API：继续走后面的 SetHighDpiMode
        }

        // 2) 再显式声明 WinForms 的 DPI 模式（必须早于任何窗口/控件创建）
        try { Application.SetHighDpiMode(HighDpiMode.DpiUnaware); } catch { }

        try
        {
            ApplicationConfiguration.Initialize();
            return;
        }
        catch (Exception ex)
        {
            Log("ApplicationConfiguration.Initialize failed: " + ex.Message);
        }

        try { Application.EnableVisualStyles(); } catch { }
        try { Application.SetCompatibleTextRenderingDefault(false); } catch { }
    }
}
