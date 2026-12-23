using System.Net;
using System.Net.Sockets;

namespace PengchuanTray;

/// <summary>发现到的手机端点：URL 已带一次性令牌，可直接给浏览器或下载器使用。</summary>
public sealed record DiscoveredPhone(string Host, int Port, string Token, string Url)
{
    public string Display => $"{Host}:{Port}";
}

/// <summary>
/// mDNS 发现手机（服务类型 <c>_tiechuan._tcp.local</c>）。
///
/// 手机端广播约定（HarmonyOS <c>MdnsAdvertiser</c>）：
///   · 服务名：<c>tiechuan-&lt;token&gt;</c>
///   · TXT：<c>pcId=&lt;token&gt;</c>、<c>v=v1</c>、<c>path=/</c>
///   · 端口：手机本地 HTTP 服务端口（默认 8080）
///
/// 本类只做「状态聚合」：把 MdnsClient 收到的 PTR/SRV/TXT/A 拼成一台手机。
/// </summary>
public sealed class PhoneDiscovery : IDisposable
{
    // 跨端事实：与手机端 MdnsAdvertiser.ets 的 SERVICE_TYPE 必须一致，
    // 权威对照表见 D:\tools\harness-personal\pengchuan-relay\README.md「局域网发现协议」。
    private const string ServiceType = "_tiechuan._tcp.local";
    private const string InstancePrefix = "tiechuan-";

    private sealed class InstanceState
    {
        public string? Target;
        public int Port;
        public string Token = string.Empty;
        public string? Address;
        public DateTime LastSeenUtc;
    }

    private readonly object _gate = new();
    private readonly MdnsClient _mdns = new();
    /// <summary>自定义组播监听（方案 A）：5353 被占用时仍能发现手机</summary>
    private readonly LanListener _lan = new();
    private readonly Dictionary<string, InstanceState> _instances = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _ownDiagnostics = new();

    private CancellationTokenSource? _cts;
    private DiscoveredPhone? _current;
    private DateTime _lastSeenUtc = DateTime.MinValue;
    /// <summary>发现器启动时刻（用于区分「刚启动」与「长期收不到组播」）</summary>
    private DateTime _startedUtc = DateTime.MinValue;
    /// <summary>组播是否已因「从未收到」重建过一次（避免反复重建折腾）</summary>
    private bool _lanRebuiltOnce;
    /// <summary>
    /// HTTP 主动探测用的客户端（A2，2026-11-26）。
    ///
    /// 为什么需要它：组播在很多家用 AP / 路由器上被完全禁用（实测该 Wi-Fi 下
    /// 连标准 mDNS 224.0.0.251:5353 都收不到任何包）。此时只有 TCP 单播可靠——
    /// 电脑按已知网段逐个探测手机端的 `/api/discover`（免鉴权、只回端口），
    /// 探到了就直接建立发现结果。这是「主动发现」而非「被动等广播」。
    /// </summary>
    private static readonly HttpClient ProbeHttp = new(LanHttp.CreateHandler()) { Timeout = TimeSpan.FromMilliseconds(700) };
    /// <summary>上次 HTTP 探测时刻（限流：探测比组播贵，不能每 tick 扫全网段）</summary>
    private DateTime _lastProbeUtc = DateTime.MinValue;
    /// <summary>探测最小间隔：8 秒（网段最多 254 个地址，并发探测开销可控）</summary>
    private static readonly TimeSpan ProbeMinGap = TimeSpan.FromSeconds(8);
    /// <summary>记住上次成功发现的手机 IP（探测优先后缀，缩小扫描范围）</summary>
    private string _lastKnownProbeIp = string.Empty;

    /// <summary>发现结果变化（null 表示手机已下线）</summary>
    public event Action<DiscoveredPhone?>? Changed;

    /// <summary>
    /// mDNS 是否已降级为「单播查询」模式。
    ///
    /// 为 true 说明 UDP 5353 被别的程序（系统 mDNS 服务、Edge 的局域网发现等）占用，
    /// 我们没能绑上标准端口，只能改用临时端口 + QU 单播位查询。
    /// 这种模式下发现可能变慢或漏设备，应当让用户/排查者能看到，而不是静默。
    /// </summary>
    public bool IsMdnsUnicastFallback => _mdns.IsUnicastFallback;

