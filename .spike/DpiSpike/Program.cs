using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows.Forms;

namespace DpiSpike;

/// <summary>
/// FR-61 屏幕批注 · 150% DPI Spike 入口。
/// 用法：DpiSpike probe|route-a|route-b [--out &lt;输出目录&gt;]
///   probe   ：只读探测当前线程（Unaware）与独立 PerMonitorV2 线程的 DPI 度量
///   route-a ：专用 STA 线程切 PerMonitorV2 承载全屏遮罩（进程保持 Unaware）
///   route-b ：遮罩留在 Unaware 逻辑坐标，物理像素捕获与核对走独立 PerMonitorV2 线程
/// </summary>
internal static class Program
{
    private static string _outDir = "";
    private static volatile bool _routeBFinished;

    [STAThread]
    private static int Main(string[] args)
    {
        string mode = "probe";
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--out" && i + 1 < args.Length) { _outDir = args[i + 1]; i++; }
            else if (!args[i].StartsWith("--")) mode = args[i];
        }
        if (string.IsNullOrWhiteSpace(_outDir)) _outDir = Path.Combine(AppContext.BaseDirectory, "out");
        Directory.CreateDirectory(_outDir);

        Console.WriteLine("[DpiSpike] 模式=" + mode + " 输出=" + _outDir);
        Console.WriteLine("[DpiSpike] 进程清单 Unaware，当前线程=" + Native.ThreadContextText());
        bool setUnaware = Native.SetProcessDpiAwarenessContext(Native.ContextUnaware);
        Console.WriteLine("[DpiSpike] 再次 SetProcessDpiAwarenessContext(UNAWARE)=" + setUnaware + "（清单已声明 unaware，重复设置可能返回 false）");

