using System.Text.Json;

namespace PengchuanTray;

/// <summary>
/// 手机「发件箱」里的一个文件（手机端 <c>/api/outbox/list</c> 返回）。
/// Size / Mtime 用于「只下载新文件」的去重：同名同大小同时间即视为已收过，避免轮询反复覆盖。
/// </summary>
public sealed record RemoteFile(string Name, string Url, long Size = 0, long Mtime = 0)
{
    /// <summary>去重键：名字或大小/时间任一变化都算新文件</summary>
    public string DedupKey => $"{Name}|{Size}|{Mtime}";
}

/// <summary>
/// 手机端发来的一条文字（手机端 <c>/api/clip/latest</c> 返回）。
/// Id 单调递增（毫秒时间戳为基准），电脑端按 Id 去重，避免同一条反复写入剪贴板。
/// Enter=true 表示手机端点了「发送」，电脑端送达文字后还要按一次回车。
/// Ts 是手机端创建该帧的毫秒时间戳（Date.now()），用于「过时投递丢弃」判定；
/// 老版本手机不下发该字段时为 0，调用方按 Id 兜底（Id 本身就是毫秒时间戳）。
/// </summary>
public sealed record RemoteClip(long Id, string Text, bool Enter, string Mode, bool FileDeliver, string[] FileNames, bool Realtime, string[] FileIds, long Ts = 0);

/// <summary>
/// 手机触控板下发的一次鼠标指令（手机端 <c>/api/mouse/latest</c> 返回）。
/// dx/dy 是「自上次消费以来累积的位移」，不是单帧位移——手机端会合并未消费的拖拽事件，
/// 电脑端每次消费都追平到手机当前手势位置，光标因此始终跟手。
/// </summary>
public sealed record RemoteMouse(
    string Kind, bool Active, int Dx, int Dy, int Clicks,
    string Act = "", string Text = "", string Key = "", string Mods = "", int Scroll = 0,
    bool Verified = false, long Seq = 0, long Ts = 0, string Sig = "");

/// <summary>
/// 中继推送来的文字/实时帧（方案 A 推送架构，2026-11-28）。
///
/// 与 <see cref="RemoteClip"/> 的区别：本类型来自 WebSocket 推送，**不经过手机 HTTP**，
/// 因此在手机被系统冻结、HTTP 不可达时仍然能送达。字段与 RemoteClip 一一对应，
/// 只是少了 HTTP 专属的上下文（无需 phone 参数即可注入文字）。
/// </summary>
public sealed record RelayClip(
    long Id, string Text, bool Enter, string Mode, bool FileDeliver, string[] FileNames, bool Realtime,
    string[] FileIds);

/// <summary>
/// 手机局域网服务客户端：只读发件箱 + 流式下载（带 Range 语义的服务端，这里先整文件流式拷贝）。
/// 令牌走查询参数 <c>?t=</c>（与手机端 <c>authorized()</c> 兼容），不写日志。
/// </summary>
public sealed class PhoneClient : IDisposable
{
    /// <summary>
    /// 轮询类请求的超时（2026-11-28 定位到的重大故障根因）。
    ///
    /// 事故形态：手机端应用切后台/被系统冻结时，TCP 连接**能建立但不回响应**
    /// （不会 RST），此前 HttpClient 超时设为 10 分钟，导致一次轮询挂 10 分钟；
    /// 而 TrayContext 的 `_clipPolling` / `_deliverGate` 重入闸门在此期间一直为「忙」，
    /// 后续所有手机→电脑投递被静默跳过 —— 用户表现为「边打边传失效」
    /// 「+号选的图片不会出现在电脑输入框」。一处卡死，全链路瘫痪。
    ///
    /// 局域网轮询的正常耗时是毫秒级，8 秒已极宽松；
    /// 宁可这一次轮询失败（下个 tick 立刻重试），也不能把闸门锁死。
    /// </summary>
    private static readonly TimeSpan PollTimeout = TimeSpan.FromSeconds(8);

    /// <summary>
    /// HttpClient 全局超时：只作为「下载大文件」这类的兜底。
    /// 轮询类请求一律再套 <see cref="PollTimeout"/> 的 CancellationToken，不依赖这个值。
    /// 从 10 分钟下调为 2 分钟：即使某处漏了短超时，也不会再锁死 10 分钟。
    /// </summary>
    private readonly HttpClient _http = new()
    {
        Timeout = TimeSpan.FromMinutes(2)
    };

