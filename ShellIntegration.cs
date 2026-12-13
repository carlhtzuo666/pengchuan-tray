using System;
using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace PengchuanTray;

/// <summary>
/// Windows 资源管理器右键菜单集成（2026-11-26 新增「发送到手机」）。
///
/// 为什么用 HKCU 而不是 HKLM：
///   · HKCU（当前用户）**不需要管理员权限**，普通用户双击即可生效；
///   · 卸载时只动自己写的键，绝不影响机器上其他用户；
///   · MSIX 形态下也能工作（HKCU 写入不受包沙箱限制）。
///
/// 注册位置：<c>HKCU\Software\Classes\*\shell\PengchuanSendToPhone</c>
///   · <c>*</c> = 所有文件类型都出现菜单项（不只图片/文档）；
///   · 子键 <c>command</c> 的默认值 = 实际执行的命令行。
///
/// 菜单项只在「用户显式开启」时才写入——不静默改用户注册表，
/// 由托盘菜单里的「安装/卸载右键菜单」开关控制，卸载时精确删除整棵子键。
/// </summary>
internal static class ShellIntegration
{
    /// <summary>注册表键名（同时用作菜单项内部 id，改动会导致旧键残留）。</summary>
    private const string VerbKeyName = "PengchuanSendToPhone";

    /// <summary>
    /// 菜单显示文字（用户看到的名字）。
    ///
    /// 为什么叫「用贴传发送到手机」而不是「发送到手机」（2026-11-27 真机踩到）：
    /// Windows 11 自带的「手机连接 / Phone Link」已经有一个叫「发送到手机」的右键项，
    /// 用户会点错那个（实测用户点了 Phone Link 的项，看到 "phone link update"，
    /// 而我们的程序从未被调用）。名字里必须带「贴传」做区分。
    /// </summary>
    private const string MenuText = "用贴传发送到手机";

    /// <summary>LocalSend 右键项：发给装了 LocalSend 的任意设备（手机/平板/电脑）</summary>
    private const string LocalSendVerbKeyName = "PengchuanLocalSend";

    private const string LocalSendMenuText = "用贴传发到附近设备（LocalSend）";

    private static string LocalSendVerbKeyPath =>
        $@"Software\Classes\*\shell\{LocalSendVerbKeyName}";

    /// <summary>文件夹右键项（Directory\shell），用于「把整个文件夹发出去」</summary>
    private static string LocalSendDirVerbKeyPath =>
        $@"Software\Classes\Directory\shell\{LocalSendVerbKeyName}";

    /// <summary>注册表根路径（HKCU，无需管理员）。</summary>
    private static string VerbKeyPath =>
        $@"Software\Classes\*\shell\{VerbKeyName}";

