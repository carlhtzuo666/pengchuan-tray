# SignPath Foundation 申请材料与接入说明

本文件用于申请 [SignPath Foundation](https://signpath.org) 的**开源项目免费代码签名**，并记录接入步骤。

> 申请入口：<https://signpath.org/apply>（官方资格条件：<https://signpath.org/terms.html>）  
> 状态：**材料已就绪，待维护者本人提交（2026-12-12 复核）**。  
> 提交前必读 §八：当前发布物仍是**自签名**，用户侧会被 SmartScreen 拦截，已有缓解方案。

---

## 零、提交速查（照着填，2 分钟）

**唯一无法代劳的原因**：申请页是 HubSpot 表单 + hCaptcha，需要你的姓名、邮箱与人工验证，
必须本人提交。其余内容下面可直接复制。

打开 <https://signpath.org/apply>，按下表填：

| 字段 | 直接填这个 |
|---|---|
| Project Name * | `PengchuanTray` |
| Repository URL * | `https://github.com/carlhtzuo666/pengchuan-tray` |
| Homepage URL * | `https://carlhtzuo666.github.io/pengchuan-tray/` |
| Download URL | `https://share.ailinkfree.com/t/download/PengchuanTray-0.4.5-x64.zip` |
| Privacy Policy URL | `https://github.com/carlhtzuo666/pengchuan-tray/blob/main/PRIVACY.md` |
| Wikipedia URL | 留空 |
| Tagline * | `A lightweight Windows tray helper for local-network file transfer with an Android/HarmonyOS phone, with fully offline speech-to-text input.` |
| Category * | `Productivity` |
| Description * | 复制 §二「English」里的 Description 段落 |
| Reputation * | 复制 §六「Reputation 可直接粘贴」段落 |
| Maintainer Type | `Individual maintainer(s)` |
| Build System * | `GitHub Actions` |
| First Name / Last Name * | 你的姓名 |
| Email * | 你的邮箱（接收审核结果） |
| Company Name | 留空（个人） |
| Primary Discovery Channel * | 如实选（例如 `Organic search`） |
| Code of Conduct 勾选 * | **必须勾** |
| 数据处理同意 * | **必须勾** |

提交前 30 秒自查（都已就绪，供你确认）：

| 项 | 证据 |
|---|---|
| 公开 CI 能构建出发布包 | `.github/workflows/build.yml` 已跑通：run `48952344737`（sha `ad9061d`）全步骤 success |
| 许可证 OSI 认可、无商业双授权 | `LICENSE` = MIT |
| 无专有组件 | `THIRD_PARTY.md`（依赖全为 Apache-2.0 / MIT） |
| 已发布可执行程序 | v0.1.0 / v0.1.2 / v0.1.3 GitHub Releases + 当前 0.4.5 官网包 |
| 签名政策章节 | README「Code signing policy」（已按事实改写） |
| 隐私政策可访问 | `https://share.ailinkfree.com/privacy.html` 返回 200 |

---

## 一、申请前检查清单

- [x] 仓库公开（GitHub public）
- [x] OSI 认可许可证：MIT（见 `LICENSE`）
- [x] 无密钥、无私有接口、无遥测
- [x] 公开 CI 可复现构建（`.github/workflows/build.yml`，2026-12-12 已对齐当前发布形态）
- [x] 有 README、安全策略、贡献指南
- [x] 构建产物不提交仓库（`.gitignore`）
- [x] README 含 **Code signing policy** 章节（SignPath 要求首页必须有）
- [x] 隐私政策 `PRIVACY.md` 并在 README 链接
- [x] exe 带一致的产品名/版本元数据（`PengchuanTray.csproj`）
- [x] 第三方组件许可证清单（`THIRD_PARTY.md`，2026-12-12 新增，全部 Apache-2.0 / MIT）
- [x] GitHub 仓库创建并推送
- [x] **已发布至少一个 GitHub Release**（v0.1.0 / v0.1.2 / v0.1.3 均带产物）
- [ ] SignPath 账号注册并提交申请（**需维护者本人操作**，表单带 hCaptcha）

---

## 二、项目说明（可直接粘贴到申请表）

### English

**Project name:** PengchuanTray (Pengchuan Share Windows tray helper)

**Repository:** https://github.com/carlhtzuo666/pengchuan-tray

**License:** MIT

**Description (EN):**
PengchuanTray is a small open-source Windows tray utility for the Pengchuan Share mobile app. After the user taps an NFC tag with their phone, the phone starts a temporary local HTTP service on the same Wi-Fi network. PengchuanTray discovers the phone via mDNS (`_nfcshare._tcp`), then either opens the phone's LAN web page in the default browser or downloads the phone's outbox files to the user's Desktop. It does not install a service, does not listen on any port, and contains no telemetry, ads, or data collection. It is a thin client whose source is released under the MIT license to allow community review and redistribution.

**Build (EN):**
Public GitHub Actions workflow on `windows-latest` with .NET 10 SDK:
`dotnet publish PengchuanTray.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true`
Artifacts are uploaded as GitHub Actions artifacts; signing is requested for `PengchuanTray.exe`.

**Commercial relationship (EN):**
PengchuanTray is a free, open-source helper for the commercial Pengchuan Share mobile application. The helper itself is not sold and contains no paid features or license checks. Only this tray utility is open source; the mobile app and cloud backend are separate closed-source products.

**Data collection (EN):**
None. No analytics, telemetry, crash reporting, advertising, or remote logging. The tool only accesses the phone's local HTTP endpoints on the LAN.

### 中文（备用）

**项目名：** PengchuanTray（贴传 Windows 托盘助手）

**仓库：** https://github.com/carlhtzuo666/pengchuan-tray

**许可证：** MIT

**项目说明：**
PengchuanTray 是一个开源 Windows 托盘小工具，配合贴传 手机 App 使用。用户在手机上碰 NFC 标签后，手机在同一 Wi-Fi 下启动临时 HTTP 服务；PengchuanTray 通过 mDNS（`_nfcshare._tcp`）发现手机，然后用默认浏览器打开手机的局域网页，或把手机「发件箱」文件下载到桌面。它不安装系统服务、不监听端口，也不包含遥测、广告或任何数据收集。

**构建说明：**
GitHub Actions 公开构建（`windows-latest` + .NET 10 SDK），执行 `dotnet publish ... --self-contained true -p:PublishSingleFile=true`，产物上传为 Actions artifact，签名对象为 `PengchuanTray.exe`。

**商业关系：**
T1 是贴传 商业 App 的免费开源助手，本身不售卖、无付费功能、无授权校验；仅 T1 开源，手机 App 与云端服务保持闭源。

**数据收集：**
无。无分析、遥测、崩溃上报、广告或远程日志；仅访问局域网内手机服务。

---

## 三、构建与产物说明（提供给审核）

| 项 | 值 |
|---|---|
| 构建平台 | GitHub-hosted `windows-latest` |
| SDK | .NET 10 SDK（`actions/setup-dotnet`） |
| 命令 | 见 `.github/workflows/build.yml` |
| 产物 1 | `PengchuanTray.exe`（自包含单文件，待签名） |
| 产物 2 | 框架依赖版 + `start-tray-dotnet.cmd`（备用启动方式） |
| 签名对象 | `PengchuanTray.exe` |
| 产物来源 | GitHub Actions artifact（公开可复现） |

---

## 四、审核通过后的接入步骤

### 1. 在 SignPath 控制台配置

1. 安装 **SignPath GitHub App** 到仓库；
2. 创建/确认：
   - Organization
   - Project（关联本仓库）
   - Signing Policy（例如 `release-signing`，仅允许 tag 构建）
   - Artifact Configuration（文件名 `PengchuanTray.exe`）
3. 记录 4 个值：
   - Organization ID
   - Project slug
   - Signing policy slug
   - Artifact configuration slug

### 2. 在 GitHub 仓库配置

| 类型 | 名称 | 值 |
|---|---|---|
| Secret | `SIGNPATH_API_TOKEN` | SignPath 生成的 API Token |
| Variable | `SIGNPATH_ORGANIZATION_ID` | 控制台 Organization ID |
| Variable | `SIGNPATH_PROJECT_SLUG` | 项目 slug |
| Variable | `SIGNPATH_SIGNING_POLICY_SLUG` | 签名策略 slug |
| Variable | `SIGNPATH_ARTIFACT_CONFIGURATION_SLUG` | 产物配置 slug |

### 3. 发布签名版本

```bash
git tag v0.2.0
git push origin v0.2.0
```

GitHub Actions 会：

1. 构建自包含 exe；
2. 上传未签名 artifact；
3. 调用 SignPath 签名；
4. 下载签名后的 `PengchuanTray.exe`；
5. 创建 GitHub Release 并附上已签名 exe。

### 4. 本地验证

```powershell
signtool verify /pa /v PengchuanTray.exe
```

在开启 Smart App Control 的 Windows 11 上双击验证。

---

## 五、常见问题

**Q：签名后发布者显示什么？**  
A：显示签发证书主体，通常是 **SignPath Foundation**，不一定是本项目名。

**Q：能同时签框架依赖版的 dll/exe 吗？**  
A：可以，在 SignPath 的 Artifact Configuration 里增加文件即可；本仓库默认只签自包含 exe。

**Q：审核被拒怎么办？**  
A：可改用 Certum Open Source Code Signing（约 €30–80/年）或 Azure Trusted Signing（$9.99/月），见 README 的 Smart App Control 说明。

**Q：签名后还需要 dotnet 启动器吗？**  
A：不需要；启动器仅作为**未签名/未上架**场景的兜底。

---

## 六、申请表逐项填写（2026-10 实测字段）

申请页：<https://signpath.org/apply>（HubSpot 表单，含 reCAPTCHA）

| 字段 | 建议填写 |
|---|---|
| Project Name* | `PengchuanTray` |
| Repository URL* | `https://github.com/carlhtzuo666/pengchuan-tray` |
| Homepage URL* | `https://carlhtzuo666.github.io/pengchuan-tray/` |
| Download URL | `https://share.ailinkfree.com/t/download/PengchuanTray-0.4.5-x64.zip`（当前在分发的版本；GitHub Releases 里另有 v0.1.x 历史包） |
| Privacy Policy URL | `https://github.com/carlhtzuo666/pengchuan-tray/blob/main/PRIVACY.md` |
| Wikipedia URL (optional) | 留空 |
| Tagline* | `A lightweight Windows tray helper that discovers your phone over mDNS and transfers files on the local network.` |
| Category* | `Productivity`（文件传输/效率工具；备选 `Developer Tools`） |
| Description* | 见下方英文段落 |
| Reputation* | 见下方英文段落；如暂无下载量，如实说明“新项目、首次发布 2026-10-24”，并附仓库/Release/CI 链接 |
| Maintainer Type | 公司/商业背景选 `For-profit company or corporate-backed project`；个人维护选 `Individual maintainer(s)`（如实选择） |
| Build System* | `GitHub Actions` |
| First Name* / Last Name* | 你的姓名（用于创建 SignPath 账号） |
| Email* | 你的邮箱（接收审核通知） |
| Company Name | 公司名（个人可留空） |
| Primary Discovery Channel* | 如实选择；若通过 AI 助手/搜索得知可选 `AI / LLM tools` 或 `Organic search` |
| Please specify the exact source | 例：`Recommended by an AI coding assistant after searching for open-source code signing options` |
| Code of Conduct 勾选* | 必须勾选（同意证书以 SignPath Foundation 名义签发） |
| 接收营销邮件 | 可选，建议不勾选 |
| 数据处理同意* | 必须勾选（否则无法提交） |

### Description 可直接粘贴（英文）

```
PengchuanTray is a small open-source Windows tray utility for local-network file transfer with the Pengchuan Share mobile app. After the user taps an NFC tag with their phone, the phone starts a temporary HTTP service on the same Wi-Fi network. PengchuanTray discovers the phone via mDNS (_nfcshare._tcp), then either opens the phone's LAN web page in the default browser or downloads the phone's outbox files to the user's Desktop. It does not install a service, does not listen on any port, and contains no telemetry, ads, or data collection. The source is released under the MIT license to allow community review and redistribution.
```

### Reputation 可直接粘贴（英文，如实版）

```
Open-source project, first public release on 2026-10-24, actively maintained since
(58 public CI runs; latest release 0.4.5).
- Source repository: https://github.com/carlhtzuo666/pengchuan-tray
- Public CI build (green): https://github.com/carlhtzuo666/pengchuan-tray/actions
- Releases: https://github.com/carlhtzuo666/pengchuan-tray/releases
- Current download (project website): https://share.ailinkfree.com/t/download/PengchuanTray-0.4.5-x64.zip
- Project page: https://carlhtzuo666.github.io/pengchuan-tray/
No download statistics or third-party media coverage yet; the full source, the GitHub Actions
workflow that produces the release package, and the release artifacts are public for verification.
```

> 说明：SignPath 对可执行程序会看“可验证的声誉”。新项目可能被要求积累下载量/社区讨论后再申请；若被拒，可先积累 GitHub star/Release 下载量，或改用 Certum 开源证书。

---

## 七、已发布链接（补充给 SignPath）

- GitHub 仓库：https://github.com/carlhtzuo666/pengchuan-tray
- 首个 Release：https://github.com/carlhtzuo666/pengchuan-tray/releases/tag/v0.1.0
- 项目介绍博客（GitHub Pages）：https://carlhtzuo666.github.io/pengchuan-tray/blog/2026-10-24-introducing-pengchuantray.html
- 项目主页（GitHub Pages）：https://carlhtzuo666.github.io/pengchuan-tray/
- 使用反馈 Issue：https://github.com/carlhtzuo666/pengchuan-tray/issues/1
- 公开 CI：https://github.com/carlhtzuo666/pengchuan-tray/actions

> 如果 SignPath 需要补充声誉材料，可在回复邮件中附上以上链接，并说明项目会持续在官网/社交平台发布更新。

---

## 八、SmartScreen 现状、根因与用户侧缓解（2026-12-12）

### 8.1 用户看到的报错

> Microsoft Defender SmartScreen prevented an unrecognized app from starting.

### 8.2 根因：两个条件叠加，缺一不弹

| 条件 | 现状 |
|---|---|
| **签名不可信** | 证书为**自签名**（`Subject == Issuer`，`CN=Tiechuan Assistant`）。未装该根证书的机器上，Windows 判定签名链不可信 → 未知发布者 |
| **文件带网络标记** | 从 HTTPS 下载 → 带 `Zone.Identifier`（Mark-of-the-Web）→ 触发 SmartScreen 应用信誉检查 |

**关键认知**：`Get-AuthenticodeSignature` 返回 `Valid` 只代表文件未被篡改，**不代表发布者可信**。
自签名证书在别人机器上永远是「未知发布者」，换工具/换算法/重签/加时间戳都无效。

**开发机为何复现不出来**：本机把证书装进了 `Root` + `TrustedPublisher`（机器级与用户级共 4 处），
且文件是本机编译、无 MOTW。该问题只在**新用户的干净机器**上出现。

### 8.3 已实施的用户侧缓解（0.4.5，2026-12-12 已上线）

1. 下载页新增「⚠️ 装之前先做这一步（只做一次，30 秒）」：右键 ZIP → 属性 → 勾「解除锁定」→ 再解压。
2. 包内 `使用说明.txt` 新增「零、安装前必做」，含三种做法 + PowerShell `Unblock-File` 一行命令。
3. 包内新增 `首次运行-解除锁定.cmd`（双击即递归 `Unblock-File`，给「已解压才发现被拦」兜底）。
   - 该文件以 **GBK(936)** 写入：`cmd.exe` 按 OEM 代码页解析脚本，UTF-8 会中文乱码。
   - `build-release.ps1` 只做字节复制，中文文件名由码点拼接（脚本保持纯 ASCII）。

**原理**：SmartScreen 的触发条件是「文件带 MOTW」。解除标记后不再做信誉检查，双击直接运行，
且**只需做一次**（解压后的文件不再继承标记）。用 7-Zip / WinRAR 解压同样不传播标记。

> 不建议把自签名根证书分发给普通用户安装：装进根信任意味着「任何用该私钥签的东西都被信任」，
> 对公网分发是安全降级。仅适合企业内部受控部署（GPO / Intune）。

### 8.4 本次（2026-12-12）对 CI 的收敛

- 三个功能重叠的 workflow（`release-signpath.yml`、`sign-release.yml`、以及误建的 `release-sign.yml`）
  已删除，**统一为 `build.yml`**：main/PR/tag/手动触发；tag + 配置 SignPath 变量时签名并创建 Release。
- `build.yml` 的发布参数已对齐当前唯一发布形态（见 §三 与 `scripts/build-release.ps1`）：
  `--self-contained true` + `PublishSingleFile=true` + **`IncludeNativeLibrariesForSelfExtract=false`**
  + `EnableCompressionInSingleFile=true` + `DebugType=none`。
  ⚠ 旧 workflow 用的是 `IncludeNativeLibrariesForSelfExtract=true`（原生库打进单文件、启动解压到 %TEMP%），
  那正是 EDR 最敏感的行为，**不要改回去**。
- 新增 `THIRD_PARTY.md`（依赖与许可证清单），供 SignPath 审查「无专有组件」时直接引用。
- **实证**：新 `build.yml` 已在 `main` 上跑通（run `48952344737`，sha `ad9061d`）：
  Publish（自包含 + 原生库外置）→ 校验原生库存在 → 组装包 → 上传 artifact 全部 success；
  签名与 Release 两步按设计跳过（SignPath 变量未配置）。这满足 SignPath「可验证构建」的硬门槛。

### 8.5 提交申请前必须注意

1. README 的 `Code signing policy` 章节**已按现状改写**：明确「当前为自签名、正在申请 SignPath」，
   不再声称已由 SignPath 签名（提交材料与事实不一致会被视为虚假陈述）。
2. 申请表中的 **Download URL** 应填自有 CDN 的最新包：
   `https://share.ailinkfree.com/t/download/PengchuanTray-0.4.5-x64.zip`
3. 通过后**不要**继续用自签名发布正式包；本地自签名（`scripts/sign-tray.ps1`）仅保留用于自测。
4. 局限（提前说明，避免预期落差）：证书签发给 SignPath Foundation，发布者显示为
   「SignPath Foundation」；OV 级签名**不能即时消除** SmartScreen 蓝色提示条，仍需靠下载量积累信誉；
   要「第一次下载零提示」只有 EV 商业证书。
