using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text;

namespace PengchuanTray.LocalSend;

/// <summary>
/// PC 端 LocalSend 发送方（2026-12-13）。
///
/// 为什么单独写一个而不是复用 LocalSendService：
///   Service 是"常驻接收端"，持有长生命周期的 HTTPS 服务与多播监听；
///   发送是一次性动作（右键 → 选设备 → 传完就结束），
///   复用常驻对象会把生命周期和托盘开关耦合在一起。
///
/// 发现方式与手机端一致：不做多播（鸿蒙实测不可用，PC 虽可用但没必要），
/// 直接按 LocalSend 协议 §3.2 单播探测 /24 网段，0.1 秒量级即可列出设备。
/// </summary>
internal sealed class LocalSendSender : IDisposable
{
    private const int DefaultPort = LocalSendProtocol.DefaultPort;
    private const int ProbeTimeoutMs = 700;
    private const int ProbeConcurrency = 32;

    private readonly Action<string> _log;
    private readonly HttpClient _http;

    /// <summary>
    /// 本机身份证书（2026-12-13）：官方 LocalSend 1.19+ 强制 mTLS，
    /// 每个出站 HTTPS 请求都必须带客户端证书，否则握手后立刻被 RST。
    /// 为空时（调试 harness）只对贴传自己的接收端可用。
    /// </summary>
    private readonly LocalSendCertificate? _identity;