    /// <summary>
    /// 解析右键菜单命令的前缀（必须是「能带着 dll 一起跑起来」的完整命令）。
    ///
    /// 为什么不能直接用 Environment.ProcessPath（2026-11-27 实测踩到）：
    /// 本机计划任务是用 <c>dotnet.exe "…\PengchuanTray.dll"</c> 启动托盘的，
    /// 此时 Environment.ProcessPath 返回的是 <c>C:\Program Files\dotnet\dotnet.exe</c>。
    /// 若照抄写进注册表，命令就变成 `dotnet.exe --send "%1"`——缺了 dll 参数，
    /// 资源管理器点了必然闪退，用户只会看到「右键没反应」。
    ///
    /// 优先级：
    ///   1. 程序目录下的 apphost（PengchuanTray.exe）—— 最常见，它自己会找同目录 dll；
    ///   2. 宿主是 dotnet 时，拼 `"dotnet.exe" "…\PengchuanTray.dll"`；
    ///   3. 都不成立返回空串，由调用方报错。
    /// </summary>
    private static string ResolveCommandPrefix()
    {
        // 1) 程序目录里的 apphost（免安装版/框架依赖版都有）
        var appHost = Path.Combine(AppContext.BaseDirectory, "PengchuanTray.exe");
        if (File.Exists(appHost))
        {
            return $"\"{appHost}\"";
        }

        // 2) 经 dotnet 宿主启动：必须显式带上入口程序集
        var host = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(host) && File.Exists(host))
        {
            var hostName = Path.GetFileNameWithoutExtension(host);
            if (string.Equals(hostName, "dotnet", StringComparison.OrdinalIgnoreCase))
            {
                var dll = typeof(ShellIntegration).Assembly.Location;
                if (!string.IsNullOrWhiteSpace(dll))
                {
                    return $"\"{host}\" \"{dll}\"";
                }
            }
            else
            {
                // 3) 自身就是可执行文件（自包含单文件 exe）
                return $"\"{host}\"";
            }
        }
        return string.Empty;
    }

    /// <summary>
    /// 通知外壳「文件关联已变化」，让新建的右键菜单**立即生效**，
    /// 不必让用户重启资源管理器或注销重登。
    /// </summary>
    [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern void SHChangeNotify(int eventId, uint flags, IntPtr item1, IntPtr item2);

    /// <summary>SHCNE_ASSOCCHANGED：文件关联/外壳扩展变化</summary>
    private const int ShcneAssocChanged = 0x08000000;
    /// <summary>SHCNF_IDLIST：item1/item2 为 PIDL（这里传 0 表示不指定）</summary>
    private const uint ShcnfIdList = 0;

    /// <summary>尽力刷新外壳缓存（失败不影响注册表已写入的事实）</summary>
    private static void NotifyShellChanged()
    {
        try
        {
            SHChangeNotify(ShcneAssocChanged, ShcnfIdList, IntPtr.Zero, IntPtr.Zero);
        }
        catch
        {
            // 通知失败只是「菜单可能要等一会儿才出现」，不影响正确性
        }
    }

    /// <summary>
    /// 「发送到」(SendTo) 快捷方式路径。
    ///
    /// 为什么还要额外注册这一条（2026-11-27 用户实测后补）：
    /// Windows 11 把 <c>Software\Classes\*\shell</c> 这类传统动词**收进了
    /// 「显示更多选项」（Shift+F10）**，普通右键看不到；而「发送到」子菜单
    /// 在部分场景更易触达。两条路径同时提供，用户至少能找到一条。
    /// 这不是规避问题——单文件免安装程序无法注册 Windows 11 新版紧凑菜单项
    /// （那需要 MSIX 打包 + desktop4:FileExplorerContextMenus 清单声明）。
    /// </summary>
    private static string SendToShortcutPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        @"Microsoft\Windows\SendTo",
        "用贴传发送到手机.lnk");

    /// <summary>
    /// 创建/刷新「发送到」快捷方式。用 WScript.Shell COM 生成 .lnk，
    /// 避免引入 IShellLink 的 P/Invoke 大段声明（够用即止）。
    /// </summary>
    private static bool TryWriteSendToShortcut(string commandPrefix)
    {
        try
        {
            var linkPath = SendToShortcutPath;
            var dir = Path.GetDirectoryName(linkPath);
            if (dir is null || !Directory.Exists(dir))
            {
                return false;
            }

            // commandPrefix 形如 `"C:\...\PengchuanTray.exe"` 或 `"dotnet.exe" "x.dll"`
            // SendTo 的 .lnk 需要拆成 TargetPath + Arguments 两段
            string target;
            string args;
            var m = System.Text.RegularExpressions.Regex.Match(
                commandPrefix, "^\"([^\"]+)\"(?:\\s+\"([^\"]+)\")?$");
            if (!m.Success)
            {
                return false;
            }
            target = m.Groups[1].Value;
            args = m.Groups[2].Success ? $"\"{m.Groups[2].Value}\"" : string.Empty;

            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType is null)
            {
                return false;
            }
            dynamic shell = Activator.CreateInstance(shellType)!;
            dynamic link = shell.CreateShortcut(linkPath);
            link.TargetPath = target;
            link.Arguments = $"{args} --send".Trim();
            link.WorkingDirectory = AppContext.BaseDirectory;
            link.IconLocation = $"{Path.Combine(AppContext.BaseDirectory, "PengchuanTray.exe")},0";
            link.Description = "用贴传把文件发送到手机";
            link.Save();
            return File.Exists(linkPath);
        }
        catch
        {
            // 快捷方式失败不影响主右键菜单
            return false;
        }
    }

    /// <summary>删除「发送到」快捷方式（不存在视为成功）</summary>
    private static bool TryDeleteSendToShortcut()
    {
        try
        {
            var p = SendToShortcutPath;
            if (File.Exists(p))
            {
                File.Delete(p);
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>右键菜单当前是否已安装。</summary>
    public static bool IsInstalled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(VerbKeyPath);
            return key is not null;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 安装右键菜单。返回 (是否成功, 说明文字)。
    /// 已存在时视为成功（幂等），但会把命令路径刷新成当前 exe——
    /// 用户换了安装位置后重开一次开关即可修正。
    /// </summary>
    public static (bool Ok, string Message) Install()
    {
        var prefix = ResolveCommandPrefix();
        if (string.IsNullOrWhiteSpace(prefix))
        {
            return (false, "找不到可用的启动命令（既没有 PengchuanTray.exe，也不是 dotnet 宿主）");
        }
        try
        {
            using var verb = Registry.CurrentUser.CreateSubKey(VerbKeyPath, writable: true);
            if (verb is null)
            {
                return (false, "无法创建注册表键（可能被组策略限制）");
            }
            verb.SetValue(null, MenuText, RegistryValueKind.String);
            // 菜单项显示程序图标（值 = "路径,索引"；0 表示取第一个图标）
            var iconSource = Path.Combine(AppContext.BaseDirectory, "PengchuanTray.exe");
            if (File.Exists(iconSource))
            {
                verb.SetValue("Icon", $"\"{iconSource}\",0", RegistryValueKind.String);
            }
            // 第一步只支持单选：多选时资源管理器会为**每个文件各起一个进程**，
            // 各自跑一遍手机发现，既慢又可能互相抢组播端口。
            // MultiSelectModel=Single 让菜单在多选时不出现，从源头避免该问题。
            // （批量发送留到第二步实现后再改回默认/Player 模型）
            verb.SetValue("MultiSelectModel", "Single", RegistryValueKind.String);
            // 不再写 AppliesTo：`Software\Classes\*\shell` 本身只作用于「文件」，
            // 而 AppliesTo 的合法形式是 System.FileName:~"*.txt" 这类筛选表达式，
            // 之前写的 "System.FileName:*" 语法不合法，反而可能让菜单完全不显示。

            using var cmd = verb.CreateSubKey("command", writable: true);
            if (cmd is null)
            {
                return (false, "无法创建 command 子键");
            }
            // %1 由资源管理器替换为被右键的文件绝对路径（含空格/中文都会正确转义）。
            cmd.SetValue(null, $"{prefix} --send \"%1\"", RegistryValueKind.String);

            InstallLocalSendVerb(prefix);
            NotifyShellChanged();
            // 关键：把「发送命令前缀」写进注册表，供 Windows 11 主菜单的 COM 扩展读取。
            // 该扩展运行在 dllhost.exe 里，靠这个值找到真正可运行的托盘 exe
            // （包目录里那份 apphost 只是为满足清单校验的副本，缺少 dll 无法运行）。
            WriteSendCommand(prefix);
            // 再补一条「发送到」快捷方式（传统动词在「显示更多选项」里，多一条更好找的入口）
            var sendToOk = TryWriteSendToShortcut(prefix);
            // 最后注册 MSIX（Win11 主菜单直显的前提）
            var pkgOk = EnsureShellPackage();
            return (true, BuildInstallMessage(sendToOk, pkgOk));
        }
        catch (UnauthorizedAccessException)
        {
            return (false, "没有权限写注册表（HKCU 通常不需要管理员，请检查安全软件拦截）");
        }
        catch (Exception ex)
        {
            return (false, $"注册右键菜单失败：{ex.GetType().Name}");
        }
    }

    /// <summary>
    /// 把「启动命令前缀」写进 <c>HKCU\Software\PengchuanTray\SendCommand</c>。
    /// Windows 11 主菜单的 COM 扩展（运行在 dllhost.exe）据此定位托盘 exe；
    /// 复用 <see cref="ResolveCommandPrefix"/> 的结果，避免两处各自判定宿主形态。
    /// </summary>
    private static void WriteSendCommand(string prefix)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(@"Software\PengchuanTray", writable: true);
            key?.SetValue("SendCommand", prefix, RegistryValueKind.String);
        }
        catch
        {
            // 写不进去也不让整个安装失败（COM 扩展还有同目录兜底）
        }
    }

    /// <summary>安装结果文案（按各子步骤实际成败组合）</summary>
    private static string BuildInstallMessage(bool sendToOk, bool packageOk)
    {
        if (packageOk && sendToOk)
        {
            return "右键菜单已启用：Win11 主菜单可直接看到「用贴传发送到手机」";
        }
        if (packageOk)
        {
            return "Win11 主菜单已启用「用贴传发送到手机」（「发送到」快捷方式创建失败）";
        }
        if (sendToOk)
        {
            return "右键菜单已安装到「显示更多选项」；Win11 主菜单版注册失败（需开发者模式，详见日志）";
        }
        return "右键菜单已安装到「显示更多选项」";
    }

    /// <summary>
    /// 提供右键菜单的包标识名。
    ///
    /// 两个名字都要认（2026-11-29）：
    ///  · <c>ailinkfree.PengchuanTray</c> —— **正式签名包**（Package\output 里的已签名 msix，
    ///    经 build-msix.ps1 打出，一个包同时提供托盘 + startupTask + 右键菜单）；
    ///  · <c>Pengchuan.SendToPhone</c> —— 早期稀疏包（开发者模式 -Register 的松散注册）。
    ///
    /// 不认全的话会出事：正式包已装、这里却按旧名查不到，就去再注册一份稀疏包，
    /// 而两者声明**同一个 COM 类 Id**，会互相打架（菜单重复/激活失败）。
    /// </summary>
    private const string PackageNameSigned = "ailinkfree.PengchuanTray";
    private const string PackageNameSparse = "Pengchuan.SendToPhone";

    /// <summary>
    /// 查询是否已有任一提供右键菜单的包。
    /// 用一条 PowerShell 同时判断两个名字，避免起两次进程。
    /// </summary>
    private static string PackageExistsCommand =>
        $"\"if ((Get-AppxPackage -Name '{PackageNameSigned}') -or "
        + $"(Get-AppxPackage -Name '{PackageNameSparse}')) {{ exit 0 }} else {{ exit 1 }}\"";

    /// <summary>稀疏包注册目录（清单所在处，二进制就地更新，无需反复重注册）</summary>
    private static string PackageManifestPath => Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", "package-sparse", "AppxManifest.xml");

    /// <summary>
    /// 注册（或确认已注册）Win11 主菜单扩展包。
    ///
    /// 为什么用 <c>Add-AppxPackage -Register</c> 而不是签名安装：
    /// 开发机上没有发布证书，`-Register` 走开发者模式的松散文件注册，
    /// 包内容直接指向本目录——**改 dll 后无需重新注册**，改完即生效。
    /// 正式分发需改为签名 MSIX（另行处理，见 HANDOFF）。
    /// 返回 false 只代表「主菜单版不可用」，不影响「显示更多选项」里的传统动词。
    /// </summary>
    private static bool EnsureShellPackage()
    {
        try
        {
            // 已注册就跳过，避免每次开机都跑一次 PowerShell（§16 不做周期性动作，
            // 这里是用户显式点开关才触发的一次性检查，可接受）
            using var check = new System.Diagnostics.Process
            {
                StartInfo = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = "-NoProfile -NonInteractive -Command " + PackageExistsCommand,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                }
            };
            check.Start();
            check.WaitForExit(15000);
            if (check.ExitCode == 0)
            {
                return true;
            }

            var manifest = Path.GetFullPath(PackageManifestPath);
            if (!File.Exists(manifest))
            {
                return false;
            }
            using var reg = new System.Diagnostics.Process
            {
                StartInfo = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = "-NoProfile -NonInteractive -Command " +
                        $"\"Add-AppxPackage -Register '{manifest}'\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                }
            };
            reg.Start();
            reg.WaitForExit(60000);
            return reg.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 移除右键菜单包（卸载右键菜单时调用）。
    ///
    /// **只卸稀疏包**（开发期松散注册的产物）；正式签名包是应用本体，
    /// 卸载它等于卸载整个程序，必须走系统「设置 → 应用」或 Add/Remove-AppxPackage 显式操作，
    /// 不能由「关掉右键菜单」这个开关顺手干掉（2026-11-29）。
    /// </summary>
    private static void RemoveShellPackage()
    {
        try
        {
            using var proc = new System.Diagnostics.Process
            {
                StartInfo = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = "-NoProfile -NonInteractive -Command " +
                        $"\"Get-AppxPackage -Name '{PackageNameSparse}' | Remove-AppxPackage\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                }
            };
            proc.Start();
            proc.WaitForExit(60000);
        }
        catch
        {
            // 卸载失败不影响其余清理
        }
    }

    /// <summary>
    /// 轻量刷新：只重写注册表里的菜单文字/命令与 SendCommand，
    /// **不做 MSIX 包检查**（那要起一次 PowerShell，会阻塞调用方的 UI 线程）。
    ///
    /// 用途：托盘启动时刷新已安装的注册项（菜单改名/换路径后老用户自动跟上）。
    /// 包注册只在用户显式点开关时处理（见 <see cref="Install"/>）。
    /// </summary>
    public static (bool Ok, string Message) RefreshRegistryOnly()
    {
        if (!IsInstalled())
        {
            return (false, "未安装");
        }
        var prefix = ResolveCommandPrefix();
        if (string.IsNullOrWhiteSpace(prefix))
        {
            return (false, "找不到可用的启动命令");
        }
        try
        {
            using var verb = Registry.CurrentUser.CreateSubKey(VerbKeyPath, writable: true);
            if (verb is null)
            {
                return (false, "无法打开注册表键");
            }
            verb.SetValue(null, MenuText, RegistryValueKind.String);
            verb.SetValue("MultiSelectModel", "Single", RegistryValueKind.String);
            using var cmd = verb.CreateSubKey("command", writable: true);
            cmd?.SetValue(null, $"{prefix} --send \"%1\"", RegistryValueKind.String);
            WriteSendCommand(prefix);
            return (true, "已刷新");
        }
        catch (Exception ex)
        {
            return (false, ex.GetType().Name);
        }
    }

    /// <summary>
    /// 安装「发到附近设备（LocalSend）」右键动词（2026-12-13）。
    /// 与「发送到手机」并列，互不影响：一个走贴传自有协议，一个走 LocalSend 协议。
    /// </summary>
    private static void InstallLocalSendVerb(string commandPrefix)
    {
        // 文件与文件夹各注册一次：`*` 只匹配文件，文件夹必须走 Directory\shell
        foreach (var keyPath in new[] { LocalSendVerbKeyPath, LocalSendDirVerbKeyPath })
        {
            InstallLocalSendVerbAt(keyPath, commandPrefix);
        }
    }

    private static void InstallLocalSendVerbAt(string keyPath, string commandPrefix)
    {
        try
        {
            using var verb = Registry.CurrentUser.CreateSubKey(keyPath, writable: true);
            if (verb is null)
            {
                return;
            }
            verb.SetValue(null, LocalSendMenuText, RegistryValueKind.String);
            var iconSource = Path.Combine(AppContext.BaseDirectory, "PengchuanTray.exe");
            if (File.Exists(iconSource))
            {
                verb.SetValue("Icon", $"\"{iconSource}\",0", RegistryValueKind.String);
            }
            verb.SetValue("MultiSelectModel", "Single", RegistryValueKind.String);
            using var cmd = verb.CreateSubKey("command", writable: true);
            cmd?.SetValue(null, $"{commandPrefix} --localsend-send \"%1\"", RegistryValueKind.String);
        }
        catch
        {
            // 右键项装不上不影响主功能（托盘里仍可手动发送）
        }
    }

    /// <summary>卸载右键菜单（精确删除自己写的整棵子键，不碰别人）。</summary>
    public static (bool Ok, string Message) Uninstall()
    {
        try
        {
            using var parent = Registry.CurrentUser.OpenSubKey(
                @"Software\Classes\*\shell", writable: true);
            // 注册表动词可能不存在，但 Win11 主菜单包仍可能残留——两者都要清干净，
            // 所以这里不提前 return，统一走完整清理流程
            if (parent is not null && parent.OpenSubKey(VerbKeyName) is not null)
            {
                parent.DeleteSubKeyTree(VerbKeyName, throwOnMissingSubKey: false);
            }
            try
            {
                using var shellParent = Registry.CurrentUser.OpenSubKey(
                    @"Software\Classes\*\shell", writable: true);
                if (shellParent is not null && shellParent.OpenSubKey(LocalSendVerbKeyName) is not null)
                {
                    shellParent.DeleteSubKeyTree(LocalSendVerbKeyName, throwOnMissingSubKey: false);
                }
                using var dirShell = Registry.CurrentUser.OpenSubKey(
                    @"Software\Classes\Directory\shell", writable: true);
                if (dirShell is not null && dirShell.OpenSubKey(LocalSendVerbKeyName) is not null)
                {
                    dirShell.DeleteSubKeyTree(LocalSendVerbKeyName, throwOnMissingSubKey: false);
                }
            }
            catch
            {
                // LocalSend 项可能不存在，忽略
            }
            TryDeleteSendToShortcut();
            // 一并移除 Win11 主菜单扩展包，否则主菜单里那一项仍会残留
            RemoveShellPackage();
            NotifyShellChanged();
            return (true, "右键菜单已卸载（含 Win11 主菜单项）");
        }
        catch (Exception ex)
        {
            return (false, $"卸载右键菜单失败：{ex.GetType().Name}");
        }
    }
}
