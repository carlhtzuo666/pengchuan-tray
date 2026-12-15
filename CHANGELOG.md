## [0.7.1] - 2026-12-15

### 托盘「打不开」修复（根因：旧计划任务指向旧路径）

- 现象：双击 `D:\PengchuanTray\PengchuanTray.exe` 没反应，`startup.log` 反复记录
  「已有一个托盘实例在运行（另有 1 个），本次启动退出」。
- 根因：计划任务「贴传助手」是 2026-12-07 在 `D:\outputs\release-smoke\` 调试时注册的旧任务，
  其 Action 指向 `D:\outputs\release-smoke\PengchuanTray.exe`（旧 0.4.3）。每次登录它先拉起旧实例，
  新 exe 启动时按同名进程判重静默退出；`StartupDefaultApplied=true` 又使默认自启不会重写任务。
  启动文件夹里还有旧版快捷方式 `贴传助手.lnk`，与任务同时拉起两个实例。
- 修复：
  - `AppSettings.StartupTaskTarget` 记录最近写入任务的启动命令行（仅作日志诊断）；
  - `TrayContext.EnsureDefaultStartup()` 任务存在时每次启动都按当前 `StartupCommand()` 重写，
    确保 Execute 始终指向当前 exe；
  - `TrayContext.ClearLegacyStartupShortcut()` 清理启动文件夹旧快捷方式，登录自启统一走计划任务；
  - `Program.Main` 重复实例判定：同名进程若来自不同路径（旧副本），结束旧副本并由新版本接管；
    同路径多实例仍静默让位，避免开机弹窗。
- 补充修复（2026-12-15 下午实测）：`schtasks /create` 生成的任务默认带
  `DisallowStartIfOnBatteries=true` 与 `StopIfGoingOnBatteries=true`，笔记本用电池时
  登录自启和手动触发都会被任务计划静默排队（任务 State 停在 `Queued`、进程不启动）；
  默认 `ExecutionTimeLimit=PT72H` 还会在 72 小时后强杀常驻托盘。
  `TrayContext.SetStartup()` 改为导入任务 XML（`BuildStartupTaskXml()`），
  显式关闭电池限制、把执行时限设为 `PT0S`，其余保持 `onlogon` + 30 秒延时。

## [0.7.0] - 2026-12-13

按用户指定顺序补齐 LocalSend 三处短板：**PIN 保护 → 目录发送 → 收藏/手动 IP**。

### PIN 保护（默认开启）

- `AppSettings`：`LocalSendRequirePin`（默认 **true**）、`LocalSendPin`（首次启用时自动生成 4 位数字并落盘）
- 接收端 `LocalSendServer.RequiredPin`：`prepare-upload` 阶段校验 `?pin=`，
  **不带或填错一律 401**，不建会话（协议约定）
- 托盘菜单新增「LocalSend：PIN 保护（开）· 5901」开关 +「重新生成 PIN」
- 发送端（PC 窗口 / 手机页面）各加「对方 PIN」输入框，401 时提示「对方开启了 PIN 保护」

> 为什么默认开：端口 53317 对同网段完全开放，不校验就能被任意人塞文件到 `Downloads\LocalSend`。

### 目录发送

- 发送端 `ExpandPaths()`：目录递归展开，相对路径随 `fileName` 传递（与官方 CLI 行为一致）
- 接收端 `SanitizeRelativePath()`：允许子目录，逐段净化并**丢弃 `..`**，防目录穿越
- 右键菜单新增**文件夹**动词（`Directory\shell`，文件用 `*`），卸载时一并清理

### 收藏 / 手动 IP

- `AppSettings.LocalSendFavorites`：每项 `别名|IP|端口`
- 发送窗口新增「收藏」「手动 IP」两个按钮；扫描不到设备时可手填 `IP[:端口]` 直连
- 收藏设备在列表里即使当前扫不到也会出现（`DeviceType=收藏`）

### 与官方 LocalSend 1.19.1 的互通（2026-12-13 实测后修复三处）

拿官方 Windows 客户端（GUI v1.19.1 + CLI）实测双向互通，暴露出三个真问题并已修复：

1. **官方强制 mTLS，而 schannel 不发我们的证书** —— 现象：TLS 握手"成功"、请求立刻被 RST，
   极具误导性。根因三连：
   - rustls 服务端的 CA 提示是 `CN=LocalSend User`，schannel 只发「签发者匹配提示」的证书
     → 证书 CN 必须对齐官方（协议本身只看指纹，不校验 CN）；
   - EKU 必须含 clientAuth（只有 serverAuth 时被静默丢弃）；
   - 私钥必须在真实密钥容器（PFX 持久化 PersistKeySet）—— 与服务端临时密钥坑同类。
   证书因此重新生成（CN=LocalSend User + 双 EKU），旧格式证书启动时自动检测并替换。
2. **官方上传用 chunked 编码** —— 我方只认 Content-Length，把官方 GUI/CLI 的上传全拒成 400。
   已实现 HTTP/1.1 chunked 解码（边收边算 SHA-256）。
3. **我方 register 回包没带客户端证书** —— 同一 mTLS 根因，日志里表现为"向 X 自报异常"。
   已挂上身份证书，回包正常。

兼容性事实（写进说明书）：
- 官方 CLI **明确不支持发送带 PIN**（输出原话 `PIN required (not supported by the CLI)`）——
  贴传开 PIN 时官方 CLI 发不过来，这是对方能力边界，不是我方缺陷；托盘菜单可关 PIN。
- 端口共存实测通过：官方占 53317 时贴传自动回落 53318，announce 声明新端口，
  官方据此发现并连接贴传；反向 CLI `--port 53319` 同机共存正常。

### 验证

- 互通实测（官方 v1.19.1 GUI + CLI）：
  - 场景 A 贴传→官方：官方 receive_history 记录 `compat-test.txt 50字节 senderAlias=贴传电脑`，文件落盘一致
  - 场景 B 官方 CLI→贴传：`Sent 1 file (60 B)` + 我方日志 `已收到 …（60 字节）` + 内容一致
  - 发现双向：官方 Send 页显示「贴传-本机测试」；我方扫到官方（Fresh Orange）与 CLI（30-0001-23266）
- PIN：harness 7 项断言全过（不填→401 且不落盘、填错→拒绝、填对→成功且内容一致）；
  装机后真实 `POST /prepare-upload` 不带 PIN → **HTTP 401**
- 目录：harness 8 项断言全过（`folder/a.txt`、`folder/sub/b.txt` 结构还原、内容一致、
  `../../escaped.txt` 被拦在保存目录内）
- 装机：0.7.0 签名 Valid；PIN 自动生成 `5901` 并写入设置；日志 `PIN=已启用`；
  `Directory\shell\PengchuanLocalSend` 命令正确
- 未验证：收藏/手动 IP 的窗口交互（仅编译通过），待人工点一次
## [0.6.0] - 2026-12-13

**LocalSend 双向打通**：电脑也能主动把文件发给装了 LocalSend 的手机 / 平板 / 电脑。

### 背景

0.5.x 只做了 PC 端**接收**，手机端 0.5.x 做**发送**——「互通」还差一半。
本次补上 PC 发送，右键文件即可发到附近设备。

### 新增

- `LocalSend/LocalSendSender.cs`：PC 端发送方
  - `DiscoverAsync()`：按协议 §3.2 单播探测本机 /24 网段（并发 32、单请求 700ms），
    列出附近 LocalSend 设备；本机会被标记 `[本机]`
  - `SendAsync()`：先算 SHA-256 → `prepare-upload` 拿 sessionId/token → 流式 `upload`
  - 复用 `LocalSendProtocol` / `LocalSendCertificate`，与接收端协议实现同一份
- `LocalSend/LocalSendSendForm.cs`：设备选择窗口（扫描 → 列表 → 发送 → 结果），
  回车＝发送（`AcceptButton`），双击设备也可发送
- 新增右键菜单动词 `HKCU\Software\Classes\*\shell\PengchuanLocalSend`
  - 菜单文字：**用贴传发到附近设备（LocalSend）**
  - 命令：`"...\PengchuanTray.exe" --localsend-send "%1"`
  - 与既有「用贴传发送到手机」并列，互不影响（一个走贴传自有协议，一个走 LocalSend）
- `Program.cs` 新增 `--localsend-send` 分派，**同样放在单实例判定之前**
  （否则第二个进程会被判「已有实例」静默退出，表现为右键没反应）
- 卸载右键菜单时一并清理这个新动词

### 验证

- 自动化链路（本进程同时起接收端 + 发送方）：扫描到设备 → 发送 → 对端落盘 → 内容一致，6 项断言全过
- 真实右键调用：`--localsend-send <文件>` 拉起窗口（标题「用贴传发到附近设备（LocalSend）」）
  → 列表显示 `[本机] 贴传-本机测试 · desktop · 192.168.3.12:53317` → 发送
  → 托盘日志 `LocalSend 已收到：uirightclick-test.txt（72 字节，来自 贴传电脑）`，内容核对一致
- 注册表核对：两个动词的菜单文字、命令、MultiSelectModel 均正确
## [0.5.0] - 2026-12-12

**接入 LocalSend 协议（PC 端）**：装了 LocalSend 的手机 / 电脑可以直接把文件发给贴传电脑端。

### 背景

LocalSend 是 AirDrop 替代的事实标准（GitHub 10 万+ star）。接入后贴传从"自家生态"变成
"开放生态的一个节点"：iPhone、Mac、Linux、Android 上装 LocalSend 的用户无需装贴传，
就能在「附近设备」里看到本机并直接发文件。

按用户决定：PC 端先做完整互传；手机端只做"发送方"（客户端 TLS 有支持，服务端 TLS 有风险），
接收方向仍走贴传自有协议。

### 新增

- `LocalSend/LocalSendProtocol.cs`：协议 v2.2 数据契约（announce / register / prepare-upload / upload）
- `LocalSend/LocalSendCertificate.cs`：自签名 HTTPS 证书的生成与持久化，fingerprint=SHA-256(DER)
- `LocalSend/LocalSendServer.cs`：TcpListener + SslStream 自建 HTTPS 服务（最小 HTTP/1.1 解析），
  会话 / token 校验 / 流式落盘 / sha256 校验 / 重名自动加序号 / 文件名净化防目录穿越
- `LocalSend/LocalSendService.cs`：多播发现（224.0.0.167:53317）+ 向对端 register 的双向发现
- 托盘菜单：「LocalSend 互传（附近设备可发给我）」「打开 LocalSend 接收目录」
- `AppSettings`：`LocalSendEnabled` / `LocalSendAlias` / `LocalSendSaveDir`
- 收到文件弹气泡提示；换网（NetworkAddressChanged）时重新广播

### 关键实现决策

- **不用 HttpListener**：它做 HTTPS 需要 netsh 预绑定证书 + 管理员权限，而托盘是 asInvoker。
  改用 TcpListener + SslStream，只需进程持有证书私钥，零管理员、零新依赖。
- **证书必须经 PFX 重新加载**：`CertificateRequest.CreateSelfSigned` 得到的私钥是临时密钥，
  Windows Schannel 拒绝做服务端握手（实测报 "the platform does not support ephemeral keys"）。
  必须 `X509CertificateLoader.LoadPkcs12FromFile(..., PersistKeySet)` 让私钥落进密钥容器。
- **不周期性广播**（全局 §16）：只在启动、换网、用户开开关时各广播一次。

### 修复

- 插入 LocalSend 设置项时误把 `ResolvedDownloadFolder` 的 `[JsonIgnore]` 顶给了
  `LocalSendEnabled`，导致该开关既不读取也不保存（表现为别名正确、开关恒为 false）。
  已把 `[JsonIgnore]` 归还给三个计算属性。

### 验证

- 协议级（真实 LocalSendServer + 模拟客户端，17 项断言全过）：HTTPS 握手、register 回传、
  info、prepare-upload 分配 session/token、upload 落盘与内容一致、重名加序号、
  错 token→403、sha256 不符→422 且不留残文件。
- 装机实测：0.5.0 签名版安装后开启开关，`0.0.0.0:53317` 监听、
  `https://127.0.0.1:53317/api/localsend/v2/info` 返回正确别名/协议/指纹、多播已加入网卡。