    public LocalSendSender(Action<string> log, LocalSendCertificate? identity = null)
    {
        _log = log;
        _identity = identity;
        var handler = new HttpClientHandler
        {
            // 对端是自签名证书；协议靠 fingerprint 识别设备，这里不做 CA 校验
            ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
        };
        if (identity is not null)
        {
            // schannel 会把这张证书作为客户端证书发出（CN/EKU 已按官方要求配置，
            // 见 LocalSendCertificate 的注释）。ClientCertificates 是只读属性，
            // 但返回的集合可直接 Add。
            handler.ClientCertificates.Add(identity.Certificate);
        }
        _http = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(30),
        };
    }

    /// <summary>没有身份证书时的占位指纹（仅调试用；对贴传自有接收端不校验）。</summary>
    public static string SelfFingerprint { get; } = "pengchuan-pc-" + Environment.MachineName.ToLowerInvariant();

    /// <summary>对外声明的指纹：有身份证书时用证书指纹（协议要求），否则用占位值。</summary>
    private string ClaimedFingerprint => _identity?.Fingerprint ?? SelfFingerprint;

    /// <summary>扫描局域网内的 LocalSend 设备（含本机正在运行的接收端）。</summary>
    public async Task<List<LocalSendPeer>> DiscoverAsync(CancellationToken ct = default)
    {
        var result = new List<LocalSendPeer>();
        var localIp = ResolveLocalIpv4();
        if (localIp is null)
        {
            _log("LocalSend 发送：拿不到本机 IPv4，无法扫描");
            return result;
        }

        var seg = localIp.Split('.');
        var prefix = $"{seg[0]}.{seg[1]}.{seg[2]}.";
        var targets = Enumerable.Range(1, 254).Select(i => prefix + i).ToList();

        var gate = new SemaphoreSlim(ProbeConcurrency, ProbeConcurrency);
        var lockObj = new object();
        var tasks = targets.Select(async ip =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var peer = await ProbeAsync(ip, ct).ConfigureAwait(false);
                if (peer is not null)
                {
                    lock (lockObj) { result.Add(peer); }
                }
            }
            finally
            {
                gate.Release();
            }
        });
        await Task.WhenAll(tasks).ConfigureAwait(false);

        // 本机正在跑的接收端会以自身 IP 出现；标记出来便于用户识别
        foreach (var peer in result)
        {
            peer.IsSelf = peer.Address == localIp;
        }
        _log($"LocalSend 发送：扫描完成，发现 {result.Count} 台设备");
        return result.OrderBy(p => p.IsSelf ? 1 : 0).ThenBy(p => p.Alias).ToList();
    }

    /// <summary>向一台设备发送文件；严格按协议先 prepare-upload 再逐个 upload。</summary>
    public async Task<LocalSendSendResult> SendAsync(
        LocalSendPeer peer, IReadOnlyList<string> paths, IProgress<string>? progress = null,
        string? pin = null, CancellationToken ct = default)
    {
        if (paths.Count == 0)
        {
            return new LocalSendSendResult(false, 0, 0, "没有要发送的文件");
        }

        // 目录递归展开（2026-12-13 用户要求）：相对路径随 fileName 一起传，
        // 对端按子目录还原；与 LocalSend 官方 CLI 的行为一致。
        var entries = new List<(string Path, string FileName, long Size, string Sha256)>();
        foreach (var (fullPath, relativeName) in ExpandPaths(paths))
        {
            var info = new FileInfo(fullPath);
            entries.Add((fullPath, relativeName, info.Length,
                await ComputeSha256Async(fullPath, ct).ConfigureAwait(false)));
        }
        if (entries.Count == 0)
        {
            return new LocalSendSendResult(false, 0, 0, "没有可发送的文件");
        }

        var baseUrl = $"https://{peer.Address}:{peer.Port}";
        var files = new Dictionary<string, object>();
        for (var i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            files[$"f{i}"] = new
            {
                id = $"f{i}",
                fileName = e.FileName,
                size = e.Size,
                fileType = "application/octet-stream",
                sha256 = e.Sha256,
            };
        }

        var prepareBody = LocalSendProtocol.ToJson(new
        {
            info = LocalSendProtocol.BuildInfo("贴传电脑", ClaimedFingerprint, DefaultPort),
            files,
        });

        int status;
        string body;
        try
        {
            using var content = new StringContent(prepareBody, Encoding.UTF8, "application/json");
            // 对方若开了 PIN 保护，必须带 ?pin=；空则不带（对端未启用 PIN 时接受）
            var prepareUrl = string.IsNullOrEmpty(pin)
                ? $"{baseUrl}/api/localsend/v2/prepare-upload"
                : $"{baseUrl}/api/localsend/v2/prepare-upload?pin={Uri.EscapeDataString(pin)}";
            using var response = await _http.PostAsync(prepareUrl, content, ct).ConfigureAwait(false);
            status = (int)response.StatusCode;
            body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return new LocalSendSendResult(false, 0, 0, $"连接失败：{ex.GetType().Name}（确认同一 Wi-Fi）");
        }

        if (status == 401)
        {
            return new LocalSendSendResult(false, 0, 0, "对方开启了 PIN 保护，请填写对方 PIN 后重试");
        }
        if (status != 200)
        {
            return new LocalSendSendResult(false, 0, 0, $"对方拒绝接收：HTTP {status}");
        }

        var prepared = LocalSendProtocol.FromJson<PrepareUploadResponse>(body);
        if (prepared?.SessionId is null || prepared.Files is null)
        {
            return new LocalSendSendResult(false, 0, 0, "对方未返回会话");
        }

        var sent = 0;
        var failed = 0;
        var lastError = string.Empty;
        for (var i = 0; i < entries.Count; i++)
        {
            if (ct.IsCancellationRequested)
            {
                break;
            }
            var fileId = $"f{i}";
            var entry = entries[i];
            if (!prepared.Files.TryGetValue(fileId, out var token))
            {
                failed++;
                lastError = "对方未授权该文件";
                continue;
            }

            progress?.Report($"正在发送 {i + 1}/{entries.Count}：{entry.FileName}");
            try
            {
                var url = $"{baseUrl}/api/localsend/v2/upload"
                          + $"?sessionId={Uri.EscapeDataString(prepared.SessionId)}"
                          + $"&fileId={Uri.EscapeDataString(fileId)}"
                          + $"&token={Uri.EscapeDataString(token)}";
                await using var stream = File.OpenRead(entry.Path);
                using var content = new StreamContent(stream);
                content.Headers.ContentType =
                    new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
                using var response = await _http.PostAsync(url, content, ct).ConfigureAwait(false);
                if ((int)response.StatusCode == 200)
                {
                    sent++;
                    _log($"LocalSend 已发送：{entry.FileName}（{entry.Size} 字节）→ {peer.Alias}");
                }
                else
                {
                    failed++;
                    lastError = $"HTTP {(int)response.StatusCode}";
                }
            }
            catch (Exception ex)
            {
                failed++;
                lastError = $"{ex.GetType().Name}";
                _log($"LocalSend 发送失败 {entry.FileName}：{lastError}");
            }
        }

        var ok = failed == 0 && sent == entries.Count;
        return new LocalSendSendResult(
            ok, sent, failed,
            ok ? $"已发送 {sent} 个文件" : $"成功 {sent} 个，失败 {failed} 个（{lastError}）");
    }

    /// <summary>
    /// 把「文件或目录」列表展开成「(绝对路径, 相对文件名)」。
    /// 目录会递归展开，相对路径用 / 分隔（发送方选中的目录名作为根保留）。
    /// </summary>
    private List<(string FullPath, string RelativeName)> ExpandPaths(IReadOnlyList<string> paths)
    {
        var result = new List<(string, string)>();
        foreach (var path in paths)
        {
            if (Directory.Exists(path))
            {
                var rootName = new DirectoryInfo(path).Name;
                var baseDir = Path.GetDirectoryName(Path.GetFullPath(path)) ?? path;
                foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                {
                    var relative = Path.GetRelativePath(baseDir, file).Replace('\\', '/');
                    result.Add((file, relative));
                }
                if (result.Count == 0)
                {
                    _log?.Invoke($"目录为空，跳过：{rootName}");
                }
            }
            else if (File.Exists(path))
            {
                result.Add((path, Path.GetFileName(path)));
            }
            else
            {
                _log?.Invoke($"路径不存在，跳过：{path}");
            }
        }
        return result;
    }

    private async Task<LocalSendPeer?> ProbeAsync(string ip, CancellationToken ct)
    {
        try
        {
            var payload = LocalSendProtocol.ToJson(
                LocalSendProtocol.BuildInfo("贴传电脑", ClaimedFingerprint, DefaultPort));
            using var content = new StringContent(payload, Encoding.UTF8, "application/json");
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(ProbeTimeoutMs);
            using var response = await _http
                .PostAsync($"https://{ip}:{DefaultPort}/api/localsend/v2/register", content, cts.Token)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }
            var body = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            var info = LocalSendProtocol.FromJson<DeviceInfo>(body);
            if (info?.Fingerprint is null)
            {
                return null;
            }
            return new LocalSendPeer
            {
                Address = ip,
                Port = info.Port is > 0 ? info.Port!.Value : DefaultPort,
                Alias = string.IsNullOrWhiteSpace(info.Alias) ? ip : info.Alias!,
                DeviceType = info.DeviceType ?? "desktop",
                Fingerprint = info.Fingerprint,
            };
        }
        catch
        {
            return null; // 该 IP 上没有服务，属正常
        }
    }

    private static async Task<string> ComputeSha256Async(string path, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        using var sha = SHA256.Create();
        var hash = await sha.ComputeHashAsync(stream, ct).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>取本机有线/无线网卡的 IPv4（跳过回环与虚拟网卡）。</summary>
    private static string? ResolveLocalIpv4()
    {
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up ||
                    nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                {
                    continue;
                }
                foreach (var addr in nic.GetIPProperties().UnicastAddresses)
                {
                    if (addr.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
                        !IPAddress.IsLoopback(addr.Address))
                    {
                        return addr.Address.ToString();
                    }
                }
            }
        }
        catch
        {
            // 取不到就返回 null，由调用方提示
        }
        return null;
    }

    /// <summary>释放连接池（调用方用完即弃）</summary>
    public void Dispose() => _http.Dispose();
}

/// <summary>发现到的一台 LocalSend 设备</summary>
internal sealed class LocalSendPeer
{
    public string Address { get; set; } = string.Empty;
    public int Port { get; set; } = LocalSendProtocol.DefaultPort;
    public string Alias { get; set; } = string.Empty;
    public string DeviceType { get; set; } = "desktop";
    public string Fingerprint { get; set; } = string.Empty;

    /// <summary>是否就是本机（本机同时开着 LocalSend 接收端时会出现）</summary>
    public bool IsSelf { get; set; }

    public string DisplayText =>
        $"{(IsSelf ? "[本机] " : string.Empty)}{Alias}  ·  {DeviceType}  ·  {Address}:{Port}";
}

internal sealed record LocalSendSendResult(bool Ok, int Sent, int Failed, string Message);
