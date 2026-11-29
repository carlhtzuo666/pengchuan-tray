using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace PengchuanShellExt;

/// <summary>
/// Windows 11 新版右键菜单项「用贴传发送到手机」的 COM 实现。
///
/// 被谁调用：资源管理器（explorer.exe）在渲染新版紧凑右键菜单时，
/// 通过稀疏 MSIX 包里声明的 Clsid 激活本类，然后依次调用
/// GetTitle / GetIcon / GetFlags（渲染阶段）与 Invoke（用户点击时）。
///
/// 重要约束：本类运行在 **explorer.exe 进程内**。
/// 因此这里绝不能弹窗、不能长时间阻塞、不能抛未捕获异常——
/// 一旦崩溃，Windows 会把这个外壳扩展拉黑（菜单此后彻底不出现），
/// 用户表现为「右键菜单又不见了」。所有失败路径都必须安静吞掉并返回错误码。
/// </summary>
[ComVisible(true)]
[Guid(Clsid)]
[ClassInterface(ClassInterfaceType.None)]
public sealed class SendToPhoneCommand : IExplorerCommand
{
    /// <summary>
    /// 本 COM 类的 CLSID。必须与稀疏包清单
    /// <c>AppxManifest.xml</c> 里的 <c>com:Class Id</c> 完全一致。
    /// </summary>
    public const string Clsid = "B7F3C2A1-5D4E-4F8A-9C6B-1E2A3D4C5B60";

    /// <summary>菜单显示文字（Windows 11 主菜单里直接可见）</summary>
    private const string MenuTitle = "用贴传发送到手机";

    /// <summary>悬停提示</summary>
    private const string MenuToolTip = "把选中的文件通过局域网发送到手机贴传";

    /// <summary>GetCanonicalName 返回的稳定命令 GUID（同一命令跨会话恒定）</summary>
    private static readonly Guid CanonicalGuid =
        new("B7F3C2A1-5D4E-4F8A-9C6B-1E2A3D4C5B61");

    /// <summary>成功</summary>
    private const int S_OK = 0;
    /// <summary>未实现</summary>
    private const int E_NOTIMPL = unchecked((int)0x80004001);
    /// <summary>无效参数</summary>
    private const int E_INVALIDARG = unchecked((int)0x80070057);
    /// <summary>失败</summary>
    private const int E_FAIL = unchecked((int)0x80004005);

    /// <summary>托盘写入的「发送命令前缀」注册表位置（由 ShellIntegration.Install 维护）</summary>
    private const string TrayRegPath = @"Software\PengchuanTray";
    private const string SendCommandValue = "SendCommand";

    /// <summary>菜单标题。资源管理器在渲染菜单时调用。</summary>
    public int GetTitle(IShellItemArray? psiItemArray, out IntPtr ppszName)
    {
        ppszName = Marshal.StringToCoTaskMemUni(MenuTitle);
        return S_OK;
    }

    /// <summary>菜单图标。指向托盘 exe 的图标，让菜单项与产品视觉一致。</summary>
    public int GetIcon(IShellItemArray? psiItemArray, out IntPtr ppszIcon)
    {
        ppszIcon = IntPtr.Zero;
        try
        {
            var exe = ResolveTrayExe();
            if (string.IsNullOrEmpty(exe))
            {
                return S_OK; // 没有图标不算错误，菜单项照常显示
            }
            ppszIcon = Marshal.StringToCoTaskMemUni($"{exe},0");
            return S_OK;
        }
        catch
        {
            return S_OK;
        }
    }

    /// <summary>悬停提示文字。</summary>
    public int GetToolTip(IShellItemArray? psiItemArray, out IntPtr ppszInfotip)
    {
        ppszInfotip = Marshal.StringToCoTaskMemUni(MenuToolTip);
        return S_OK;
    }

    /// <summary>命令的规范化名称（Windows 用于区分不同命令）。</summary>
    public int GetCanonicalName(IShellItemArray? psiItemArray, out Guid pguidCommandName)
    {
        pguidCommandName = CanonicalGuid;
        return S_OK;
    }