## [0.4.5] - 2026-12-12

**解决 SmartScreen 拦截**（用户侧缓解）+ 收敛 CI 流程 + 补齐 SignPath 申请材料。

### 背景

用户双击从网上下载的 exe 时被拦：
`Microsoft Defender SmartScreen prevented an unrecognized app from starting`。
根因是两个条件叠加：① 证书是**自签名**（未装该根证书的机器判定为未知发布者）；
② 文件带 **Mark-of-the-Web**（HTTPS 下载），触发 SmartScreen 信誉检查。
`Get-AuthenticodeSignature = Valid` 只说明文件未被篡改，不代表发布者可信 —— 自签名永远过不了 SmartScreen。

### 用户侧缓解（本次上线）

- 包内新增 `首次运行-解除锁定.cmd`：双击即对本目录递归 `Unblock-File`（GBK 编码，避免 cmd 中文乱码）。
- 包内 `使用说明.txt` 新增「零、安装前必做」：右键 ZIP → 属性 → 勾「解除锁定」→ 再解压（一次即永久生效）；
  另附 7-Zip 解压、PowerShell `Unblock-File` 两种等价做法。
- 下载页新增同内容提示区块，并说明「解除标记后仍可能显示『未知发布者』字样，但不再阻止运行」。

### CI 收敛

- 删除三个功能重叠的 workflow（`release-signpath.yml`、`sign-release.yml`、误建的 `release-sign.yml`），
  统一为 `build.yml`：main/PR/tag/手动触发；tag + 配置 SignPath 变量时签名并创建 Release。
- `build.yml` 发布参数对齐当前唯一发布形态：`IncludeNativeLibrariesForSelfExtract=false`
  （原生库外置、启动不解压到 %TEMP%）。旧 workflow 用的是 `true`，那正是 EDR 最敏感的行为。

### 申请材料

- 新增 `THIRD_PARTY.md`：依赖与许可证清单（全部 Apache-2.0 / MIT，无专有组件），供 SignPath 审查引用。
- `docs/SIGNPATH-APPLICATION.md` 新增 §八：SmartScreen 根因、用户侧缓解、CI 收敛说明、提交前注意事项；
  检查清单按现状修正（CI 与 GitHub Release 已具备）。
- README `Code signing policy` 章节按事实改写：**不再声称已由 SignPath 签名**，
  明确当前为自签名并说明用户侧做法（提交材料与事实不一致会被视为虚假陈述）。
## [0.4.4] - 2026-12-08

**双击左键发送窗口：4 秒 → 5 秒**（用户实测反馈 4 秒偏紧）。

### 变更

- `AppSettings.VoiceSendArmWindowMs` 默认值 4000 → 5000；`DictationController.SendArmWindowMs` 同步改 5000。
- 新增 **v7 配置迁移**：老配置里存的 4000 就是旧默认值，按「未自定义」处理并升到 5000；
  其它数值视为用户自定义，保持不动。迁移后 `settingsVersion=7`。
- 启动日志增加武装窗口值，便于用户自查：
  `语音输入已启动：… 双击发送窗口=5000ms …`
- 同步文案：`scripts/readme-single.txt`（包内使用说明）、`docs/开发说明书.md`。

### 为什么

用户反馈「说完话 4 秒内双击经常来不及」：说完一段话后还要瞄一眼屏幕、移动鼠标，
4 秒窗口偏紧，表现为「明明双击了却没发送」。窗口过长又会误发，取 5 秒折中。

### 验证

- 时序断言（真实控制器 + 桩端口）：注入后立即 armed=True；**4.5 秒仍 True**
  （旧值 4000 在此已失效，正是用户抱怨的区间）；5.5 秒 False；F9 显式发送路径可达。