    /// <summary>诊断信息（--probe 写进 probe.json）</summary>
    public IReadOnlyList<string> Diagnostics
    {
        get
        {
            lock (_gate)
            {
                var merged = new List<string>(_ownDiagnostics);
                merged.AddRange(_mdns.Diagnostics);
                merged.AddRange(_lan.Diagnostics);
                return merged;
            }
        }
    }

    public DiscoveredPhone? Current
    {
        get
        {
            lock (_gate)
            {
                // 过期判定 90 秒（2026-11-21 从 30 秒放宽）：
                // 手机端每 2 秒组播一次，正常 30 秒足够；但手机若被系统短暂冻结
                //（长时任务释放、后台管控、锁屏），通告会停一阵，30 秒就判掉线会让
                // 文字轮询与发件箱轮询直接返回（表现为「边打边传突然全断」）。
                // 手机端已改为服务运行期常驻长时任务，此处再留 3 倍余量兜底。
                if (_current is not null && DateTime.UtcNow - _lastSeenUtc > TimeSpan.FromSeconds(90))
                {
                    return null;
                }
                return _current;
            }
        }
    }

    public void Start()
    {
        if (_cts is not null)
        {
            return;
        }
        _startedUtc = DateTime.UtcNow;
        _mdns.RecordsReceived += OnRecordsReceived;
        _mdns.Start();
        // 并行启动自定义组播监听：mDNS 因 5353 被排他占用而失效时，
        // 这条通道仍能发现手机（用户选定的方案 A）。
        _lan.Announced += OnLanAnnounced;
        _lan.Start();
        _cts = new CancellationTokenSource();
        _ = Task.Run(() => QueryLoopAsync(_cts.Token));
    }

    /// <summary>
    /// 收到手机的自定义组播通告：直接构成一次完整发现（地址、端口、令牌都在包里），
    /// 不需要再像 mDNS 那样补发 SRV/TXT 查询。
    /// </summary>
    private void OnLanAnnounced(LanAnnouncement announcement)
    {
        if (announcement.Port <= 0 || announcement.Token.Length == 0)
        {
            return;
        }
        var url = $"http://{announcement.Address}:{announcement.Port}/?t={announcement.Token}";
        var phone = new DiscoveredPhone(announcement.Address, announcement.Port, announcement.Token, url);
        lock (_gate)
        {
            var same = _current is not null &&
                       _current.Host == phone.Host &&
                       _current.Port == phone.Port &&
                       _current.Token == phone.Token;
            if (same)
            {
                // 同一手机重复通告：只刷新心跳，不重复触发 Changed（否则托盘会被反复唤醒）
                _lastSeenUtc = DateTime.UtcNow;
                return;
            }
            _ownDiagnostics.Add($"{DateTime.Now:HH:mm:ss.fff} 组播发现手机 {phone.Display}");
            PublishLocked(phone);
        }
    }

    /// <summary>主动再扫一次（托盘「立即扫描」/ --probe 用）</summary>
    public void Rescan() => _mdns.Query(ServiceType, MdnsClient.TypePtr);

    /// <summary>
    /// 网络切换时清空过期发现结果（2026-11-26）。
    ///
    /// 为什么需要：换 Wi-Fi 后手机 IP 通常变了，但旧发现结果仍缓存着旧 IP，
    /// 托盘会一直拿旧 IP 去重试（实测换网瞬间每 0.5 秒一次 unreachable，刷屏几千行），
    /// 且因为 `_current != null`，HTTP 探测与组播重建都被短路，反而拖慢恢复。
    /// 清空后：探测/组播/mDNS 会立刻重新去找当前网段的手机。
    /// </summary>
    public void ClearStale()
    {
        DiscoveredPhone? previous;
        lock (_gate)
        {
            previous = _current;
            if (previous is null)
            {
                // 没有发现结果也要重置探测限流：换网后应立刻允许再探一轮
                _lastProbeUtc = DateTime.MinValue;
                _lastKnownProbeIp = string.Empty;
                return;
            }
            _current = null;
            _lastSeenUtc = DateTime.MinValue;
            _instances.Clear();
            _lastProbeUtc = DateTime.MinValue;      // 允许立即重探
            _lastKnownProbeIp = string.Empty;       // 旧 IP 在新网段多半已失效
            if (_ownDiagnostics.Count < 200)
            {
                _ownDiagnostics.Add($"{DateTime.Now:HH:mm:ss.fff} 网络变化，清空旧发现结果 {previous.Display}");
            }
        }
        // 事件在锁外触发（null = 手机已下线），让托盘停掉针对旧 IP 的轮询
        Task.Run(() => Changed?.Invoke(null));
    }