    /// <summary>
    /// 菜单项状态。始终返回「启用」。
    /// 不在这里判断托盘是否在运行：那需要跨进程查询，会让右键菜单明显卡顿；
    /// 真正的「手机未发现」提示由信使进程的气泡负责。
    /// </summary>
    public int GetState(IShellItemArray? psiItemArray, bool fOkToBeSlow, out ECommandState pCmdState)
    {
        pCmdState = ECommandState.Enabled;
        return S_OK;
    }

    /// <summary>
    /// 用户点击菜单项时调用：取出选中文件的**完整路径**，交给托盘信使进程。
    ///
    /// 这里只做「启动 + 退出」，不做任何网络操作——上传由信使/托盘完成，
    /// 避免在 explorer.exe / dllhost.exe 里长时间占用。
    /// </summary>
    public int Invoke(IShellItemArray? psiItemArray, IntPtr pbc)
    {
        try
        {
            Diag($"Invoke 进入 psiItemArray={(psiItemArray is null ? "null" : "非 null")}");
            var paths = CollectSelectedPaths(psiItemArray);
            Diag($"采集到 {paths.Count} 个路径：" + string.Join(" | ", paths));
            if (paths.Count == 0)
            {
                return S_OK; // 没有可选文件，安静返回
            }

            var exe = ResolveTrayExe();
            Diag($"解析托盘 exe = {exe ?? "(null)"}");
            if (string.IsNullOrEmpty(exe))
            {
                return E_FAIL;
            }

            var psi = new ProcessStartInfo
            {
                FileName = exe,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = System.IO.Path.GetDirectoryName(exe) ?? string.Empty
            };
            psi.ArgumentList.Add("--send");
            foreach (var p in paths)
            {
                psi.ArgumentList.Add(p);
            }
            // 不等待：点击后立刻归还资源管理器，上传进度由托盘气泡反馈
            using var proc = Process.Start(psi);
            Diag($"已启动 PID={proc?.Id}");
            return S_OK;
        }
        catch (Exception ex)
        {
            // 任何异常都不允许冒出 COM 边界（会打挂资源管理器或导致扩展被拉黑）
            Diag($"Invoke 异常：{ex.GetType().Name}: {ex.Message}");
            return E_FAIL;
        }
    }

    /// <summary>菜单标志：普通项，无子菜单、无盾牌、无分隔线。</summary>
    public int GetFlags(out ECommandFlags pFlags)
    {
        pFlags = ECommandFlags.Default;
        return S_OK;
    }

    /// <summary>本命令没有子菜单。</summary>
    public int EnumSubCommands(out IntPtr ppEnum)
    {
        ppEnum = IntPtr.Zero;
        return E_NOTIMPL;
    }