        switch (mode)
        {
            case "probe": return RunProbe();
            case "route-a": return RunRouteA();
            case "route-b": return RunRouteB();
            default:
                Console.WriteLine("用法: DpiSpike probe|route-a|route-b [--out <输出目录>]");
                return 1;
        }
    }

    /// <summary>写 JSON（UTF-8 无 BOM，不转义中文）并打印摘要。</summary>
    public static void WriteResult(string dir, string name, Dictionary<string, object?> result)
    {
        try
        {
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, name + ".json");
            string json = JsonSerializer.Serialize(result, new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            });
            File.WriteAllText(path, json, new UTF8Encoding(false));
            Console.WriteLine("[DpiSpike] 结果已写入 " + path);
        }
        catch (Exception ex)
        {
            Console.WriteLine("[DpiSpike] 写结果失败: " + ex);
        }
    }

    /// <summary>在新线程设置 PerMonitorV2 后执行 fn 并等待返回；调用线程自身的感知上下文不受影响。</summary>
    public static T ExecAware<T>(Func<T> fn)
    {
        T value = default!;
        Exception? error = null;
        var t = new Thread(() =>
        {
            try
            {
                Native.SetThreadDpiAwarenessContext(Native.ContextPerMonitorV2);
                value = fn();
            }
            catch (Exception ex) { error = ex; }
        });
        t.IsBackground = true;
        t.Start();
        t.Join();
        if (error != null) throw new InvalidOperationException("aware 线程执行失败：" + error.Message, error);
        return value;
    }

    private static bool TryParseSize(string? text, out int w, out int h)
    {
        w = 0; h = 0;
        if (string.IsNullOrEmpty(text)) return false;
        string[] parts = text.Split('x');
        return parts.Length == 2 && int.TryParse(parts[0], out w) && int.TryParse(parts[1], out h) && w > 0 && h > 0;
    }

    private static int RunProbe()
    {
        var result = new Dictionary<string, object?>
        {
            ["mode"] = "probe",
            ["time"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            ["os"] = RuntimeInformation.OSDescription,
            ["framework"] = RuntimeInformation.FrameworkDescription,
            ["processArch"] = RuntimeInformation.ProcessArchitecture.ToString(),
            ["sessionId"] = Process.GetCurrentProcess().SessionId,
            ["hasInputDesktop"] = Native.HasInputDesktop(),
            ["foreground"] = Native.ForegroundText(),
            ["unaware"] = Native.Collect("主线程（进程清单 Unaware）"),
            ["aware"] = ExecAware(() => Native.Collect("辅助线程 PerMonitorV2")),
        };
        WriteResult(_outDir, "probe", result);

        if (result["unaware"] is Dictionary<string, object?> u)
        {
            Console.WriteLine("Unaware 线程 : " + u["getSystemMetrics"] + " dpi=" + u["getDpiForSystem"] + " " + u["threadContext"]);
        }
        if (result["aware"] is Dictionary<string, object?> a)
        {
            Console.WriteLine("PMv2 线程   : SM=" + a["getSystemMetrics"] + " SMForDpi@monitor=" + a["getSystemMetricsForDpi@monitor"]
                + " dpi=" + a["getDpiForSystem"] + " monitor=" + a["getDpiForMonitor"] + " " + a["threadContext"]);
        }
        Console.WriteLine("输入桌面可访问=" + result["hasInputDesktop"] + "，前台=" + result["foreground"]);
        return 0;
    }

    private static int RunRouteA()
    {
        var aware = ExecAware(() => Native.Collect("辅助线程 PerMonitorV2"));
        var unaware = Native.Collect("主线程（Unaware）");
        TryParseSize(unaware["getSystemMetrics"] as string, out int logicalW, out int logicalH);
        TryParseSize(aware["getSystemMetricsForDpi@monitor"] as string, out int physW, out int physH);
        TryParseSize(aware["getDpiForMonitor"] as string, out int dpi, out _);
        if (dpi <= 0) dpi = (int)(aware["getDpiForSystem"] as int? ?? 96);
        double scale = dpi / 96.0;
        if (logicalW <= 0 || logicalH <= 0 || physW <= 0 || physH <= 0)
        {
            Console.WriteLine("[DpiSpike] 度量异常：logical=" + logicalW + "x" + logicalH + " physical=" + physW + "x" + physH);
            return 4;
        }
        double coordScale = (double)physW / logicalW;

        var result = new Dictionary<string, object?>
        {
            ["route"] = "A",
            ["routeName"] = "专用 STA 线程 PerMonitorV2 承载遮罩（进程保持 Unaware）",
            ["time"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            ["os"] = RuntimeInformation.OSDescription,
            ["envUnaware"] = unaware,
            ["envAware"] = aware,
            ["dpi"] = dpi,
            ["scale"] = scale,
            ["logical"] = logicalW + "x" + logicalH,
            ["physical"] = physW + "x" + physH,
            ["coordScale"] = coordScale,
            ["physScale"] = 1.0,
            ["hasInputDesktop"] = Native.HasInputDesktop(),
            ["foregroundBefore"] = Native.ForegroundText(),
        };

        Exception? uiError = null;
        var done = new ManualResetEventSlim(false);
        var ui = new Thread(() =>
        {
            try
            {
                Native.SetThreadDpiAwarenessContext(Native.ContextPerMonitorV2);
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                using var form = new OverlayForm(result, true, coordScale, 1.0, physW, physH, physW, physH, _outDir, "route-a");
                Application.Run(form);
            }
            catch (Exception ex)
            {
                uiError = ex;
            }
            finally
            {
                done.Set();
            }
        });
        ui.SetApartmentState(ApartmentState.STA);
        ui.IsBackground = true;
        ui.Start();
        if (!done.Wait(30000))
        {
            result["timeout"] = true;
            WriteResult(_outDir, "route-a", result);
            Console.WriteLine("[DpiSpike] route-a 超时（30s），已放弃等待");
            return 2;
        }
        if (uiError != null)
        {
            result["uiThreadError"] = uiError.ToString();
            WriteResult(_outDir, "route-a", result);
            Console.WriteLine("[DpiSpike] route-a UI 线程异常：" + uiError.Message);
            return 3;
        }
        Console.WriteLine("[DpiSpike] route-a 完成");
        return 0;
    }

    private static int RunRouteB()
    {
        bool highDpiOk;
        string highDpiErr = "";
        try
        {
            highDpiOk = Application.SetHighDpiMode(HighDpiMode.DpiUnaware);
        }
        catch (Exception ex)
        {
            highDpiOk = false;
            highDpiErr = ex.Message;
        }
        Native.SetThreadDpiAwarenessContext(Native.ContextUnaware);

        var unaware = Native.Collect("主线程（Unaware，窗体线程）");
        var aware = ExecAware(() => Native.Collect("辅助线程 PerMonitorV2"));
        TryParseSize(unaware["getSystemMetrics"] as string, out int logicalW, out int logicalH);
        TryParseSize(aware["getSystemMetricsForDpi@monitor"] as string, out int physW, out int physH);
        TryParseSize(aware["getDpiForMonitor"] as string, out int dpi, out _);
        if (dpi <= 0) dpi = (int)(aware["getDpiForSystem"] as int? ?? 96);
        double physScale = (double)physW / logicalW;
        if (logicalW <= 0 || logicalH <= 0 || physW <= 0 || physH <= 0)
        {
            Console.WriteLine("[DpiSpike] 度量异常：logical=" + logicalW + "x" + logicalH + " physical=" + physW + "x" + physH);
            return 4;
        }

        var result = new Dictionary<string, object?>
        {
            ["route"] = "B",
            ["routeName"] = "Unaware 遮罩逻辑坐标 + 独立 PerMonitorV2 线程物理像素捕获（每屏 dpi/96 映射）",
            ["time"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            ["os"] = RuntimeInformation.OSDescription,
            ["envUnaware"] = unaware,
            ["envAware"] = aware,
            ["dpi"] = dpi,
            ["scale"] = dpi / 96.0,
            ["logical"] = logicalW + "x" + logicalH,
            ["physical"] = physW + "x" + physH,
            ["coordScale"] = 1.0,
            ["physScale"] = physScale,
            ["setHighDpiModeUnaware"] = highDpiOk,
            ["setHighDpiModeError"] = highDpiErr,
            ["hasInputDesktop"] = Native.HasInputDesktop(),
            ["foregroundBefore"] = Native.ForegroundText(),
        };

        // 看门狗：遮罩若卡住 30s 强制退出，避免挂死
        var watchdog = new Thread(() =>
        {
            for (int i = 0; i < 300 && !_routeBFinished; i++) Thread.Sleep(100);
            if (_routeBFinished) return;
            result["timeout"] = true;
            WriteResult(_outDir, "route-b", result);
            Console.WriteLine("[DpiSpike] route-b 超时（30s），强制退出");
            Environment.Exit(2);
        });
        watchdog.IsBackground = true;
        watchdog.Start();

        try
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new OverlayForm(result, false, 1.0, physScale, logicalW, logicalH, physW, physH, _outDir, "route-b"));
        }
        catch (Exception ex)
        {
            result["uiThreadError"] = ex.ToString();
            WriteResult(_outDir, "route-b", result);
            Console.WriteLine("[DpiSpike] route-b 异常：" + ex.Message);
            _routeBFinished = true;
            return 3;
        }
        _routeBFinished = true;
        Console.WriteLine("[DpiSpike] route-b 完成");
        return 0;
    }
}

/// <summary>字典取值小工具（仅本 Spike 使用）。</summary>
internal static class DictExtensions
{
    public static object? TryGet(this Dictionary<string, object?> dict, string key)
    {
        return dict.TryGetValue(key, out object? value) ? value : null;
    }

    public static bool TryFind(this List<Dictionary<string, object?>> list, string kind, out Dictionary<string, object?>? found)
    {
        found = list.Find(m => m.TryGetValue("kind", out object? k) && (k as string) == kind);
        return found != null;
    }
}