    /// <summary>
    /// 把调用方的 CancellationToken 与「轮询短超时」合并：
    /// 任一触发即取消，避免轮询把重入闸门长期占住。
    /// </summary>
    private static CancellationTokenSource CreatePollCts(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(PollTimeout);
        return cts;
    }

    public async Task<IReadOnlyList<RemoteFile>> ListOutboxAsync(DiscoveredPhone phone, CancellationToken ct = default)
        => await ListAsync(phone, "/api/outbox/list", ct);

    /// <summary>手机「接收目录」列表（电脑→手机方向上传的文件，自检/排查用）</summary>
    public async Task<IReadOnlyList<RemoteFile>> ListDavAsync(DiscoveredPhone phone, CancellationToken ct = default)
        => await ListAsync(phone, "/api/dav/list", ct);

    /// <summary>
    /// 拉取最新一条「未送达」文字。
    /// 手机端在无新内容时返回 204 空响应，这里必须显式判空——
    /// 直接 JsonDocument.Parse 空串会抛异常，被轮询的空 catch 吞掉后完全看不到原因。
    /// </summary>
    /// <summary>
    /// 拉取一条待执行的鼠标指令。手机端无待执行指令时返回 204，这里对应返回 null。
    /// 触控板激活期间电脑端会以 30ms 间隔调用本方法（见 TrayContext 的快轮询切换）。
    /// </summary>
    public async Task<RemoteMouse?> GetMouseCommandAsync(
        DiscoveredPhone phone, CancellationToken ct = default, string? pairKey = null, string? pairRoom = null)
    {
        var url = $"http://{phone.Host}:{phone.Port}/api/mouse/latest?t={Uri.EscapeDataString(phone.Token)}";
        // 遥控配对（2026-12-16）：电脑在同网带令牌轮询时顺带下发 rk（配对密钥）与 rr（房间号），
        // 手机端收到即持久化；跨网中继帧用该密钥做 HMAC。密钥只走已鉴权的局域网 HTTP，绝不进日志。
        if (!string.IsNullOrEmpty(pairKey))
        {
            url += $"&rk={Uri.EscapeDataString(pairKey)}";
            if (!string.IsNullOrEmpty(pairRoom))
            {
                url += $"&rr={Uri.EscapeDataString(pairRoom)}";
            }
        }
        // 与 GetLatestClipAsync 保持一致的读取方式（GetAsync + ReadAsStringAsync）：
        // 这里刻意不用 HttpCompletionOption.ResponseHeadersRead —— 204 空响应下
        // 提前释放会让手机端的连接状态机拿到半包，触发「请求解析失败」并在 30ms
        // 快轮询里刷屏（真机踩过）。
        using var response = await _http.GetAsync(url, ct);
        if (response.StatusCode == System.Net.HttpStatusCode.NoContent)
        {
            return null;
        }
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }
        var json = await response.Content.ReadAsStringAsync(ct);
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var kind = root.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String
            ? k.GetString() ?? string.Empty
            : string.Empty;
        var active = root.TryGetProperty("active", out var a) && a.ValueKind == JsonValueKind.True;
        var dx = root.TryGetProperty("dx", out var x) && x.TryGetInt32(out var dxv) ? dxv : 0;
        var dy = root.TryGetProperty("dy", out var y) && y.TryGetInt32(out var dyv) ? dyv : 0;
        var clicks = root.TryGetProperty("clicks", out var c) && c.TryGetInt32(out var cv) ? cv : 0;
        var act = root.TryGetProperty("act", out var actEl) && actEl.ValueKind == JsonValueKind.String
            ? actEl.GetString() ?? string.Empty
            : string.Empty;
        var text = root.TryGetProperty("text", out var textEl) && textEl.ValueKind == JsonValueKind.String
            ? textEl.GetString() ?? string.Empty
            : string.Empty;
        var key = root.TryGetProperty("key", out var keyEl) && keyEl.ValueKind == JsonValueKind.String
            ? keyEl.GetString() ?? string.Empty
            : string.Empty;
        var mods = root.TryGetProperty("mods", out var modsEl) && modsEl.ValueKind == JsonValueKind.String
            ? modsEl.GetString() ?? string.Empty
            : string.Empty;
        var scroll = root.TryGetProperty("scroll", out var scrollEl) && scrollEl.TryGetInt32(out var scrollV) ? scrollV : 0;
        // 局域网遥控帧（2026-12-17）：带 seq/ts/sig，由 TrayContext 用配对密钥验签后才执行
        var seq = root.TryGetProperty("seq", out var seqEl) && seqEl.TryGetInt64(out var seqV) ? seqV : 0;
        var ts = root.TryGetProperty("ts", out var tsEl) && tsEl.TryGetInt64(out var tsV) ? tsV : 0;
        var sig = root.TryGetProperty("sig", out var sigEl) && sigEl.ValueKind == JsonValueKind.String
            ? sigEl.GetString() ?? string.Empty
            : string.Empty;
        return new RemoteMouse(kind, active, dx, dy, clicks, act, text, key, mods, scroll, false, seq, ts, sig);
    }

    /// <summary>
    /// 取走所有「尚未送达的文件投递帧」（补偿重放用）。
    ///
    /// 为什么需要它（2026-11-25「+号上传文件点完没反应」根治）：
    /// <see cref="GetLatestClipAsync"/> 只返回 id &gt; sinceId 的那一条。若在文件投递帧
    /// 之前先 ack 了一条 id 更大的实时帧，托盘的 _lastClipId 前进后，这条 id 更小的
    /// 投递帧就被永久跳过——用户以为「+号没反应」。
    /// 本方法直接问手机「还有哪些投递帧没送达」，与 id 顺序无关，彻底消除该竞态。
    /// </summary>
    public async Task<IReadOnlyList<RemoteClip>> GetUndeliveredDeliveriesAsync(
        DiscoveredPhone phone, CancellationToken ct = default)
    {
        var result = new List<RemoteClip>();
        var url = $"http://{phone.Host}:{phone.Port}/api/clip/undelivered"
                + $"?t={Uri.EscapeDataString(phone.Token)}";
        // 短超时：本方法在补偿重放里被调用，且调用方持有 _deliverGate；
        // 一旦挂住会连带锁死正常投递路径（见 PollTimeout 注释）
        using var cts = CreatePollCts(ct);
        using var response = await _http.GetAsync(url, cts.Token);
        if (!response.IsSuccessStatusCode)
        {
            return result;
        }
        var json = await response.Content.ReadAsStringAsync(cts.Token);
        if (string.IsNullOrWhiteSpace(json))
        {
            return result;
        }
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("items", out var items)
            || items.ValueKind != JsonValueKind.Array)
        {
            return result;
        }
        foreach (var one in items.EnumerateArray())
        {
            if (one.ValueKind != JsonValueKind.Object
                || !one.TryGetProperty("id", out var idEl)
                || !idEl.TryGetInt64(out var id))
            {
                continue;
            }
            var text = one.TryGetProperty("text", out var t) ? t.GetString() ?? string.Empty : string.Empty;
            var enter = one.TryGetProperty("enter", out var e) && e.ValueKind == JsonValueKind.True;
            var names = new List<string>();
            if (one.TryGetProperty("fileNames", out var fn) && fn.ValueKind == JsonValueKind.Array)
            {
                foreach (var n in fn.EnumerateArray())
                {
                    if (n.ValueKind == JsonValueKind.String)
                    {
                        names.Add(n.GetString() ?? string.Empty);
                    }
                }
            }
            // 手机端创建该帧的毫秒时间戳：过时投递丢弃的时间基准（缺失时为 0）
            var ts = one.TryGetProperty("ts", out var tsEl) && tsEl.TryGetInt64(out var tsValue) ? tsValue : 0;
            result.Add(new RemoteClip(id, text, enter, string.Empty, true, names.ToArray(), false, ReadFileIds(one), ts));
        }
        return result;
    }

    /// <summary>
    /// 解析帧里的云端文件 id 数组（2026-12-05 跨网根治）。
    /// 旧版手机不下发该字段时返回空数组，调用方自动退回「只走局域网」的原有行为。
    /// </summary>
    private static string[] ReadFileIds(JsonElement root)
    {
        var ids = new List<string>();
        if (root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("fileIds", out var el)
            && el.ValueKind == JsonValueKind.Array)
        {
            foreach (var one in el.EnumerateArray())
            {
                if (one.ValueKind == JsonValueKind.String)
                {
                    var s = one.GetString();
                    if (!string.IsNullOrWhiteSpace(s)) { ids.Add(s); }
                }
            }
        }
        return ids.ToArray();
    }

    public async Task<RemoteClip?> GetLatestClipAsync(DiscoveredPhone phone, long sinceId, CancellationToken ct = default)
    {
        var url = $"http://{phone.Host}:{phone.Port}/api/clip/latest"
                + $"?t={Uri.EscapeDataString(phone.Token)}&since={sinceId}";
        // 短超时：本方法在 PollClipAsync 里被调用，调用方持有 _clipPolling 闸门；
        // 挂住会让后续所有文字/实时帧收不到（边打边传失效的根因）
        using var pollCts = CreatePollCts(ct);
        var json = await _http.GetStringAsync(url, pollCts.Token);
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (!root.TryGetProperty("id", out var idEl) || !idEl.TryGetInt64(out var id))
        {
            return null;
        }
        var text = root.TryGetProperty("text", out var t) ? t.GetString() ?? string.Empty : string.Empty;
        // enter 缺省按 false 处理：老版本手机端不下发该字段时保持「只复制」的原有行为
        var enter = root.TryGetProperty("enter", out var e) && e.ValueKind == JsonValueKind.True;
        // 投递方式由手机端逐条下发；旧版手机不带该字段时留空，由调用方回退到本地默认
        var mode = root.TryGetProperty("mode", out var m) && m.ValueKind == JsonValueKind.String
            ? m.GetString() ?? string.Empty
            : string.Empty;
        // fileDeliver=true：本批新文件要投递到当前焦点输入框（写文件剪贴板 + 粘贴），
        // 而不是只保存到下载目录
        var fileDeliver = root.TryGetProperty("fileDeliver", out var fd) && fd.ValueKind == JsonValueKind.True;
        // 本次要投递的文件名列表（精确投递用）：手机端下发，缺失时为空数组
        var names = new List<string>();
        if (root.TryGetProperty("fileNames", out var fn) && fn.ValueKind == JsonValueKind.Array)
        {
            foreach (var one in fn.EnumerateArray())
            {
                if (one.ValueKind == JsonValueKind.String)
                {
                    var s = one.GetString();
                    if (!string.IsNullOrWhiteSpace(s)) { names.Add(s); }
                }
            }
        }
        // realtime=true：边打边传的打字中间态（允许正文为空，空=清空输入框）；
        // 开关关闭时电脑端直接丢弃，绝不当普通发送处理
        var realtime = root.TryGetProperty("realtime", out var rt) && rt.ValueKind == JsonValueKind.True;
        // 云端文件 id（2026-12-05 跨网根治）：跨网时电脑用 id 换直链下载，不依赖手机局域网
        var fileIds = ReadFileIds(root);
        // 手机端创建该帧的毫秒时间戳：过时投递丢弃的时间基准（缺失时为 0，按 Id 兜底）
        var ts = root.TryGetProperty("ts", out var tsEl) && tsEl.TryGetInt64(out var tsValue) ? tsValue : 0;
        return new RemoteClip(id, text, enter, mode, fileDeliver, names.ToArray(), realtime, fileIds, ts);
    }

    /// <summary>
    /// 确认已写入剪贴板。
    /// 手机端 ack 只标记 delivered、不删除记录，因此重发/回看仍可用。
    /// 用 POST + JSON 载荷，与手机端 pushClip/ackClip 的解码方式一致。
    /// </summary>
    public async Task AckClipAsync(DiscoveredPhone phone, long id, CancellationToken ct = default)
    {
        var url = $"http://{phone.Host}:{phone.Port}/api/clip/ack?t={Uri.EscapeDataString(phone.Token)}";
        var payload = JsonSerializer.Serialize(new { text = id.ToString() });
        using var content = new StringContent(payload, System.Text.Encoding.UTF8, "application/json");
        // 短超时：ack 在轮询闸门内被调用，挂住同样会锁死整条接收链路
        using var pollCts = CreatePollCts(ct);
        using var response = await _http.PostAsync(url, content, pollCts.Token);
        response.EnsureSuccessStatusCode();
    }

    /// <summary>
    /// 把电脑剪贴板文字同步到手机（电脑 → 手机自动同步，2026-12-16 新增）。
    /// 手机端路由：POST /api/clipsync?t=...&amp;id=...&amp;pc=...&amp;ts=...，请求体为纯文本 UTF-8。
    /// id 是 syncId（长整型单调递增），供手机去重；pc 是电脑名（URL 编码后传入，空则手机端显示「电脑」）。
    /// 返回 true=手机已接收；false=网络/服务不可用（调用方据此尝试中继兜底）。
    /// </summary>
    public async Task<bool> PostClipboardSyncAsync(
        DiscoveredPhone phone, string text, long syncId, string pcName, long ts, CancellationToken ct = default)
    {
        try
        {
            var url = $"http://{phone.Host}:{phone.Port}/api/clipsync"
                + $"?t={Uri.EscapeDataString(phone.Token)}"
                + $"&id={syncId}&pc={Uri.EscapeDataString(pcName)}&ts={ts}";
            using var content = new StringContent(text, System.Text.Encoding.UTF8, "text/plain");
            using var pollCts = CreatePollCts(ct);
            using var response = await _http.PostAsync(url, content, pollCts.Token);
            return response.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 快速探测手机局域网服务是否真的可用（token 是否有效、端口是否在听）。
    /// 打开浏览器前先确认，避免把用户带到一个 401/连接失败的页面。
    /// </summary>
    public async Task<bool> PingAsync(DiscoveredPhone phone, int timeoutMs = 800, CancellationToken ct = default)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeoutMs);
            var url = $"http://{phone.Host}:{phone.Port}/api/ping?t={Uri.EscapeDataString(phone.Token)}";
            using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            return response.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    private async Task<IReadOnlyList<RemoteFile>> ListAsync(DiscoveredPhone phone, string path, CancellationToken ct)
    {
        var url = $"http://{phone.Host}:{phone.Port}{path}?t={Uri.EscapeDataString(phone.Token)}";
        var json = await _http.GetStringAsync(url, ct);
        var list = new List<RemoteFile>();
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("files", out var files))
        {
            return list;
        }
        foreach (var item in files.EnumerateArray())
        {
            var name = item.TryGetProperty("name", out var n) ? n.GetString() ?? string.Empty : string.Empty;
            if (name.Length == 0)
            {
                continue;
            }
            var rel = item.TryGetProperty("url", out var u) ? u.GetString() : null;
            // size / mtime 用于「只下载新文件」的去重；老版本手机端不返回时按 0 处理，
            // 此时调用方退化为「本地已存在同名文件则跳过」，不会反复覆盖。
            var size = item.TryGetProperty("size", out var s) && s.TryGetInt64(out var sv) ? sv : 0;
            var mtime = item.TryGetProperty("mtime", out var m) && m.TryGetInt64(out var mv) ? mv : 0;
            list.Add(new RemoteFile(name, rel ?? $"/outbox/{Uri.EscapeDataString(name)}", size, mtime));
        }
        return list;
    }

    /// <summary>
    /// 下载单个文件到目录，返回落地路径。
    /// 本地已存在同名且大小一致时直接跳过（返回已有路径）：
    /// 托盘重启后去重集合会清空，有了这个判断就不会把用户已经收过的文件反复覆盖。
    /// </summary>
    public async Task<string> DownloadAsync(
        DiscoveredPhone phone,
        RemoteFile file,
        string directory,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        try
        {
            Directory.CreateDirectory(directory);
        }
        catch (UnauthorizedAccessException)
        {
            // 2026-11-23 真机故障：托盘以非管理员启动时 Desktop\贴传 可能被拒（UAC/EDR），
            // 降级到 %LOCALAPPDATA%\PengchuanTray\downloads，保证文件能落地。
            directory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "PengchuanTray", "downloads");
            Directory.CreateDirectory(directory);
        }
        var dest = Path.Combine(directory, Sanitize(file.Name));
        if (file.Size > 0)
        {
            var existing = new FileInfo(dest);
            if (existing.Exists && existing.Length == file.Size)
            {
                return dest;
            }
        }
        // 同名文件被其它进程占用（例如用户正在看图/编辑器里开着）时，
        // 直接覆盖会抛 IOException（真机日志：「The process cannot access the file …
        // because it is being used by another process」），整次投递失败、图片不会粘贴。
        // 这里退让成唯一文件名，保证投递成功（宁可多一个副本，也不让用户操作静默失败）。
        dest = ResolveWritablePath(dest);
        var url = $"http://{phone.Host}:{phone.Port}{file.Url}?t={Uri.EscapeDataString(phone.Token)}";

        using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        var total = response.Content.Headers.ContentLength ?? -1;

        await using var input = await response.Content.ReadAsStreamAsync(ct);
        await using var output = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        var buffer = new byte[81920];
        long done = 0;
        int read;
        while ((read = await input.ReadAsync(buffer, ct)) > 0)
        {
            await output.WriteAsync(buffer.AsMemory(0, read), ct);
            done += read;
            if (total > 0)
            {
                progress?.Report((double)done / total);
            }
        }
        return dest;
    }

    /// <summary>
    /// 返回一个「当前可写」的目标路径：若原路径存在且被其它进程占用，
    /// 依次尝试 `名字 (1).ext`、`名字 (2).ext`…… 直到找到未被占用的名字。
    /// 都试不通时返回原路径（让上层走原有异常分支）。
    /// </summary>
    private static string ResolveWritablePath(string path)
    {
        if (!File.Exists(path) || !IsFileLocked(path))
        {
            return path;
        }
        var dir = Path.GetDirectoryName(path) ?? string.Empty;
        var baseName = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        for (var i = 1; i <= 20; i++)
        {
            var candidate = Path.Combine(dir, $"{baseName} ({i}){ext}");
            if (!File.Exists(candidate) || !IsFileLocked(candidate))
            {
                return candidate;
            }
        }
        return path;
    }

    /// <summary>目标文件是否被其它进程独占（能被我们读写即视为未锁定）</summary>
    private static bool IsFileLocked(string path)
    {
        try
        {
            using var probe = new FileStream(
                path, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None);
            return false;
        }
        catch (IOException)
        {
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            // 只读/无权限：无法覆盖，同样按「不可写」处理
            return true;
        }
    }

    /// <summary>文件名清洗：避免手机传来的名字带非法字符或路径穿越</summary>
    public static string Sanitize(string name)
    {
        var cleaned = string.Join("_", name.Split(Path.GetInvalidFileNameChars()));
        cleaned = cleaned.Replace("..", "_");
        return cleaned.Length == 0 ? "unnamed" : cleaned;
    }

    /// <summary>
    /// 上传一个本地文件到手机（电脑 → 手机，右键「发送到手机」）。
    ///
    /// 契约完全照搬局域网网页的上传实现（rawfile/web/app.js 的 putChunk/uploadOne），
    /// **不新增任何手机端接口**——手机端 /dav/ PUT 早已支持分片与幂等续传：
    ///   1) 先发 reset=1 的空请求清空同名临时分片（旧正式文件保留到新文件完成才替换）；
    ///   2) 按 4MB 分片，带 ?offset=N&amp;size=total 逐片 PUT；
    ///   3) 最后一片带 offset=size 触发服务端 commit，正式替换文件。
    ///
    /// 为什么必须分片而不是整包 PUT：手机端有单请求体上限，且分片支持断点续传，
    /// 网页版本就是这么做的（4MB × 4 并发实测明显快于整包）。
    /// </summary>
    public async Task UploadAsync(
        DiscoveredPhone phone,
        string localPath,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        var info = new FileInfo(localPath);
        if (!info.Exists)
        {
            throw new FileNotFoundException($"文件不存在：{localPath}", localPath);
        }
        var total = info.Length;
        var name = Uri.EscapeDataString(Sanitize(info.Name));
        var baseUrl = $"http://{phone.Host}:{phone.Port}/dav/{name}?t={Uri.EscapeDataString(phone.Token)}";

        // 1) 预清空：offset=0&reset=1 空体请求，让服务端 TRUNC 掉旧临时分片
        using (var reset = new HttpRequestMessage(
            HttpMethod.Put, $"{baseUrl}&offset=0&size={total}&reset=1"))
        {
            reset.Content = new ByteArrayContent(Array.Empty<byte>());
            reset.Content.Headers.ContentType =
                new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
            using var resetResp = await _http.SendAsync(reset, ct);
            resetResp.EnsureSuccessStatusCode();
        }

        // 2) 分片上传（顺序发送：右键发送场景通常单文件，简单可靠优先；
        //    并发优化留到「批量发送」那一步再引入，避免过早复杂化）
        const int ChunkSize = 4 * 1024 * 1024;
        await using var fs = new FileStream(
            localPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        var buffer = new byte[ChunkSize];
        long offset = 0;
        while (offset < total)
        {
            ct.ThrowIfCancellationRequested();
            var want = (int)Math.Min(ChunkSize, total - offset);
            var read = await fs.ReadAsync(buffer.AsMemory(0, want), ct);
            if (read <= 0)
            {
                throw new IOException($"读取文件提前结束（offset={offset} total={total}）");
            }
            var chunk = new byte[read];
            Buffer.BlockCopy(buffer, 0, chunk, 0, read);

            using var req = new HttpRequestMessage(
                HttpMethod.Put, $"{baseUrl}&offset={offset}&size={total}");
            req.Content = new ByteArrayContent(chunk);
            req.Content.Headers.ContentType =
                new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
            using var resp = await _http.SendAsync(req, ct);
            resp.EnsureSuccessStatusCode();

            offset += read;
            progress?.Report((double)offset / total);
        }
    }

    public void Dispose() => _http.Dispose();
}