    /// <summary>组播通道自愈：**事件驱动，不周期拉起**。
    ///
    /// 2026-11-26 修订：原实现在「从未收到过通告」（LastReceiveUtc == MinValue）时直接 return，
    /// 理由是「那多半是手机没开，重建也收不到」。但真实网络里组播可能**从一开始就被禁用**
    /// （实测该 Wi-Fi 连标准 mDNS 224.0.0.251:5353 都收不到任何包，是 AP 层丢弃），
    /// 于是「从未收到」= 组播通道彻底失效，原逻辑却永不重建 → 永久失明。
    /// 现在区分两种「从未收到」：
    ///   - 启动后不足 90 秒：正常（等手机开机/通告周期），不动；
    ///   - 超过 90 秒仍未收到：判定通道失效，重建一次（重建仍无效则不再反复折腾，
    ///     由 HTTP 主动探测兜住——见 ProbeHttpAsync）。
    /// </summary>
    public void HealLanIfStale(int staleSeconds = 120)
    {
        if (!_lan.IsRunning)
        {
            // 启动失败过（端口被占等）：补一次启动尝试
            _lan.Start();
            return;
        }
        var last = _lan.LastReceiveUtc;
        var now = DateTime.UtcNow;
        if (last == DateTime.MinValue)
        {
            // 见上方注释：区分「刚启动」与「长期收不到」
            if (_startedUtc == DateTime.MinValue || (now - _startedUtc).TotalSeconds < 90)
            {
                return;
            }
            if (_lanRebuiltOnce)
            {
                return; // 已重建过仍收不到 → 该网络确实不支持组播，交给 HTTP 探测
            }
            _lanRebuiltOnce = true;
            lock (_ownDiagnostics)
            {
                _ownDiagnostics.Add(
                    $"{DateTime.Now:HH:mm:ss.fff} 组播从未收到任何包（90 秒），判定该网络可能禁用组播，重建一次");
            }
            _lan.Restart();
            return;
        }
        if ((now - last).TotalSeconds <= staleSeconds)
        {
            return;
        }
        lock (_ownDiagnostics)
        {
            if (_ownDiagnostics.Count < 200)
            {
                _ownDiagnostics.Add(
                    $"{DateTime.Now:HH:mm:ss.fff} 组播 {staleSeconds} 秒无包，重建监听（组成员可能已失效）");
            }
        }
        _lan.Restart();
    }