- 装机验证：0.4.4 已签名（Valid / CN=Tiechuan Assistant）并覆盖安装；
  配置自动迁移 v6→v7、4000→5000；启动日志显示 `双击发送窗口=5000ms`。
## [0.4.3] - 2026-12-07

**发布形态收敛为单一版本**，并改用自签名证书签名后分发。

### 变更

- `scripts/build-release.ps1` 重写：只产出一个形态
  **自包含 + 原生库外置**（`--self-contained true` + `PublishSingleFile=true`
  \+ `IncludeNativeLibrariesForSelfExtract=false` + `EnableCompressionInSingleFile=true`）。
  流程：publish → 签名 → 校验清单 → zip，一步到底。
- 删除 `Publish-Variant`（framework / self-contained 两形态）与 `Publish-Compatible`，
  以及只被它们使用的 `scripts/launcher-compatible.cmd`、`scripts/readme-compatible.txt`。
- 新增 `scripts/readme-single.txt` → 打进发布包作为「使用说明.txt」
  （含安装、安全提示、语音输入用法、手机互传、卸载、日志位置）。
- 校验清单改用 **UTF-8 带 BOM** 写出：原来用 `-Encoding ASCII`，
  把中文文件名 `使用说明.txt` 写成 `????.txt`，校验清单直接失效。
- 发布包已用 `signing\tray-code-signing.pfx` 签名（`CN=Tiechuan Assistant`，Status=Valid）。

### 为什么只发一个版本（实测数据，zip = 真实下载量）

| 形态 | 文件数 | zip 下载量 | 要装 .NET 10 | 启动解压到 %TEMP% |
|---|---|---|---|---|
| 框架依赖单文件（旧标准版） | 1 | 15.1 MB | ✅ 要 | ✅ 会 |
| 自包含单文件 | 1 | 56.1 MB | ❌ | ✅ 会 |
| 自包含松散 | 232 | 61.9 MB | ❌ | ❌ |
| **自包含 + 原生库外置（当前）** | **3** | **56.4 MB** | ❌ | ❌ |

结论：各形态下载量差距已缩到几 MB（ASR 原生库占大头），而「要装 .NET 10」和
「解压到 %TEMP%（EDR 敏感）」是两个真实失败点。当前形态同时消掉两者，下载量几乎不变，
所以「兼容版」「完整包」都不再有存在理由。

### 站点

下载中心从「三选一 + 一句话选版本」改成单一入口，并说明自签名提示与校验值位置。
## [0.4.2] - 2026-12-07

**删除国内镜像兜底**（用户要求）：模型下载只认自有 CDN。

### 变更

- `ModelStore` 移除 `hf-mirror` 相关全部代码：`MirrorModelUrl` / `MirrorTokensUrl` /
  `MirrorVadUrl`、`ModelSource` 多源抽象、`BuildSources()`、`TryDownloadFromAsync()` 的镜像分支。
  下载流程简化为「自有 CDN 整包 → 解压 → 校验 → 补 VAD」。
- 下载失败不再静默回落到低质量模型，而是**明确失败 + 给出指引**
  （检查 CDN 是否已上传，或改用本地导入）。
- 顺手修掉 `LowLevelMouseGestureSource._evtSwallowed` 死字段告警（CS0649）：
  中键按下拦截时真实累加，诊断里的「拦截数」现在有值。

### 为什么删

1. **质量差**：镜像只有 2025-09-09「粤语增强」版，中英混说明显劣于官方 2024-07-17。
   实测同一句中文：官方 `function / async / unit` 全对，镜像识别成
   `方UCTION / ASYNK / UNIQUE`。这是「中英混说」核心场景的致命退化。
2. **速度也不占优**：镜像单流约 0.5 MB/s，不比自有 CDN 并行下载快。

宁可明确失败，也不给用户一个更差的模型（静默降级 = 静默失效）。
# 变更日志

