using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PengchuanTray;

/// <summary>
/// 用户设置：写在 exe 同目录（绿色工具习惯），目录不可写时退回 %LOCALAPPDATA%。
/// </summary>
public sealed class AppSettings
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    /// <summary>设置版本：用于老版本配置的一次性迁移</summary>
    public int SettingsVersion { get; set; }

    /// <summary>
    /// 跨网中继地址。默认值是构建期镜像，**权威来源**是
    /// D:\tools\harness-personal\pengchuan-relay\relay-config.json（与服务端同仓）。
    /// 换服务器：改那一份 → 重跑 harmony-share\scripts\gen-cloud-config.ps1（手机端）
    /// → 本机改 settings.json 的 relayUrl 键（托盘端，无需重编译）。
    /// </summary>
    public string RelayUrl { get; set; } = "ws://124.221.132.87:46760/";

    /// <summary>
    /// 云函数 API 基址（share-api：扫码会合 qrTake 等匿名动作走这里）。
    /// 默认值是构建期镜像，**与手机端 cloud-config.json 的 apiBase 必须一致**
    /// （生成脚本：harmony-share\scripts\gen-cloud-config.ps1，权威源为腾讯云环境）。
    /// 换云环境时改 settings.json 的 apiBaseUrl 键即可，无需重编译。
    /// </summary>
    public string ApiBaseUrl { get; set; } =
        "https://cozenote-d1gok705d22b400db-1324572532.ap-shanghai.app.tcloudbase.com/share";

    /// <summary>本机扫码贴纸 ID（pc_&lt;机器码&gt;_&lt;随机密钥&gt;，首次使用时生成）</summary>
    public string PcQrId { get; set; } = string.Empty;

    /// <summary>是否在托盘运行期间监听扫码贴纸（默认开启；关闭后不发起任何轮询）</summary>
    public bool QrListenEnabled { get; set; } = true;

    /// <summary>
    /// 发现手机后自动用默认浏览器打开局域网页。
    /// **默认关闭**：托盘改为常驻后，这一项若开着，手机每次碰标签/每次重开待上传页
    /// 都会在电脑上弹出一个浏览器窗口，开会、全屏演示、写文档时会被抢焦点。
    /// 主路径改为「只自动收文件 + 托盘气泡提示」，需要看网页时手动点托盘菜单。
    /// </summary>
    public bool AutoOpenBrowser { get; set; } = false;

    /// <summary>发现手机后自动把「发件箱」文件下载到 DownloadFolder（默认开启）</summary>
    public bool AutoDownloadOutbox { get; set; } = true;

    /// <summary>
    /// 是否自动接收手机发来的文字并写入系统剪贴板（默认开启）。
    /// 老配置无此键时反序列化保留属性初始化器的 true，无需 bump SettingsVersion。
    /// </summary>
    public bool AutoReceiveClip { get; set; } = true;

    /// <summary>文字投递方式：注入到当前输入框（默认）</summary>
    public const string ClipModeInject = "inject";

    /// <summary>文字投递方式：只复制到系统剪贴板</summary>
    public const string ClipModeClipboard = "clipboard";

    /// <summary>
    /// 手机文字到达电脑后的处理方式：
    /// <c>inject</c>（默认）= 键入当前焦点输入框；<c>clipboard</c> = 只写剪贴板。
    /// 老配置无此键时保留初始化器默认值，无需 bump SettingsVersion。
    /// </summary>
    public string ClipDeliveryMode { get; set; } = ClipModeInject;

    /// <summary>当前是否为「注入到输入框」模式</summary>
    public bool IsClipInjectMode => ClipDeliveryMode != ClipModeClipboard;

    /// <summary>
    /// 实时同步输入（边打边传）：手机端打字停顿约 300ms 就推送，电脑端做差分注入，
    /// 包括按退格镜像删除。默认关闭——这会把输入中的草稿也实时送到电脑，
    /// 属于需要用户主动选择的高打扰模式。老配置无此键时保留默认 false。
    /// </summary>
    public bool RealtimeSync { get; set; }

    /// <summary>
    /// 手机把文件传到云端后，是否自动打开云端取件页（2026-12-01 用户要求，**默认开**）。
    ///
    /// 触发源是手机经中继推来的 cloud 帧，不做任何云端轮询（轮询会把账单打起来，
    /// 历史上已踩过）。用户可在托盘菜单里关掉，关掉后仍可手动「打开云端取件页」。
    /// 老配置无此键时按默认 true 处理（属性初始化器即默认值）。
    /// </summary>
    public bool AutoOpenCloudPage { get; set; } = true;

    /// <summary>
    /// 是否已经应用过「默认开机自启」。
    /// 首次运行/从旧版本升级时自动写入 HKCU Run；之后用户手动取消则不再强行恢复。
    /// </summary>
    public bool StartupDefaultApplied { get; set; }

    /// <summary>下载目录；空则用系统「下载」文件夹（2026-11-24 用户明确要求）</summary>
    public string DownloadFolder { get; set; } = string.Empty;

    /// <summary>没有发现手机时，「接收文件」是否自动改为打开云端取件页</summary>
    public bool FallbackToCloudPage { get; set; } = true;

    [JsonIgnore]
    public string ResolvedDownloadFolder =>
        string.IsNullOrWhiteSpace(DownloadFolder)
            ? DefaultDownloadFolder()
            : DownloadFolder;

    /// <summary>
    /// 默认下载目录：统一用系统「下载」文件夹（%USERPROFILE%\Downloads）。
    /// 2026-11-24 用户明确要求：「电脑端不能自动下载文件到 C 盘的 download 目录下」——
    /// 免安装版原返回「桌面\贴传」，与用户期望不符。改为 Downloads 后，
    /// 旧目录「桌面\贴传」如有历史文件仍保留不动，用户可自行迁移。
    /// </summary>
    private static string DefaultDownloadFolder()
    {
        var downloads = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        Directory.CreateDirectory(downloads);
        return downloads;
    }

    /// <summary>
    /// 可写数据目录（配置与日志统一落这里）。
    ///
    /// 规则：程序同目录可写就用同目录（保持免安装版的「绿色」特性），
    /// 否则回退到 %LOCALAPPDATA%\PengchuanTray。
    ///
    /// MSIX（Microsoft Store）形态下这套逻辑依然成立：系统的 AppData 虚拟化会把
    /// %LOCALAPPDATA%\PengchuanTray 重定向到包私有目录
    /// （%LOCALAPPDATA%\Packages\&lt;包族名&gt;\LocalCache\Local\PengchuanTray），
    /// 所以**不需要为 Store 版单独写一套路径**。
    ///
    /// 为什么不能让日志继续写程序目录：MSIX 的安装目录
    /// C:\Program Files\WindowsApps\... 是只读的，写入会直接抛异常
    /// （本会话已实测确认该目录不可写）。
    /// </summary>
    private static string? _dataDirectory;

    public static string DataDirectory()
    {
        if (_dataDirectory is not null)
        {
            return _dataDirectory;
        }
        try
        {
            // 目录可写就用同目录，保持「绿色」
            var probe = Path.Combine(AppContext.BaseDirectory, ".write-test");
            File.WriteAllText(probe, "1");
            File.Delete(probe);
            _dataDirectory = AppContext.BaseDirectory;
        }
        catch
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PengchuanTray");
            Directory.CreateDirectory(dir);
            _dataDirectory = dir;
        }
        return _dataDirectory;
    }

    private static string SettingsPath() => Path.Combine(DataDirectory(), "settings.json");

    public static AppSettings Load()
    {
        try
        {
            var path = SettingsPath();
            if (File.Exists(path))
            {
                var loaded = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), JsonOptions);
                if (loaded is not null)
                {
                    // v2 迁移：主路径改为「发现即自动收文件」，避免老配置仍只开浏览器
                    if (loaded.SettingsVersion < 2)
                    {
                        loaded.SettingsVersion = 2;
                        loaded.AutoDownloadOutbox = true;
                        loaded.AutoOpenBrowser = false;
                        loaded.Save();
                    }
                    // v3 迁移：默认开机自启 + 发现手机自动打开网页，用户无需任何手动设置
                    if (loaded.SettingsVersion < 3)
                    {
                        loaded.SettingsVersion = 3;
                        loaded.AutoOpenBrowser = true;
                        loaded.AutoDownloadOutbox = true;
                        loaded.StartupDefaultApplied = false;
                        loaded.Save();
                    }
                    // v4 迁移：托盘改常驻后关闭「自动弹浏览器」，只保留「自动收文件 + 气泡提示」。
                    // 常驻场景下 v3 的默认值会让手机每次碰标签都在电脑上弹窗抢焦点。
                    if (loaded.SettingsVersion < 4)
                    {
                        loaded.SettingsVersion = 4;
                        loaded.AutoOpenBrowser = false;
                        loaded.AutoDownloadOutbox = true;
                        loaded.Save();
                    }
                    // v5 迁移：把「实时同步输入（边打边传）」默认打开。
                    //
                    // 2026-11-30 事故：MSIX 打包实例的 settings.json 里该项是 false（旧默认落盘），
                    // 于是文字只走「2 秒 HTTP 轮询」；手机一进后台被系统冻结，轮询必然超时 →
                    // 现象正是「换了网络后文字边打边传失效，但文件和图片照常」。
                    // 实时帧本应走中继推送（不依赖手机能否被 HTTP 访问），因此该项必须默认开。
                    if (loaded.SettingsVersion < 5)
                    {
                        loaded.SettingsVersion = 5;
                        loaded.RealtimeSync = true;
                        loaded.Save();
                    }
                    // v6 迁移（2026-12-06 跨网静默失效根因）：
                    // 房间号原本是「首次运行随机生成 + 只存在包数据目录」。
                    // MSIX 换包身份/重装/换数据目录后 pcQrId 会重新随机，
                    // 而手机保存的是上次扫码时的房间号 → 两端房间不一致，
                    // 跨网时手机入错房间，电脑一个字节都收不到（同网走局域网所以看不出来）。
                    // 改为从 Windows MachineGuid 确定性派生：同一台机器重装也保持不变。
                    if (loaded.SettingsVersion < 6)
                    {
                        loaded.SettingsVersion = 6;
                        loaded.PcQrId = DeriveStableQrId();
                        loaded.Save();
                    }
                    return loaded;
                }
            }
        }
        catch
        {
            // 配置损坏时用默认值，不阻塞启动
        }
        // 首次运行：直接使用 v3 默认值（自动打开网页 + 自动收文件 + 首次启动时注册开机自启）
        return new AppSettings { SettingsVersion = 3 };
    }

    /// <summary>
    /// 从 Windows MachineGuid 确定性派生房间号（2026-12-06）。
    ///
    /// 为什么需要：房间号原本「首次运行随机生成 + 只存在包数据目录」，
    /// MSIX 换包身份/重装/换数据目录后会重新随机，而手机保存的是上次扫码的房间号，
    /// 两端房间不一致 → 跨网时手机入错房间，电脑一帧都收不到（同网走局域网看不出）。
    ///
    /// 格式与旧值保持一致：pc_&lt;8 位&gt;_&lt;16 位&gt;，长度校验不受影响。
    /// 读不到 MachineGuid（极端情况）时退回随机，保证功能不阻塞。
    /// 安全说明：MachineGuid 本机可读，因此房间号对「已取得本机访问权」的人是可推算的；
    /// 但此时对方已具备更高权限，且中继只做同房间转发，风险可接受。
    /// </summary>
    public static string DeriveStableQrId()
    {
        try
        {
            var machineGuid = ReadMachineGuid();
            if (!string.IsNullOrWhiteSpace(machineGuid))
            {
                var seed = machineGuid.Trim().ToLowerInvariant() + "|tiechuan-room-v1";
                var hash = SHA256.HashData(Encoding.UTF8.GetBytes(seed));
                var hex = Convert.ToHexString(hash).ToLowerInvariant();
                return $"pc_{hex[..8]}_{hex[8..24]}";
            }
        }
        catch
        {
            // 读取失败退回随机，不让房间号成为启动阻塞点
        }
        var random = Guid.NewGuid().ToString("N");
        return $"pc_{random[..8]}_{random[8..24]}";
    }

    /// <summary>读 HKLM\SOFTWARE\Microsoft\Cryptography\MachineGuid（64 位视图，避免 WOW64 重定向）</summary>
    private static string ReadMachineGuid()
    {
        using var key = Microsoft.Win32.RegistryKey.OpenBaseKey(
            Microsoft.Win32.RegistryHive.LocalMachine,
            Microsoft.Win32.RegistryView.Registry64);
        using var sub = key.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
        return sub?.GetValue("MachineGuid") as string ?? string.Empty;
    }

    public void Save()
    {
        try
        {
            File.WriteAllText(SettingsPath(), JsonSerializer.Serialize(this, JsonOptions));
        }
        catch
        {
            // 写配置失败不影响主流程
        }
    }
}