    /// <summary>
    /// HTTP 主动探测（A2，2026-11-26）：在局域网段内并发探测 <c>/api/discover</c>，
    /// 探到就发布发现结果。
    ///
    /// 为什么要「主动探测」而不是继续等广播：
    /// 实测该 Wi-Fi 下连标准 mDNS 224.0.0.251:5353 都收不到任何组播包（AP 层丢弃），
    /// 组播/广播通道在这类网络里**结构性失效**。而 TCP 单播永远可用（HTTP 已证明）。
    /// 所以正确的根治是「把被动等广播改为主动探单播」，不是再加一条兜底。
    ///
    /// 设计要点：
    ///   1) 仅在「当前没有发现结果」时探测——已发现就不折腾网络；
    ///   2) 8 秒限流，且先探上次成功 IP（命中即停，通常 1 个包就够）；
    ///   3) 并发探测，单地址超时 700ms，整轮最多约 1.5 秒；
    ///   4) 本机回环与 169.254 链路本地地址跳过。
    /// </summary>
    public async Task ProbeHttpAsync(CancellationToken ct = default)
    {
        // 必须用带过期判定的 Current：_current 在超时后不会被清空，
        // 若用原始字段判断，一次手机短暂失联后就会永久早退、不再主动探测。
        if (Current is not null)
        {
            return; // 已有未过期的发现结果，无需探测
        }
        var now = DateTime.UtcNow;
        if ((now - _lastProbeUtc) < ProbeMinGap)
        {
            return;
        }
        _lastProbeUtc = now;

        // 先探「上次成功的 IP」（换网后 IP 往往只变最后一段，优先命中省时间）
        if (_lastKnownProbeIp.Length > 0)
        {
            var hit = await ProbeOneAsync(_lastKnownProbeIp, ct);
            if (hit is not null)
            {
                PublishProbeResult(hit);
                return;
            }
        }

        // 再全段扫本机所在网段（只扫本机前缀，不跨网段乱扫）
        foreach (var localIp in LocalIpv4Prefixes())
        {
            var hosts = Enumerable.Range(1, 254)
                .Select(i => $"{localIp}{i}")
                .Where(ip => ip != _lastKnownProbeIp);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var tasks = hosts.Select(ip => ProbeOneAsync(ip, linked.Token)).ToList();
            while (tasks.Count > 0)
            {
                var done = await Task.WhenAny(tasks);
                tasks.Remove(done);
                var result = await done;
                if (result is not null)
                {
                    linked.Cancel(); // 命中即停，别继续扫
                    PublishProbeResult(result);
                    return;
                }
            }
        }
    }

