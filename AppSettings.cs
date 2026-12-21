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
    /// 过时投递闸门总开关（默认开启，2026-12-06 用户要求）。
    ///
    /// 开启后：手机端创建的投递帧（文字 / 文件）超过
    /// <see cref="StaleDeliveryWindowSeconds"/> 仍未送达，就只 ack 作废，
    /// 不再补投、不再重新下载 —— 用户当时没传成功的内容，晚到只会是垃圾信息。
    /// 关闭后完全恢复旧的「无限期补投」行为（排障 / 回滚用）。
    /// </summary>
    public bool DropStaleDeliveries { get; set; } = true;

    /// <summary>
    /// 过时窗口（秒）：从手机端创建帧的时刻算起，超过该时长仍未送达即作废。
    /// 默认 30 秒（用户明确要求）。设 0 等价于关闭闸门。
    ///
    /// 注意：本窗口只约束「帧的年龄」，**不约束单次下载耗时** ——
    /// 几 MB 文件经热点上传需要 20~60 秒，那个等待上限是
    /// TrayContext.CloudPendingWaitMs（45 秒），两者互不影响（见 HANDOFF 1.4）。
    /// </summary>
    public int StaleDeliveryWindowSeconds { get; set; } = 30;

    /// <summary>
    /// 实时同步输入（边打边传）：手机端打字停顿约 300ms 就推送，电脑端做差分注入，
    /// 包括按退格镜像删除。默认关闭——这会把输入中的草稿也实时送到电脑，
    /// 属于需要用户主动选择的高打扰模式。老配置无此键时保留默认 false。
    /// </summary>
    public bool RealtimeSync { get; set; }

    /// <summary>
    /// 是否允许手机遥控这台电脑（2026-12-16 P0，默认关闭）。
    /// 关闭时拒绝所有中继遥控帧（含旧触控板 move/click/active）；
    /// 开启时生成配对密钥，经局域网轮询的 rk 参数下发给手机，中继帧凭 HMAC 验签执行。
    /// </summary>
    public bool RemoteControlEnabled { get; set; }

    /// <summary>
    /// 遥控配对密钥（64 位 hex）。开启遥控时生成、关闭时清空；
    /// 中继帧签名与验签的 HMAC 密钥直接用该 hex 字符串的 UTF-8 字节（两端一致）。
    /// </summary>
    public string RemoteControlKey { get; set; } = string.Empty;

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

    /// <summary>
    /// 最近一次写入计划任务时记录的启动命令行（StartupCommand()）。
    /// 用途：升级换目录后计划任务仍指向旧 exe（2026-12-15 真实故障），
    /// 启动时对比该值与当前 StartupCommand()，不一致就重写任务实现自愈。
    /// </summary>
    public string StartupTaskTarget { get; set; } = string.Empty;

    /// <summary>下载目录；空则用系统「下载」文件夹（2026-11-24 用户明确要求）</summary>
    public string DownloadFolder { get; set; } = string.Empty;

    /// <summary>没有发现手机时，「接收文件」是否自动改为打开云端取件页</summary>
    public bool FallbackToCloudPage { get; set; } = true;

    // ===== LocalSend 互传（2026-12-12）=====

    /// <summary>是否开启 LocalSend 接收端（默认关闭，用户手动打开）。</summary>
    public bool LocalSendEnabled { get; set; }

    /// <summary>在附近设备里显示的名称（空则用计算机名）。</summary>
    public string LocalSendAlias { get; set; } = string.Empty;

    /// <summary>
    /// 是否要求 PIN（默认开启，2026-12-13 用户要求）。
    /// 为什么默认开：LocalSend 端口对同网段完全开放，不校验 PIN 的话
    /// 任何人知道 IP 就能往本机 Downloads\LocalSend 塞文件。
    /// </summary>
    public bool LocalSendRequirePin { get; set; } = true;

    /// <summary>
    /// 收藏的设备（每项格式 "别名|IP|端口"）。
    /// 用途：AP 隔离或组播被禁时看不到设备，可直接发给收藏的地址。
    /// </summary>
    public List<string> LocalSendFavorites { get; set; } = new();

    /// <summary>4 位数字 PIN（空则启动时自动生成 4 位随机数并保存）。</summary>
    public string LocalSendPin { get; set; } = string.Empty;

    /// <summary>LocalSend 收到的文件保存目录（空则用 下载\贴传\LocalSend）。</summary>
    public string LocalSendSaveDir { get; set; } = string.Empty;

    [JsonIgnore]
    /// <summary>实际生效的显示名：空则回落到「贴传 - 计算机名」。</summary>
    public string ResolvedLocalSendAlias =>
        string.IsNullOrWhiteSpace(LocalSendAlias)
            ? $"贴传 - {Environment.MachineName}"
            : LocalSendAlias.Trim();

    [JsonIgnore]
    /// <summary>实际生效的保存目录：空则回落到「下载\贴传\LocalSend」。</summary>
    public string ResolvedLocalSendSaveDir =>
        string.IsNullOrWhiteSpace(LocalSendSaveDir)
            ? Path.Combine(DefaultDownloadFolder(), "LocalSend")
            : LocalSendSaveDir;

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
                        // 房间号统一在下方「整机唯一」归一化里修正（2026-12-21）
                        loaded.Save();
                    }

                    // v7 迁移（2026-12-08）：双击发送武装窗口 4 秒 → 5 秒。
                    // 老配置里存的 4000 就是旧默认值（用户无从自定义到 4 秒这个具体数），
                    // 因此按「未改过」处理，一并升到 5000；其它值视为用户自定义，保持不动。
                    if (loaded.SettingsVersion < 7)
                    {
                        loaded.SettingsVersion = 7;
                        if (loaded.VoiceSendArmWindowMs == 4000)
                        {
                            loaded.VoiceSendArmWindowMs = 5000;
                        }
                        loaded.Save();
                    }

                    // 房间号「整机唯一」（2026-12-21「未连上电脑自动恢复」根因修复）：
                    // 上面 v6 迁移只在版本 < 6 时执行一次，而历史数据目录（release\framework、
                    // release\win-x64、bin\... 等）各自落过不同的旧/随机房间号；版本升到 6/7 后
                    // 永远不会再被纠正，实测同机两目录房间号不同（pc_4965… vs pc_ce97…），
                    // 手机停留在旧房间、收不到电脑帧 → 显示「未连上电脑」。
                    // 改为每次加载都以 MachineGuid 确定性派生值为准，跨目录/跨版本/重装都一致；
                    // 读不到 MachineGuid（派生返回空串）时保留原值，避免每次启动都换房间。
                    var stableRoom = DeriveStableQrId();
                    if (stableRoom.Length > 0 && loaded.PcQrId != stableRoom)
                    {
                        loaded.PcQrId = stableRoom;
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
    /// 读不到 MachineGuid（极端情况）时返回空串，由调用方决定保留旧值或回退随机，
    /// 绝不能在这里每次返回新随机值——否则调用方每次启动都会换房间（2026-12-21）。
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
            // 读取失败返回空串，由调用方回退，避免房间号成为启动阻塞点
        }
        return string.Empty;
    }

    /// <summary>生成随机房间号（仅在读不到 MachineGuid 时兜底一次并持久化）</summary>
    public static string NewRandomQrId()
    {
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

    // ===== 屏幕批注（FR-61，2026-12-17）=====

    /// <summary>开启屏幕批注的全局热键（默认 Ctrl+Alt+S；留空 = 不注册热键）。</summary>
    public string ScreenAnnotationHotkey { get; set; } = "Ctrl+Alt+S";

    /// <summary>批注素材保存目录；空 = 应用数据目录下的 screen-annotations。</summary>
    public string ScreenAnnotationSaveDir { get; set; } = string.Empty;

    /// <summary>批注素材自动清理的保留天数；0 = 不自动清理（默认）。</summary>
    public int ScreenAnnotationAutoCleanDays { get; set; }

    /// <summary>
    /// 批注会话期间是否把语音转写写入当前选中标记的说明（默认开）。
    /// 关掉后语音注入行为回到会话外的老样子（写入当前焦点窗口）。
    /// </summary>
    public bool ScreenAnnotationVoiceNoteEnabled { get; set; } = true;

    /// <summary>实际生效的批注素材保存目录（不落盘）。</summary>
    [JsonIgnore]
    public string ResolvedScreenAnnotationDir =>
        string.IsNullOrWhiteSpace(ScreenAnnotationSaveDir)
            ? Path.Combine(DataDirectory(), "screen-annotations")
            : ScreenAnnotationSaveDir.Trim();

    // ===== 语音输入（中键长按说话）=====

    /// <summary>发送键：普通回车（默认）。聊天工具里 Enter 即发送。</summary>
    public const string VoiceSendKeyEnter = "Enter";

    /// <summary>发送键：Ctrl+Enter（企业微信 / Teams 等以 Ctrl+Enter 发送的工具）</summary>
    public const string VoiceSendKeyCtrlEnter = "CtrlEnter";

    /// <summary>发送键：Shift+Enter（换行不发送）</summary>
    public const string VoiceSendKeyShiftEnter = "ShiftEnter";

    /// <summary>触发模式：按住说话，松开出字</summary>
    public const string VoiceModeHold = "Hold";

    /// <summary>触发模式：按一下开始、再按一下结束（中途可以松手）</summary>
    public const string VoiceModeToggle = "Toggle";

    /// <summary>语音输入总开关（默认关闭，需用户主动打开；打开时才会装全局鼠标钩子）。</summary>
    public bool VoiceInputEnabled { get; set; }

    /// <summary>触发模式：<see cref="VoiceModeHold"/>（默认）或 <see cref="VoiceModeToggle"/>。</summary>
    public string VoiceTriggerMode { get; set; } = VoiceModeHold;

    /// <summary>中键长按阈值（毫秒）：低于它的按下按普通中键点击处理，原样放行。</summary>
    public int VoiceHoldThresholdMs { get; set; } = 300;

    /// <summary>
    /// 完全接管中键（默认关闭）。关闭时短按中键照旧放行，浏览器自动滚动不受影响；
    /// 打开后按下/抬起都吞掉，代价是中键在浏览器里的原功能全部失效。
    /// </summary>
    public bool VoiceTakeOverMiddleClick { get; set; }

    /// <summary>是否允许「双击左键 = 发送」（默认开启，仅在 5 秒武装窗口内且前台窗口未变时生效）。</summary>
    public bool VoiceSendOnDoubleClick { get; set; } = true;

    /// <summary>
    /// 双击左键的武装窗口（毫秒），默认 5000。
    /// 2026-12-08 由 4000 调整为 5000：实测用户说完一段话后，思考/移光标常超过 4 秒，
    /// 4 秒窗口偏紧导致「明明双击了却没发送」。窗口过长又会误发，5 秒是折中值。
    /// </summary>
    public int VoiceSendArmWindowMs { get; set; } = 5000;

    /// <summary>发送键种类，见 VoiceSendKey* 常量。</summary>
    public string VoiceSendKey { get; set; } = VoiceSendKeyEnter;

    /// <summary>注入后是否补一个空格（连续口述不粘连）。</summary>
    public bool VoiceAddTrailingSpace { get; set; } = true;

    /// <summary>单次录音上限（秒），防误触长按无限录。</summary>
    public int VoiceMaxSeconds { get; set; } = 60;

    /// <summary>识别语言：auto / zh / en。短句纯英文时 auto 可能误判，可手动锁定。</summary>
    public string VoiceLanguage { get; set; } = "auto";

    /// <summary>模型根目录（默认 D 盘，遵循全局 §17；不可写时自动回落到应用数据目录）。</summary>
    public string VoiceModelDir { get; set; } = @"D:\PengchuanTray\models";

    /// <summary>
    /// 语音模型的下载基址（自有 CDN，以 / 结尾）。
    ///
    /// 默认指向 `https://share.ailinkfree.com/t/models/`：
    /// 需要在该目录放两个文件 —— `sensevoice.tar.bz2`（整包，含 model.int8.onnx + tokens.txt）
    /// 与 `silero_vad.onnx`。未上传前会 404，程序自动回落到国内镜像 hf-mirror，
    /// 因此「先上线、后上传」也不会阻塞用户。
    ///
    /// 为什么不用 GitHub：国内基本不可达（2026-12-07 用户明确要求）。
    /// 留空则只用国内镜像。
    /// </summary>
    public string VoiceModelBaseUrl { get; set; } = "https://share.ailinkfree.com/t/models/";

    /// <summary>
    /// 备用触发键（键盘），默认关闭。
    ///
    /// 为什么需要它（2026-12-06 实测）：Scribe 等程序也装 WH_MOUSE_LL 且 suppress=true，
    /// 会先把中键事件吞掉，导致排在后面的钩子永远收不到——长按中键就毫无反应。
    /// 低级钩子之间**无法抢占优先级**，所以给自己留一条不受鼠标争抢的备用通道。
    /// 取值：空 = 关闭；否则为 Keys 名（如 "F8"、"F9"、"ScrollLock"）。
    /// **默认 F8**：中键被 Scribe 抢占时（2026-12-06 实测），这是唯一还能用的触发方式。
    /// </summary>
    public string VoiceFallbackKey { get; set; } = "F8";

    /// <summary>备用键是否已启用（空字符串等价于关闭）。</summary>
    public bool HasFallbackKey => !string.IsNullOrWhiteSpace(VoiceFallbackKey);

    /// <summary>
    /// 「发送」热键，默认 F9。空 = 关闭。
    ///
    /// 为什么需要它：双击左键发送依赖全局鼠标钩子，而 MSIX 打包版的 AppContainer
    /// 会静默丢弃钩子回调（2026-12-06 实测），打包版里收不到任何左键事件，
    /// 双击发送不可能成立。热键在打包版里可靠，因此留一条等效通道。
    /// </summary>
    public string VoiceSendHotkey { get; set; } = "F9";

    /// <summary>
    /// 解析实际可用的模型根目录：优先配置值，建不出目录就回落到
    /// <see cref="DataDirectory"/> 下的 models（MSIX 只读安装目录也能用）。
    /// </summary>
    public string ResolveVoiceModelDir()
    {
        var configured = string.IsNullOrWhiteSpace(VoiceModelDir)
            ? @"D:\PengchuanTray\models"
            : VoiceModelDir.Trim();
        try
        {
            Directory.CreateDirectory(configured);
            return configured;
        }
        catch
        {
            var fallback = Path.Combine(DataDirectory(), "models");
            try
            {
                Directory.CreateDirectory(fallback);
            }
            catch
            {
                // 连回退目录都建不出：返回路径让上层报「模型未就绪」，不要在这里抛
            }
            return fallback;
        }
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