    /// <summary>
    /// 从资源管理器传入的 IShellItemArray 里取出所有选中项的文件系统路径。
    ///
    /// **不用 EnumItems**（2026-11-27 实测踩到）：IEnumShellItems.Next 的
    /// `IShellItem[] + SizeParamIndex` 封送在 .NET ComHost 下不稳定，
    /// 会导致取到 0 个路径（表现为「点了没反应」）。改用
    /// GetCount + GetItemAt 逐个取，只涉及 out 参数，封送最简单可靠。
    /// 取不到（虚拟对象/无文件系统路径）的项会被跳过。
    /// </summary>
    private static List<string> CollectSelectedPaths(IShellItemArray? array)
    {
        var result = new List<string>();
        if (array is null)
        {
            return result;
        }
        try
        {
            array.GetCount(out var count);
            Diag($"IShellItemArray 数量 = {count}");
            for (uint i = 0; i < count; i++)
            {
                IShellItem? item = null;
                IntPtr namePtr = IntPtr.Zero;
                try
                {
                    array.GetItemAt(i, out item);
                    if (item is null)
                    {
                        continue;
                    }
                    var hr = item.GetDisplayName(Sigdn.FileSysPath, out namePtr);
                    if (hr != S_OK || namePtr == IntPtr.Zero)
                    {
                        Diag($"  第 {i} 项 GetDisplayName 失败 hr=0x{hr:X8}");
                        continue;
                    }
                    var path = Marshal.PtrToStringUni(namePtr);
                    if (!string.IsNullOrWhiteSpace(path))
                    {
                        result.Add(path);
                    }
                }
                catch (Exception ex)
                {
                    Diag($"  第 {i} 项读取异常：{ex.GetType().Name}: {ex.Message}");
                }
                finally
                {
                    if (namePtr != IntPtr.Zero)
                    {
                        Marshal.FreeCoTaskMem(namePtr);
                    }
                    if (item is not null)
                    {
                        Marshal.ReleaseComObject(item);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Diag($"枚举选中项异常：{ex.GetType().Name}: {ex.Message}");
        }
        return result;
    }

    /// <summary>
    /// 简易诊断日志。运行在 dllhost.exe（SurrogateServer）里，
    /// 没有控制台也没有宿主日志通道，出错时完全看不到原因——
    /// 因此这里必须落地到文件，否则「点了没反应」无从排查。
    /// 写入失败一律吞掉（不能让日志问题打挂外壳扩展）。
    /// </summary>
    internal static void Diag(string message)
    {
        try
        {
            var dir = System.IO.Path.GetDirectoryName(
                typeof(SendToPhoneCommand).Assembly.Location);
            if (string.IsNullOrEmpty(dir))
            {
                return;
            }
            var file = System.IO.Path.Combine(dir, "shellext.log");
            // 日志超过 256KB 就清空重来，避免无限增长
            var info = new System.IO.FileInfo(file);
            if (info.Exists && info.Length > 256 * 1024)
            {
                System.IO.File.Delete(file);
            }
            System.IO.File.AppendAllText(file,
                $"{DateTime.Now:HH:mm:ss.fff} {message}{Environment.NewLine}");
        }
        catch
        {
            // 记日志失败不影响功能
        }
    }

    /// <summary>
    /// 解析托盘 exe 的绝对路径。
    ///
    /// 优先读注册表里由托盘自己写入的 <c>HKCU\Software\PengchuanTray\SendCommand</c>
    /// （值形如 <c>"C:\...\PengchuanTray.exe"</c> 或 <c>"dotnet.exe" "x.dll"</c>，
    /// 复用托盘已有的宿主形态判定，避免在这里重复实现）；
    /// 退化为「与本 DLL 同目录的 PengchuanTray.exe」。
    /// **不硬编码任何开发机绝对路径**（会被 scan-bare-values 门禁判为违规）。
    /// </summary>
    private static string? ResolveTrayExe()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(TrayRegPath);
            var raw = key?.GetValue(SendCommandValue) as string;
            if (!string.IsNullOrWhiteSpace(raw))
            {
                var exe = ExtractExecutablePath(raw);
                if (!string.IsNullOrEmpty(exe) && System.IO.File.Exists(exe))
                {
                    return exe;
                }
            }
        }
        catch
        {
            // 注册表不可用就继续走同目录兜底
        }

        try
        {
            var here = System.IO.Path.GetDirectoryName(typeof(SendToPhoneCommand).Assembly.Location);
            if (!string.IsNullOrEmpty(here))
            {
                var candidate = System.IO.Path.Combine(here, "PengchuanTray.exe");
                if (System.IO.File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }
        catch
        {
            // 忽略
        }
        return null;
    }

    /// <summary>
    /// 从命令前缀里取出可执行文件路径。
    /// 前缀可能是 <c>"C:\a\b.exe"</c> 或 <c>"C:\dotnet.exe" "C:\a\b.dll"</c>，
    /// 两种形态都取第一段引号内容作为宿主 exe。
    /// </summary>
    private static string? ExtractExecutablePath(string commandPrefix)
    {
        var trimmed = commandPrefix.Trim();
        if (trimmed.Length == 0)
        {
            return null;
        }
        if (trimmed[0] == '"')
        {
            var end = trimmed.IndexOf('"', 1);
            if (end > 1)
            {
                return trimmed.Substring(1, end - 1);
            }
            return null;
        }
        var space = trimmed.IndexOf(' ');
        return space > 0 ? trimmed.Substring(0, space) : trimmed;
    }
}