本项目遵循 [语义化版本](https://semver.org/lang/zh-CN/)。版本号以 `PengchuanTray.csproj` 的 `<Version>` 为唯一事实源。

格式参考 [Keep a Changelog](https://keepachangelog.com/zh-CN/)。

> 说明：0.2.12–0.2.31 的改动记录散落在 `HANDOFF` 与 git log 中，本文件自 0.2.32 起恢复维护。

## [0.4.1] - 2026-12-07

新增「下载模型」菜单 + **模型下载改用国内源**（GitHub 在国内不可达，彻底移除）。

### 新增

- 托盘菜单「语音输入：下载模型」：一键下载 155 MB 模型 → 自动解压 → 校验，
  进度直接显示在菜单项文字上（`下载模型 42%`），完成后气泡提示。已就绪时该菜单变为
  「模型已就绪」并打开模型目录。
- 设置项 `voiceModelBaseUrl`：模型下载基址，默认 `https://share.ailinkfree.com/t/models/`。
- `scripts/upload-voice-model.ps1`：把模型上传到自有 CDN 的辅助脚本（coscli / coscmd / tcb）。

### 下载源（按优先级回落）

1. **自有 CDN**（`share.ailinkfree.com/t/models/sensevoice.tar.bz2` + `silero_vad.onnx`）
   —— 未上传时 404，自动跳过；
2. **国内镜像 hf-mirror** —— 直接取 `model.int8.onnx` + `tokens.txt`；
3. Silero VAD 再单独回落 `hf-mirror/csukuangfj/vad`，都失败则跳过（只失去静音裁剪）。

> ⚠ 镜像上只有 2025-09-09「粤语增强」版，中英混说明显劣于官方 2024-07-17
> （实测：`function/async/unit` 被识别成「方UCTION/ASYNK/UNIQUE」）。
> 因此镜像只是兜底，主源必须是自有 CDN，且需上传 2024-07-17 版。

### 性能

`ModelStore.DownloadAsync` 由单流改为 **8 段并行 Range 下载**，断点续传粒度为分片；
不支持 Range 或文件 < 8 MB 时退回单流。实测国内镜像 **226 MB / 41 秒 ≈ 5.5 MB/s**
（单流约 0.5 MB/s）。

## [0.4.0] - 2026-12-07

**单进程单图标定稿** + 语音状态可见化。用户反馈两点：长按中键看不到语音标识、出现两个贴传图标。

### 修复（真 bug）

- **绿色版启动即退出**：`Program.cs` 的「开发实例让步」判据
  `GetProcessesByName("PengchuanTray").Length > 0` 把**自身**也算进去，
  非打包实例必然判为「打包版在跑」而退出（日志：`检测到 MSIX 打包版正在运行，让步退出`）。
  改为排除 `Environment.ProcessId`，并去掉 3 秒等待。
- **后台通知全部静默丢失**：`UiNotify` 在后台线程取 `SynchronizationContext.Current` 得到
  `null`，于是所有「后台来的气泡」变成只写日志。改为使用构造时缓存的 `_uiContext`。

### 变更

- **架构回到单进程**：语音重新内嵌进托盘，删除 `voicehelper/` 独立进程工程与
  `D:\PengchuanTray\PengchuanVoice.exe`；卸载 MSIX 安装版、删除旧计划任务，
  只保留一个绿色单文件 `D:\PengchuanTray\PengchuanTray.exe` + 启动文件夹快捷方式。
- **中键改为「先扣住再分流」**：短按补发一次原生点击；长按完全吞掉 →
  **长按时不再弹浏览器自动滚动图标**，也不会边说话边滚页面。
- **新增语音状态浮层 `VoiceIndicator.cs`**：录音中「正在听…」、识别中「识别中…」、
  成功「已输入」、失败显示原因。不抢焦点、不进 Alt+Tab、不占任务栏。
- 托盘菜单语音项改为：总开关 / 按一下开始结束 / 打开模型目录 / 诊断。
- 打包（MSIX）形态下点语音会明确提示「安装版拿不到麦克风与钩子，请用绿色版」，
  不再静默失效。

### 用户操作

托盘右键 →「语音输入（长按中键说话）」勾上 → 长按中键说话（屏幕底部出现「正在听…」）
→ 松开出字 → 双击左键发送。中键被 Scribe 抢占时用 **F8 / F9**。

## [0.3.6] - 2026-12-06

架构修正：**语音输入改为独立进程**（`PengchuanVoice.exe`），托盘只负责启停。

### 为什么改（实测结论）

首版把语音链路做进托盘，MSIX 打包环境里三项能力实测全部失效：

| 能力 | 非打包进程 | MSIX 打包进程 |
|---|---|---|
| WASAPI (CoreAudio) 录音 | ✅ 4s / −40 dBFS | ❌ `E_ACCESSDENIED 0x80070005` |
| waveIn (WinMM) 录音 | ✅ `rc=0` | ❌ `rc=1` |
| 全局低级钩子 `WH_*_LL` | ✅ 收到事件 | ❌ 句柄成功但**回调零次** |
| `RegisterHotKey` | ✅ | ✅ |

这与是否提权无关（非打包 + 提权照样可以）。用户看到的两个现象
（「识别不出中文」「双击左键不发送」）根因都是它：
中键事件被 Scribe 先吞掉，托盘一个事件都没收到，等于整条链路没启动。

### 变更

- **新增独立进程 `voicehelper\PengchuanVoice.exe`**（发布到 `D:\PengchuanTray\`）：
  鼠标钩子 + F8 说话热键 + F9 发送热键 + WASAPI 录音 + Silero VAD + SenseVoice 识别 + 注入。
  它**链接**托盘的 `VoiceInput\**` 与 `TextInjector.cs`，不复制实现。
- **托盘移除内嵌语音实现**：`<Compile Remove="VoiceInput\**" />`，
  同时去掉 `org.k2fsa.sherpa.onnx*`、`NAudio.Wasapi` 依赖 —— **包体 19.4 MB → 10.9 MB**。
- **托盘菜单改为**：启动 / 编辑 `voice.json` / 打开程序目录 / 诊断。
  启动状态持久化到 `voiceInputEnabled`，托盘重启后自动拉起语音进程。
- **诊断菜单**：一次性展示进程、程序路径、配置、模型、Scribe 冲突、最近 5 行日志。
- **`app.manifest` 改回 `asInvoker`**（原 `requireAdministrator` 会让注入与能力授权都更糟）。
- 删除诊断用的 `MicProbeCommand.cs`（打包内探针，结论已固定进文档）。

### 用户操作

托盘右键 →「语音输入：启动」→ 长按鼠标中键说话 → 松开出字 → 双击左键发送。
中键被 Scribe 抢占时改用 **F8 说话 / F9 发送**。

## [0.3.0] - 2026-12-06

新功能：**语音输入（长按鼠标中键说话，本地识别，双击左键发送）**。全离线，无云端、无计量。

### 新增

- **`VoiceInput/` 分层模块**（Domain 端口 + Application 用例 + Infrastructure 适配器）：
  - `Domain/DictationState.cs`：状态枚举、`CapturedAudio`、`VoiceGesture` 值对象。
  - `Domain/Ports.cs`：`IAudioSource` / `IVadGate` / `ISpeechRecognizer` / `ITextSink` / `IModelStore` 五个端口。
  - `Application/DictationController.cs`：状态机编排（手势 → 录音 → 裁静音 → 识别 → 注入 → 武装发送）。
  - `Infrastructure/WasapiAudioSource.cs`：NAudio 3.1 `WasapiRecorderBuilder`（共享模式 + 事件同步 + MMCSS），
    任意设备格式归一为 16 kHz 单声道 float，盒式重采样 + 峰值判静音。
  - `Infrastructure/SileroVadGate.cs`：Silero VAD 裁首尾静音（fail-open，缺模型不影响识别）。
  - `Infrastructure/SherpaRecognizer.cs`：sherpa-onnx `OfflineRecognizer` + **SenseVoice-Small int8**，
    `greedy_search`，自带 ITN，剥除 `<|zh|>` 类控制标记。
  - `Infrastructure/LowLevelMouseGestureSource.cs`：`WH_MOUSE_LL` 全局钩子（中键长短按 + 双击左键 + 注入事件过滤）。
  - `Infrastructure/ModelStore.cs`：模型校验 / 断点续传下载 / `tar.exe` 解压 / 本地目录导入。
  - `Infrastructure/TextInjectorSink.cs`：把既有 `TextInjector` 包成端口实现。
- **`TextInjector.PressCtrlEnter()` / `TextInjector.ForegroundWindow()`**：发送键第三档与武装窗口校验用。
- **`AppSettings` 语音输入设置**（12 项）：总开关、触发模式、长按阈值、接管中键、双击发送、
  武装窗口、发送键、补空格、录音上限、识别语言、模型目录。
- **托盘菜单**：语音输入开关 / 按一下开始结束 / 语音模型检查下载。
- **MSIX `microphone` 设备能力**（`Package/AppxManifest.xml` 与 `Package/stage/` 各一份）。

### 设计要点

- **中键短按保留原功能**：按下直接放行系统事件（浏览器自动滚动、链接新标签不受影响）；
  只有「超过阈值的按住」才吞掉抬起。原因见 `LowLevelMouseGestureSource` 类注释——
  「先拦后重放」会让浏览器在按下瞬间进入又立刻退出自动滚动，等于废掉该功能。
- **双击左键发送有三重约束**：注入成功后才武装、窗口默认 4 秒、且前台窗口必须仍是注入时的那个。
  窗口外一个左键事件都不拦，切走窗口立即解除，避免在别的程序里误发。
- **注入事件过滤**：`LLMHF_INJECTED` 一律放行，保护手机触控板注入的左键与本程序自己的 `LeftClick`，
  不会自激。
- **钩子存活探测**：低级钩子被系统静默摘除时自动重装（由既有 ticker 每秒检查，未启用时零开销）。
- **模型不打包**：234 MB 权重不进安装包，首次使用按需下载到 `D:\PengchuanTray\models`（§17）。

### 已知限制

- 与 Scribe 同时运行时两者都监听中键，可能重复触发；启动时会检测并提示。
- 中键长按结束后浏览器可能停留在「自动滚动已武装」状态，下一次点击自动解除；
  如需彻底避免，可打开「完全接管中键」（代价是中键在浏览器里的原功能失效）。
- 麦克风权限被系统拒绝时只给提示，不崩溃（MSIX 需 `microphone` 能力，已声明）。

## [0.2.32] - 2026-12-06

行为变更：**过时投递不再补传**（用户要求：当时没传成功的文字/文件，30 秒后一律作废）。

### 新增

- **`DeliveryFreshness.cs`**：30 秒新鲜度闸门的唯一权威实现（`AgeMs` / `IsStale` / `StampOf`）。
  - 时间基准取手机端 `ts`（`Date.now()` 毫秒），缺失时用 `Id` 兜底（手机端 `Id` 即毫秒时间戳）。
  - 手机时钟超前产生的负年龄夹到 0，避免把刚发的内容误判成垃圾。
  - `windowMs<=0` 表示关闭闸门，用于回滚。
- **`AppSettings.DropStaleDeliveries` / `StaleDeliveryWindowSeconds`**：总开关（默认开）与窗口秒数（默认 30）。

### 变更

- **四个投递入口全部加闸门**：`PollClipAsync`（文字/实时帧）、`ReplayCoreAsync`（补偿重放的文件帧）、
  `ApplyRelayClip`（中继推送帧）、`DeliverRelayFilesAsync`（中继文件下载前二次判龄）。
  过时帧只 ack 作废，不注入、不写剪贴板、不下载。
- **`PhoneClient.RemoteClip`** 新增末位可选字段 `Ts`（默认 0，老版本手机缺失时按 `Id` 兜底，协议无需改动）。
- 丢弃时记 `[过时丢弃] id=… age=…s kind=…` 日志，并给一次 60 秒节流的托盘气泡汇总条数。

### 保持不变（重要边界）

- `CloudPendingWaitMs`（45 秒）**不动**：它是单次投递内等待手机上传就绪的上限，不是帧年龄；
  改小会复发「大文件全部投递失败」。
- `PollOutboxAsync`（发件箱自动下载）不纳入 30 秒规则（用户显式发送的文件，语义不同）。

## [0.2.11] - 2026-11-18

硬化：**死常量清理 + 跨端共享配置源**（硬编码审核 P0→P2 全量落地；手机端同批改动见
`harmony-share` 同日构建，版本号对齐说明见下）。

### 新增（跨端单一事实源）

- **`pengchuan-relay/relay-config.json`**：中继地址的唯一权威定义。
  - 手机端：`gen-cloud-config.ps1` 读取它生成 `cloud-config.json` 的 `relayUrl`，
    `MouseRelayClient` 不再持有地址字面量（配置缺失时告警并拒绝启动，不静默降级）；
  - 托盘端：`AppSettings.RelayUrl`（默认值为构建期镜像，**改服务器直接编辑 settings.json，
    无需重编译**）；`MouseRelayClient` 构造注入，本类零地址字面量。
- **`pengchuan-tray/MouseProtocol.cs`**：中继帧协议常量（kind/channel/role）托盘端单一事实源，
  替换 `MouseRelayClient` 内 7 处字面量；手机端镜像为 `LanPorts.ets` 的 `RELAY_KIND_*`
  系列（`HttpServer` 的 `MOUSE_KIND_*` 同批接线）。
- **`Constants.SITE_HOST` / `SITE_BASE`**（手机端）与 **`TrayContext.SiteBase`**（托盘端）：
  站点域名各自收口为一处，替换手机端 13 处 / 托盘端 3 处 `share.ailinkfree.com` 字面量
  （含 UI 文案）。与 `module.json5` 的 Application Linking host 三处必须同步，注释已标注。
- **`AppSettings.ApiBaseUrl`**：云函数基址（`QrOfferClient` 构造注入），
  与手机端 `cloud-config.json` 的 `apiBase` 必须一致，注释已交叉标注。
- **中继 README 协议表升级为跨端权威**：补 `hello`/`ping` 帧、修正「默认通道」描述
  （旧文档还写着已废弃的「默认 lan 等 pref」设计）、新增「局域网发现协议」对照表
  （组播地址/端口/mDNS 服务类型双端定义位置），4 处常量均加交叉引用注释。

### 修复（死常量）

- **`Constants.ets` 5 个零引用常量处置**：`PROTOCOL_VERSION`/`URI_SCHEME`/`DEFAULT_PORT`/
  `TRIAL_DAYS` 接线到真实调用点（NfcWrite、HandshakePayload、EntryAbility、WriteTag、
  DevServer、PendingUploadPanel、MineView、MdnsAdvertiser、LanAnnouncer 共 20+ 处字面量
  收口）；`CHUNK_SIZE` 删除（4MB 分片的真实实现只在 `rawfile/web/app.js`，ETS 侧仅是
  接收方，保留会误导维护者）。
- **看门狗移除开发机路径**：`FindDotnet()` 改为 PATH → ProgramFiles 探测，
  删除 `D:\dotnet-sdk\dotnet.exe` 首位候选；`start-tray-watchdog.cmd` 同步
  （ProgramFiles 优先 + `where dotnet` 兜底）；自启任务 `--host` 改指机器级
  `C:\Program Files\dotnet\dotnet.exe`。

### 工程

- `padHeight` 收口为 `Theme.TOUCHPAD_HEIGHT`（值不变 252；注释澄清 vp 是密度无关单位，
  **不需要**按 densityPixels 换算——修正此前的错误建议）。
- 注销账号弹窗 `#FF3B30` 接线 `Theme.RED`（与 color.json 同值，渲染不变）。
  另两处 `#333333`/`#999999` **不在调色板**、改动会改变渲染，留待设计决策，未动。
- `STALE_TIMEOUT_MS`↔ 中继 `HEARTBEAT_MS` 的跨仓库数值依赖加双向警告注释
  （75s 必须 > 30s×2，改一端必须同步另一端）。
- 版本号对齐：CHANGELOG 此前已记到 0.2.10 但 csproj 停在 0.2.8（前几轮改码未递增），
  本次一并对齐为 0.2.11。
- 验证：双端编译 0 错误；真机安装后中继经注入地址连接成功、通道 lan/relay 切换正常、
  UI 渲染无变化；托盘经自启任务（Highest）拉起，看门狗+托盘进程正常、中继在线。

## [0.2.10] - 2026-11-16

修复：**触控板能收到指令但光标纹丝不动**——根因是进程完整性级别被降为 Low，被 EDR 拦截。

### 修复

- **`cmd.exe start` 把计划任务的 Highest 权限降为 Low（本次失效根因）**

  症状：托盘日志里 `kind=move` 全部 `MoveOk=False`，报
  `SetCursorPos=False SendInput=True 读回=原地 屏幕=1280x800 err=0`——
  **指令到达、注入 API 返回成功、光标却完全不动**；而 `kind=click` 一直是 `ClickOk=True`。

  排查过程（三层对照）：
  | 注入方式 | 结果 |
  |---|---|
  | pwsh 内联调用 `SetCursorPos` | ✅ 成功，光标移动 |
  | 独立 exe（Probe2/Probe3，含 SendInput/mouse_event 三路） | ❌ 全部返回成功但无效 |
  | 托盘进程 | ❌ 同上 |

  用自建工具读 `TokenIntegrityLevel`，锁定差异：
  - 管理员 pwsh：`High`
  - **计划任务(Highest) → cmd.exe → start → 看门狗 → 托盘：`Low`**

  Windows 的 `cmd.exe start` 在部分环境下会把子进程降到 **Low 完整性**
  （与 EDR/AppContainer 策略相关），Low 完整性进程的鼠标注入被 SentinelOne 静默拦截。

  **处置**：
  1. 自启任务改为**直接调用 `dotnet.exe`**（不经 `cmd`）：
     `Execute = D:\dotnet-sdk\dotnet.exe`，
     `Arguments = "<watchdog.dll>" --target "<tray.dll>" --host "<dotnet>"`
  2. `RunLevel = Highest`、`LogonType = Interactive`；
  3. `start-tray-watchdog.cmd` 降级为**仅手动排查用**，注释里写清不要用于提权任务。
  验证：看门狗与托盘均为 `完整性=High`，`move` 指令 `MoveOk=True` 且光标精确按增量移动。

- **DPI 上下文必须逐线程钉住（配套修复）**

  以 `dotnet <dll>` 方式启动时，`app.manifest` 属于 `dotnet.exe` 宿主而非本程序，
  清单里的 `dpiAwareness=unaware` **完全不生效**；而
  `ApplicationConfiguration.Initialize()` 内部会按项目默认设成 PerMonitorV2，
  导致 `GetSystemMetrics` 报物理尺寸（1920x1200）、`SetCursorPos` 却按逻辑坐标解释。
  **处置**：`MoveMouse` 内部每次注入前 `SetThreadDpiAwarenessContext(UNAWARE)`
  （中继回调在后台线程，进程级设置管不到），并在 `InitializeWinForms` 里也提前钉一次。
  修好后日志屏幕尺寸正确变为 `1280x800`（逻辑尺寸）。

### 工程

- 排查记录：`Get-Process -Name "PengchuanTray"` 查不到进程是正常的——
  以 dotnet 宿主运行时进程名是 **`dotnet.exe`**，需用
  `Win32_Process.CommandLine` 过滤，且要加 `-notmatch '-Command'` 排除自身命令。
- 曾误以为 Microsoft Store 版 0.2.6.0（`WindowsApps` 目录）在跑导致修复不生效，
  实际是两个版本各有自启通路，Store 版由 MSIX `startupTask` 管理。

## [0.2.9] - 2026-11-16

修复：**从首页进入 App 时跨网触控板完全失效**（房间号只在扫码路径落地）。

### 修复

- **首页内嵌形态拿不到中继房间号（本次失效根因）**
  手机端只有 `PendingUploadUseCase.registerQr()` 会调 `host.setRelayRoom(qrId)`，
  而这条路径**只在扫码/NFC 配对时走**。用户真实用法是「配对过一次，之后直接打开
  首页就用触控板」——首页内嵌形态没有 `qrId` 参数，于是中继从不启动，
  触控板指令全部写进局域网队列，电脑已跨网、一个字节都收不到。
  真机证据：手机日志里完全没有「中继启动 / 中继已连接」记录，
  而托盘侧中继一直在线（`中继已连接 room=pc_...`）。
  **处置**：
  1. 新增 `common/RelayRoomPrefs.ets`：把配对成功的房间号持久化到
     `share_settings`（复用既有 preferences 文件），含 `pc_` 格式校验；
  2. `startLocal()`（**任何形态都会执行**）读出已保存房间号并接入中继；
  3. 扫码成功后在 `registerQrOffer()` 里 `saveRelayRoom()`。
  分层保持：用例层只接收 `savedRelayRoom: string`，不依赖 `@kit.*`。
  验证：`aa force-stop` 后**普通启动**（无 qrId）→ 日志出现
  `中继启动 room=pc_08c517d7_...` → `中继已连接` → `中继通道 lan -> relay`。

### 工程

- **清理历史遗留计划任务 `PengchuanTray`**：它指向旧路径
  `pengchuan-tray\release\framework\PengchuanTray.dll`，与新的「贴传助手」
  （看门狗）同时自启，造成两个托盘实例抢单实例互斥体、行为错乱。
  已 `Unregister-ScheduledTask` 删除，当前唯一自启入口是「贴传助手」→ 看门狗。

- 排查教训：用 `Where-Object { $_.CommandLine -like "*路径*" }` 过滤进程时
  **会匹配到执行该命令的 pwsh 自身**（命令行里就含该路径字符串），
  误判成「旧实例反复重生」。应追加 `-notmatch '-Command'` 或精确匹配 DLL 结尾。

## [0.2.8] - 2026-11-16

修复：跨网触控板「突然失效、只能重启电脑才好」——三处独立缺陷叠加。

### 修复

- **中继重连循环会静默停摆（直接原因）**
  `RunAsync` 没有最外层异常兜底。真机实测：网络切换期间中继连续返回 503 约 20 分钟后，
  连接循环静默终止，此后 **26 分钟内零日志**，而进程和托盘图标都还在——用户看到的就是
  「触控板突然完全没反应」。
  **处置**：重连循环拆为「外层 catch-all 永不退出 + 内层重试」，任何未预期异常都记录并继续。

- **单实例互斥体误判导致托盘再也启动不了（隐蔽且致命）**
  原写法 `new Mutex(true, name, out isFirst)` 用 `isFirst` 判断唯一性，而 `isFirst`
  只表示「互斥体对象是否本次创建」，与「锁是否被占用」是两件事。托盘异常退出后互斥体
  对象残留，此后每次启动 `isFirst` 都是 false，程序直接 `another instance is running`
  静默退出（真机日志连刷两条，而 `Get-Process` 查不到任何实例）。
  **处置**：改为 `WaitOne(200ms)` **实际尝试获取锁**，并捕获 `AbandonedMutexException`
  （上一个持有者异常死亡时系统把锁交给我们）；退出时在 `finally` 中释放并 Dispose。

- **开机自启任务写入非法路径（`\"` 残留）**
  向 `schtasks /create /tr` 传命令时手动把引号转义成 `\"`，而 `ArgumentList` 本身
  就会按 Windows 规则转义，结果落库的 `Execute` 字段变成字面 `\"D:\...\dotnet.exe\"`
  ——任务能建成功，但一执行就失败（`Get-ScheduledTask` 里 `Test-Path` 为 False）。
  **处置**：去掉手动转义，交给 `ArgumentList` 处理；本机已用
  `Register-ScheduledTask` 重建「贴传助手」任务并验证路径存在。

### 新增

- **托盘中继连接自愈**（`MouseRelayClient.EnsureRunning`）：托盘 ticker 每轮检查一次连接
  Task 状态，发现已停止就自动拉起并记日志。跨网触控板完全依赖这条循环，这层兜底
  让「进程活着但中继死了」不再需要用户重启。

- **看门狗进程（事件驱动保活，`watchdog/` 子项目）**
  托盘被强杀/崩溃后自动拉起，**严格事件驱动、空闲零 CPU、无定时轮询**（遵循 §16 规范）：
  · 只靠 `Process.WaitForExit()` 内核事件阻塞等待，没有任何 Timer/Sleep 循环；
  · **区分主动退出与崩溃**：托盘点「退出」时写 `quit-intent.marker`，看门狗看到标记
    就自身退出不再拉起；崩溃时无标记 → 拉起；
  · **崩溃退避**：2 分钟窗口内反复退出按 1s→60s 指数退避，避免崩溃循环拖垮机器；
  · **自身单实例**：用 `WaitOne` 实抢锁（不用 `createdNew`）；
  · 入口 `scripts/start-tray-watchdog.cmd`（纯 ASCII），开机自启任务改为启动它。
  验证：杀掉托盘 → 1 秒后自动重启（`托盘异常退出 exitCode=-1，1000ms 后重启`）；
  写标记后杀进程 → 看门狗识别并自行退出（`检测到主动退出标记，看门狗退出`）。

- **注入成功判定改用读回校验**：`SetCursorPos`/`SendInput` 的返回值在异常场景下不可靠
  （实测返回 True 但光标不动），现以「光标是否真的到达目标点」为最终判据。

## [0.2.7] - 2026-11-16

修复：触控板驱动光标「指令已到达但光标不动」（跨网中继 + 本机注入两处缺陷）。

### 修复

- **鼠标注入在 150% 缩放屏上完全失效（根因：DPI 感知模式）**
  真机环境物理 1920×1200、逻辑 1280×800（150% 缩放）。托盘此前声明
  `PerMonitorV2`，导致 `GetCursorPos` 返回物理像素而 `SetCursorPos` 在同一进程里
  直接返回 `False`、`err=0`、光标纹丝不动（返回值无错误码，极难排查）。
  对照实验确认：同机同坐标下，DPI-unaware 的独立进程 `SetCursorPos=True` 且光标正常移动。
  **处置**：`app.manifest` 的 `dpiAwareness` 改为 `unaware`（+ `dpiAware=false`），
  `Program.cs` 同步 `SetHighDpiMode(HighDpiMode.DpiUnaware)`（否则会覆盖清单声明）。
  托盘 UI 仅托盘图标与菜单，无自绘高 DPI 需求，此取舍无副作用。

- **相对位移被指针加速曲线放大 48 倍**
  原 `MoveMouse` 用 `MOUSEEVENTF_MOVE`（dx/dy 是「鼠标设备单位」），受
  `MouseSpeed`/`MouseThreshold1/2` 二次放大：实测发 `dx=10` 光标跳 480 像素，
  连续指令立刻把光标甩到屏幕边缘并卡死，用户体感就是「完全无法操控」。
  **处置**：改为 `GetCursorPos` + `SetCursorPos` 绝对定位（位移严格等于像素），
  并以 `SendInput(MOVE|ABSOLUTE)` 归一化绝对定位作为兜底；成功与否用**读回校验**判定
  （这两个 API 的返回值在异常场景下不可靠）。

- **跨网中继：手机端握手失败后不重连**
  `MouseRelayClient` 的 `open` 回调在 `err` 分支只调度重试、未清空 `this.ws`，
  导致 `useRelay()` 仍为 true、指令被 `send()` 吞掉又不回退 LAN 队列 → 触控板静默失效。
  现补上置空与丢弃，并新增**链路看门狗**（75 秒无下行帧判定假死强制重连）——
  切网后鸿蒙 `webSocket` 常既不 close 也不报错。

- **跨网中继：`pref` 帧洪泛**
  触控板激活时主定时器为 30ms，原实现每 tick 都发一次通道偏好（一秒 33 帧刷爆链路）。
  改为**仅在偏好变化时发送**，并在重连/对端上线时重置去重标记。

- **中继回调指令被静默丢弃**
  `TrayContext` 在 `Application.Run` 之前构造，此时 `SynchronizationContext.Current`
  为 null，`_ui?.Post(...)` 直接空跳过。改为在首个 `Application.Idle` 捕获 UI 上下文。

### 工程

- `MoveMouse` 增加失败原因落日志（`LastMouseError`），含起点/目标/读回/屏幕尺寸/err，
  便于下次直接定位是坐标系、权限还是加速曲线问题。
- 历史经验对照：本项目的 `.cmd`（经微软签名 `dotnet.exe` 加载程序集）解决的是
  **EDR 拦截 exe 启动**（现象：双击无反应、「操作被取消」Win32 1223），
  与本次注入失效无关；历史键盘注入类故障（Ctrl+V 无效、换行误发送）的解法是
  **换注入通道**（补扫描码、改 Unicode 键入），也不是提权。

## [0.2.8] - 2026-11-16

修复：手机与电脑跨网络（不同 Wi-Fi）时触控板完全无法操控电脑。

### 修复

- **跨网通道选择存在时序死锁（根因）**
  原设计「手机默认 lan，等电脑 `pref=relay` 才切中继」，而电脑只在**连接成功那一刻**
  发一次 pref。真实场景中手机往往在电脑之后才连上（或中继重启后双端各自重连、
  先后差几百毫秒），此时 pref 早已发完 → 手机永远停在 `lan`，触控板指令全部写进
  局域网队列，电脑已跨网、一个字节都收不到。真机日志铁证：手机端**完全没有**
  「中继通道 lan -> relay」记录。
  **处置（双保险）**：
  1. 手机连上中继即**默认启用 relay**，只有电脑明确回 `pref=lan`（它发现了同网手机）
     才回退局域网——让默认值站在这边，跨网天然可用；
  2. 手机连上后主动发 `{"kind":"hello"}`，电脑收到后**强制**回一次 pref（`ForcePref`，
     绕过「仅在偏好变化时发送」的去重）。
  验证：手机日志 `中继已连接` → `中继通道 lan -> relay`；真机滑动触控板，
  电脑侧连续 `move` 帧 `通道=中继` 且 `MoveOk=True`，光标跟手移动。

- **中继心跳只发协议层 ping，手机端看门狗误判链路已死**
  `ws.ping()` 是 WebSocket 协议层帧，由底层栈自动应答，**不会触发客户端
  `message` 回调**；而手机端的看门狗靠「是否收到下行帧」判活，于是每分钟都判定
  「链路已死」并强制重连（真机日志：连续出现「中继 75/80/90 秒无下行帧」）。
  现中继每次心跳**同时发一条应用层 `{"kind":"ping"}` 文本帧**，双端都能感知存活。

### 工程

- `MouseRelayClient` 三处状态机加固：握手失败清空 `ws`、断线/重连全量落日志、
  链路看门狗（75 秒无下行帧强制重连，兜住切网后鸿蒙 socket 假死）。

## [0.2.6] - 2026-11-14

新增：手机当电脑鼠标用（触控板驱动光标 + 双击左键）。

### 新增

- **鼠标注入能力**（`TextInjector` 扩展）：新增 `MOUSEEVENTF_MOVE/LEFTDOWN/LEFTUP/WHEEL` 与
  `MOUSEINPUT` 结构（复用既有 `INPUTUNION` 的 32 字节对齐），提供
  `MoveMouse(dx,dy)` / `LeftClick()` / `ScrollWheel(delta)`。相对位移而非绝对定位——
  对任意分辨率/多屏/缩放天然兼容，无需查询屏幕尺寸。
- **触控板指令通道**：新增 `GET /api/mouse/latest`（手机端队列，电脑拉取）与
  `POST /api/mouse`（手机写入）。位移会合并成累计值而非逐条排队，
  保证电脑每次消费都追平手机当前手势位置、不累积延迟；点击单独计数。
- **快轮询切换**：触控板激活期间主定时器从 2000/500ms 切到 30ms（`MousePollMs`），
  退出后自动恢复。未激活时也每 tick 轻量探测一次（局域网 GET 约 2-5ms），
  否则「用户第一次点开触控板」电脑无法感知。

### 修复

- **204 响应非法导致「请求解析失败」**：`HttpResponse.text(204,'')` 会给 204 带上
  `Content-Type` 头，HTTP 规范禁止，底层写响应抛异常后被误判为请求非法（30ms 轮询下每秒刷 30+ 条）。
  改用 `new HttpResponse(204, [], new Uint8Array(0))`。
- **激活态空转**：激活期间每 30ms 都返回一次 `active` 帧造成无谓往返，
  改为 `reportedActive` 去重，仅在状态变化时下发。

## [0.2.4] - 2026-11-13

修复：实时同步下连续按删除键，手机删完了电脑端还剩文字。

### 修复

- **清空信号打通**：连续删除的终态是空串，此前被手机端「空文本不推送」、
  `ClipStore.isValid`、HTTP 路由三道校验全部拦掉，电脑端永远收不到「清空」。
  协议新增 `realtime` 标志：实时帧允许正文为空，空帧 = 清空电脑输入框。
- **开关关闭时丢弃实时帧**：实时帧（打字中间态）此前在开关关闭时会落入常规发送分支，
  被整段键入导致越打越重复；现在 `realtime=true` 的帧在开关关闭/本机仅剪贴板时直接确认丢弃。
- 实时帧不再写入传输记录与「最近文字」历史（打字中间态每 300ms 一条，会刷爆列表）。

## [0.2.3] - 2026-11-12

修复：文本内换行在聊天类输入框里被当成「发送」。

### 修复

- **换行改为 Shift+Enter**：0.2.2 把 `\n` 映射成普通回车，但 AI 对话框/微信等把 Enter 当「发送」，
  手机打个换行会把草稿直接发出去。现文本内换行一律发 `PressShiftEnter()`（`VK_LSHIFT+0xA0` 包住回车，
  扫描码 `0x2A`），聊天框里只插行不发送，记事本/多行框里等同换行，单行框里无副作用。
  手机「Enter」按钮仍走 `PressEnter()`（普通回车=发送），两个语义正式分开。

## [0.2.2] - 2026-11-12

修复：实时同步/文字注入时换行不上屏（挤在一行）。

### 修复

- **换行改发回车按键**：`TypeText` 原把 `\n`（U+000A）当 Unicode 字符事件键入，
  Windows 编辑控件只认 `VK_RETURN` 作为换行，LF 被当控制字符丢弃。
  遇 LF/CR 改发一次回车；CRLF/LFCR 组合只算一次换行，避免多出空行。
  （本版的普通回车映射在聊天框里引发「换行变发送」，由 0.2.3 改为 Shift+Enter 收尾。）

## [0.2.1] - 2026-11-12

修复：实时同步开关打开后轮询仍是 2 秒。

### 修复

- 启动时按持久化的 `RealtimeSync` 决定 `_ticker.Interval`（开=500ms / 关=2000ms），
  此前只在切换开关时改间隔，重启后丢失。

## [0.2.0] - 2026-11-12

新增「实时同步输入（边打边传）」：手机打字实时出现在电脑输入框。

### 新增

- **托盘菜单开关「实时同步输入（边打边传）」**，默认关闭，持久化 `realtimeSync`。
  开启后轮询 2000ms → 500ms；切换即时生效并清空差分基线。
- **差分注入** `ApplyRealtimeDiff`：与「电脑已注入文本」算公共前缀，
  变短补退格（`PressBackspace`，`VK_BACK+0x0E`）、变长补键入，实现真镜像（手机删字电脑跟删）。
- 手机端 300ms 去抖推送（`scheduleRealtimePush`），推完整文本由电脑做差分。

## [0.1.9] - 2026-11-12

修复：文件投递会把发件箱里的历史文件一起粘进去。

### 修复

- **精确文件投递**：手机端随消息下发本次选中的文件名列表（`fileNames`），
  电脑端只投递名单内文件；名单缺失或对不上时才回退「最近 3 个」，保证操作不静默失败。
  文件名走 Base64(JSON) 请求头 `X-Clip-Files-Names`，规避中文/逗号破坏分隔符。

## [0.1.8] - 2026-11-12

修复：`fileDeliver` 时若文件都已被自动接收过则什么都不做。

### 修复

- 自动接收把发件箱拉过后，投递意图到达时按去重规则「无新文件」提前返回，
  用户点发送没反应。现无新文件时回退投递最近修改的若干个。

## [0.1.7] - 2026-11-12

新增：手机选的图片/视频/文件直接进电脑当前输入框。

### 新增

- **`FileInjector.cs`**：`Clipboard.SetFileDropList`（标准 CF_HDROP，等同资源管理器复制文件）
  + `Ctrl+V` 粘贴；失败降级 `explorer /select` 定位文件并提示拖入。
- **协议** `fileDeliver`：手机点「发送」带附件时下发，电脑下载后投递到焦点输入框而非只存下载目录。
  实测 AI 对话网页、邮件撰写窗可直接接收；微信 PC/普通网页不接受粘贴文件，走降级路径。

## [0.1.6] - 2026-11-11

工程：MSIX 安装与打包流水线收尾。

### 工程

- MSIX 0.1.6 安装到 WindowsApps，SmartScreen 场景改由商店/签名方案解决（见 `docs/SIGNING-AND-INSTALL.md`）。

## [0.1.5] - 2026-11-11

本版把「手机文字」从"只能进剪贴板"升级为**直接键入电脑当前输入框**，并新增手机端独立的回车键。

### 新增

- **文字注入：直接打进当前焦点输入框**
  新增 `TextInjector.cs`（裸 `SendInput`，零第三方依赖）：`TypeText` 以 Unicode 逐字符键入（含中文、绕过输入法），
  `PressEnter` 模拟回车。手机点「发送」后文字直接出现在电脑上光标的输入框里，不必再手动 Ctrl+V。
  文字同时仍写入系统剪贴板作为兜底。

- **手机「Enter」按钮 → 电脑按回车**
  手机端新增 Enter 按钮，发一个纯回车事件（`text` 为空 + `enter=true`），电脑端只按一次回车、
  不动输入框内容，可连点；不写传输记录。

- **「文字接收方式」下拉菜单**
  托盘菜单新增父项「文字接收方式：注入到输入框 / 只复制到剪贴板」+ 两个互斥子项，
  **默认注入**；设为「只复制到剪贴板」时完全恢复旧行为（不碰焦点输入框）。
  配置键 `clipDeliveryMode`，老配置缺此键时保持默认，不 bump `settingsVersion`。

### 修复

- **回车/粘贴在部分应用里静默失效**
  实测 `VK_CONTROL` 不带扫描码时，目标应用会忽略组合键，而 `SendInput` 仍返回成功（日志"注入成功"但框里没字）。
  Ctrl+V 改为 `VK_LCONTROL + 扫描码`，文字投递最终改用 Unicode 键入通道，彻底绕开粘贴语义。

### 工程

- 新增 `docs/开发说明书.md`：登记 `TextInjector` 全部成员、投递方式配置、手机/电脑协议字段。
- 注入失败（UIPI 拦截、焦点不在输入框）时提示"已复制，请手动粘贴"，并记录目标窗口类名便于排障。

## [0.1.3] - 2026-11-05

本版修复了「手机碰标签后电脑收不到文件」的三个真实缺陷，并补齐了打包签名流水线。

### 修复

- **发现手机后持续轮询发件箱，只下载新文件**
  此前只在「发现手机」那一刻下载一次。而真实主流程是「手机碰标签 → 停在待上传页 →
  再去选文件」，碰标签那一刻发件箱还是空的，之后选的文件永远不会被接收。
  现在复用 5 秒定时器轮询，按「文件名 + 大小 + 修改时间」去重，只下载没见过的文件；
  本地已存在同名同大小的文件也直接跳过，托盘重启后不会重复覆盖。
  （`TrayContext.PollOutboxAsync`、`PhoneClient` 新增 `Size`/`Mtime`/`DedupKey`）

- **登录自启改用计划任务，清理两处失效自启**
  原实现写 `HKCU\...\Run`，该方式 + 未签名 exe 是杀软/企业 EDR 判定
  「可疑自启动」的典型组合。现改为 `schtasks /create /sc onlogon /delay 0000:30`，
  语义明确（登录后一次性触发，非周期任务）且可延时避开开机高峰。
  同时清掉两处历史遗留：指向 `Temp\oldtray` 的 Run 项、
  指向旧 `release\framework` dll 的启动文件夹快捷方式。
  现在全系统只有一个自启入口。

- **默认不再自动弹出浏览器**
  托盘常驻后，「发现手机即开网页」意味着手机每次碰标签都会在电脑上弹出浏览器窗口，
  开会、全屏演示时会被抢焦点。主路径改为「自动收文件 + 托盘气泡提示」，
  需要看网页时手动点托盘菜单。已通过 `settingsVersion` 迁移到 4，
  老用户配置升级时也一并关闭。菜单项仍可手动开启。

- **mDNS 发现改为前密后疏**
  原来固定每秒查询一次，常驻 24 小时会有耗电与无线空口负担。
  现改为启动后前 30 秒每秒一次（保证碰标签马上能看到手机），
  之后退避到每 10 秒一次。

### 新增

- **打包签名流水线**
  - `scripts/sign-selfsigned.ps1`：单文件自包含发布 → 自签名 → RFC3161 时间戳 →
    装根证书 → 校验，用于本地/内测环境验证打包链路。
  - `scripts/build-installer.ps1`：从 `PengchuanTray.csproj` 的 `<Version>` 读取版本
    传给 Inno Setup，**安装包版本与 exe 永远不会漂移**；编译后用「签名 payload 的
    同一张证书」签安装包，保证发布者一致。
  - `installer/setup.iss`：免管理员（`PrivilegesRequired=lowest`）按用户安装到
    `%LOCALAPPDATA%\PengchuanTray`，含开始菜单、可选桌面图标、卸载时自动删除计划任务。
    脚本内**禁止硬编码版本号**，缺 `/DMyAppVersion` 会直接编译失败。
  - `dist-package/install-cert.bat`：给测试者的一键装证书脚本（内嵌证书 base64，
    纯 ASCII，无需管理员）。
  - `signing/azure/`：Azure Artifact Signing（原 Trusted Signing）配置模板与
    本机签名脚本，证书批下来即可切换。
  - `.github/workflows/release-signpath.yml`：SignPath Foundation 免费签名工作流，
    从源码可复现构建 + 校验版本元数据 + 提交签名请求（需 Approver 手动批准）。

### 文档

- README 新增「系统更改说明」章节，如实声明计划任务注册与撤销方式。
- `PRIVACY.md` 修正不实表述：原写「不进行后台轮询」，实际已有 mDNS 周期查询与
  发件箱轮询；现已如实描述频率、范围与停止条件，并补充系统更改说明。
- README 的 Code signing policy 满足 SignPath Foundation 的措辞要求。

### 说明

- 本版安装包与 exe 使用**自签名测试证书**（`CN=ailinkfree`），仅用于验证打包链路。
  正式对外分发前需替换为 CA 签发证书。
- 单文件自包含产物内含 Microsoft .NET 运行时，属 SignPath/GPL 定义的
  System Libraries，不构成专有组件。

## [0.1.2] - 2026-10-26

见 [Releases](https://github.com/carlhtzuo666/pengchuan-tray/releases)。

## [0.1.0] - 2026-10-24

首个开源版本：mDNS 发现、局域网文件传输、发件箱自动接收、二维码贴纸配对。