    /// <summary>取本机所有 IPv4 网段前缀（如 "192.168.3."），跳过回环/链路本地</summary>
    private static IEnumerable<string> LocalIpv4Prefixes()
    {
        var result = new List<string>();
        foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up ||
                nic.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback)
            {
                continue;
            }
            foreach (var addr in nic.GetIPProperties().UnicastAddresses)
            {
                if (addr.Address.AddressFamily != AddressFamily.InterNetwork)
                {
                    continue;
                }
                var text = addr.Address.ToString();
                if (text.StartsWith("127.") || text.StartsWith("169.254."))
                {
                    continue;
                }
                var lastDot = text.LastIndexOf('.');
                if (lastDot > 0)
                {
                    var prefix = text.Substring(0, lastDot + 1);
                    if (!result.Contains(prefix))
                    {
                        result.Add(prefix);
                    }
                }
            }
        }
        return result;
    }

    /// <summary>探测单个地址的 /api/discover；命中返回手机信息，否则 null</summary>
    private static async Task<ProbeHit?> ProbeOneAsync(string ip, CancellationToken ct)
    {
        try
        {
            var url = $"http://{ip}:8080/api/discover";
            using var response = await ProbeHttp.GetAsync(url, ct);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }
            var json = await response.Content.ReadAsStringAsync(ct);
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("app", out var app) || app.GetString() != "tiechuan")
            {
                return null;
            }
            if (!root.TryGetProperty("port", out var portEl) || !portEl.TryGetInt32(out var port) || port <= 0)
            {
                return null;
            }
            var token = root.TryGetProperty("token", out var t) ? (t.GetString() ?? string.Empty) : string.Empty;
            if (token.Length < 16)
            {
                return null;
            }
            return new ProbeHit(ip, port, token);
        }
        catch
        {
            // 该地址没有手机在监听（绝大多数情况）：静默跳过
            return null;
        }
    }

    private void PublishProbeResult(ProbeHit hit)
    {
        var url = $"http://{hit.Ip}:{hit.Port}/?t={hit.Token}";
        _lastKnownProbeIp = hit.Ip;
        lock (_gate)
        {
            PublishLocked(new DiscoveredPhone(hit.Ip, hit.Port, hit.Token, url));
            if (_ownDiagnostics.Count < 200)
            {
                _ownDiagnostics.Add($"{DateTime.Now:HH:mm:ss.fff} HTTP 探测发现手机 {hit.Ip}:{hit.Port}");
            }
        }
    }

    /// <summary>HTTP 探测命中的结果</summary>
    private sealed record ProbeHit(string Ip, int Port, string Token);

    private async Task QueryLoopAsync(CancellationToken ct)
    {
        // 退避策略：托盘改常驻后不能一直每秒查一次 mDNS（笔记本耗电 + 无线空口负担）。
        // 前 30 秒密集发现（1 秒一轮，保证「碰标签后马上就看到手机」），
        // 之后退避到 10 秒一轮（手机重新出现时最多晚 10 秒被发现，可接受）。
        var startedAt = Environment.TickCount64;
        while (!ct.IsCancellationRequested)
        {
            Rescan();
            // 已发现实例但缺字段的，立刻补发 SRV/TXT 查询（不再等 3 秒）
            List<string> pending;
            lock (_gate)
            {
                pending = _instances
                    .Where(kv => kv.Value.Address is null || kv.Value.Port == 0 || kv.Value.Token.Length == 0)
                    .Select(kv => kv.Key)
                    .ToList();
            }
            foreach (var name in pending)
            {
                _mdns.Query(name, MdnsClient.TypeSrv);
                _mdns.Query(name, MdnsClient.TypeTxt);
            }
            try
            {
                var elapsedMs = Environment.TickCount64 - startedAt;
                var intervalMs = elapsedMs < 30_000 ? 1000 : 10_000;
                await Task.Delay((int)intervalMs, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private void OnRecordsReceived(IReadOnlyList<MdnsRecord> records)
    {
        var queries = new List<(string Name, ushort Type)>();
        lock (_gate)
        {
            foreach (var record in records)
            {
                if (record.Type == MdnsClient.TypePtr &&
                    record.Name.IndexOf("_tiechuan._tcp", StringComparison.OrdinalIgnoreCase) >= 0 &&
                    !string.IsNullOrEmpty(record.Target))
                {
                    var instance = record.Target!;
                    if (!instance.StartsWith(InstancePrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    if (!_instances.ContainsKey(instance))
                    {
                        _instances[instance] = new InstanceState();
                        _ownDiagnostics.Add($"{DateTime.Now:HH:mm:ss.fff} 发现实例 {instance}");
                        // 新实例：立刻补 SRV/TXT，避免等下一轮 1 秒
                        queries.Add((instance, MdnsClient.TypeSrv));
                        queries.Add((instance, MdnsClient.TypeTxt));
                    }
                    var ptrState = _instances[instance];
                    ptrState.LastSeenUtc = DateTime.UtcNow;
                    // mDNS 报文来源就是手机 IP：不必再等 A 记录往返
                    if (ptrState.Address is null && record.SourceAddress is not null)
                    {
                        ptrState.Address = record.SourceAddress;
                    }
                }
                else if (record.Type == MdnsClient.TypeSrv && _instances.TryGetValue(record.Name, out var srvState))
                {
                    srvState.Port = record.Port;
                    srvState.Target = record.Target;
                    srvState.LastSeenUtc = DateTime.UtcNow;
                    if (srvState.Address is null && record.SourceAddress is not null)
                    {
                        srvState.Address = record.SourceAddress;
                    }
                    if (srvState.Address is null && !string.IsNullOrEmpty(record.Target))
                    {
                        queries.Add((record.Target!, MdnsClient.TypeA));
                    }
                }
                else if (record.Type == MdnsClient.TypeTxt && _instances.TryGetValue(record.Name, out var txtState))
                {
                    var pcId = record.Texts.FirstOrDefault(t => t.StartsWith("pcId=", StringComparison.OrdinalIgnoreCase));
                    if (!string.IsNullOrEmpty(pcId))
                    {
                        txtState.Token = pcId!["pcId=".Length..];
                    }
                    txtState.LastSeenUtc = DateTime.UtcNow;
                    if (txtState.Address is null && record.SourceAddress is not null)
                    {
                        txtState.Address = record.SourceAddress;
                    }
                }
                else if ((record.Type == MdnsClient.TypeA || record.Type == MdnsClient.TypeAaaa) &&
                         !string.IsNullOrEmpty(record.Address))
                {
                    // A 记录的名字是 SRV 的 Target，需要反查是哪台手机
                    foreach (var kv in _instances)
                    {
                        if (!string.IsNullOrEmpty(kv.Value.Target) &&
                            string.Equals(kv.Value.Target, record.Name, StringComparison.OrdinalIgnoreCase))
                        {
                            kv.Value.Address = record.Address;
                            kv.Value.LastSeenUtc = DateTime.UtcNow;
                        }
                    }
                }
            }

            // 清理 15 秒没再出现的实例：手机重启后旧 token 不能抢先被打开
            var cutoff = DateTime.UtcNow.AddSeconds(-15);
            var stale = _instances
                .Where(kv => kv.Value.LastSeenUtc < cutoff)
                .Select(kv => kv.Key)
                .ToList();
            foreach (var name in stale)
            {
                _instances.Remove(name);
                _ownDiagnostics.Add($"{DateTime.Now:HH:mm:ss.fff} 过期实例 {name}");
            }

            // 同一 IP:port 只保留最新的 mDNS 实例：
            // 手机重启/页面重开会换 token，旧实例若还缓存着，会让托盘在两个 token 间反复切换。
            var keepByEndpoint = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var duplicates = new List<string>();
            foreach (var kv in _instances)
            {
                if (kv.Value.Address is null || kv.Value.Port == 0)
                {
                    continue;
                }
                var endpoint = $"{kv.Value.Address}:{kv.Value.Port}";
                if (!keepByEndpoint.TryGetValue(endpoint, out var keep))
                {
                    keepByEndpoint[endpoint] = kv.Key;
                    continue;
                }
                if (kv.Value.LastSeenUtc > _instances[keep].LastSeenUtc)
                {
                    duplicates.Add(keep);
                    keepByEndpoint[endpoint] = kv.Key;
                }
                else
                {
                    duplicates.Add(kv.Key);
                }
            }
            foreach (var name in duplicates)
            {
                _instances.Remove(name);
                _ownDiagnostics.Add($"{DateTime.Now:HH:mm:ss.fff} 同端点旧实例 {name}");
            }

            // 选“最近活跃且字段完整”的一台，而不是字典里的第一台
            KeyValuePair<string, InstanceState>? best = null;
            foreach (var kv in _instances)
            {
                if (kv.Value.Address is null || kv.Value.Port == 0)
                {
                    continue;
                }
                if (best is null || kv.Value.LastSeenUtc > best.Value.Value.LastSeenUtc)
                {
                    best = kv;
                }
            }
            if (best is not null)
            {
                var state = best.Value.Value;
                var token = state.Token.Length > 0
                    ? state.Token
                    : best.Value.Key.Split('.')[0][InstancePrefix.Length..];
                var phone = new DiscoveredPhone(state.Address!, state.Port, token,
                    $"http://{state.Address}:{state.Port}/?t={Uri.EscapeDataString(token)}");
                PublishLocked(phone);
            }
        }
        // 查询放到锁外，避免持锁做 socket 发送
        foreach (var query in queries)
        {
            _mdns.Query(query.Name, query.Type);
        }
    }

    private void PublishLocked(DiscoveredPhone phone)
    {
        var previous = _current;
        _current = phone;
        _lastSeenUtc = DateTime.UtcNow;
        if (previous is null || previous.Host != phone.Host || previous.Port != phone.Port || previous.Token != phone.Token)
        {
            _ownDiagnostics.Add($"{DateTime.Now:HH:mm:ss.fff} 就绪 {phone.Url}");
            // 事件在锁外触发，避免回调里再次加锁死锁
            Task.Run(() => Changed?.Invoke(phone));
        }
    }

    public void Dispose()
    {
        try
        {
            _cts?.Cancel();
        }
        catch
        {
            // 忽略
        }
        _mdns.RecordsReceived -= OnRecordsReceived;
        _mdns.Dispose();
        _lan.Announced -= OnLanAnnounced;
        _lan.Dispose();
        _cts = null;
    }
}
