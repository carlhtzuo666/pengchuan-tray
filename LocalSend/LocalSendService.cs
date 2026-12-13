using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace PengchuanTray.LocalSend;

/// <summary>
/// LocalSend 服务总装：多播发现 + HTTPS 接收端（2026-12-12）。
///
/// 发现流程（按 LocalSend v2.2）：
///   1. 本机向 224.0.0.167:53317 发 announce（announce=true）；
///   2. 对端收到后 POST /api/localsend/v2/register 到本机（走 HTTPS）→ 本机回自己的信息；
///   3. 本机收到对端 announce 时，同样 POST register 到对端（这是"双向发现"，缺一半对面就看不到我们）；
///   4. 多播回复 announce=false 作为 fallback（对端可能不允许入站 HTTP）。
///
/// 为什么不做周期性 announce（全局 §16 禁止周期性拉起）：
///   只在「启动 / 网络地址变化 / 用户手动刷新」时发一次；用户点菜单里的开关即触发。
/// </summary>
internal sealed class LocalSendService : IDisposable
{
    /// <summary>端口回落尝试次数（53317 → 53317+N-1）。</summary>
    private const int PortFallbackCount = 11;

    /// <summary>首选端口（协议默认 53317）。</summary>
    private readonly int _port;

    /// <summary>实际绑定成功的端口；广播与 info 都用它。</summary>
    private int _actualPort;
    private readonly string _alias;
    private readonly string _saveDirectory;
    private readonly Action<string> _log;
    private readonly Action<string, string> _onFileReceived;

    /// <summary>要求发送方提供的 PIN（空表示不校验）</summary>
    private readonly string? _pin;

    private LocalSendCertificate? _certificate;
    private LocalSendServer? _server;
    private UdpClient? _udp;
    private CancellationTokenSource? _cts;
    private Task? _receiveLoop;
    private volatile bool _disposed;

    private readonly HttpClient _registerClient;
    private readonly HttpClientHandler _registerHandler;

    /// <summary>发现到的对端（fingerprint → 设备信息）。仅用于日志/后续发送功能。</summary>
    private readonly Dictionary<string, DeviceInfo> _peers = new(StringComparer.OrdinalIgnoreCase);

    public LocalSendService(
        int port,
        string alias,
        string saveDirectory,
        Action<string> log,
        Action<string, string> onFileReceived,
        string? pin = null)
    {
        _pin = pin;
        _port = port;
        _actualPort = port;
        _alias = alias;
        _saveDirectory = saveDirectory;
        _log = log;
        _onFileReceived = onFileReceived;

        // 对端用自签名证书，这里必须接受任意证书（协议本身靠 fingerprint 识别设备）
        var registerHandler = new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
        };
        // 官方 LocalSend 1.19+ 强制 mTLS：向对端 register 时也要带本机身份证书，
        // 否则对端按「无证书」直接断连（表现为 HttpRequestException，日志里是"自报异常"）。
        // 注意此处证书尚未生成（在 Start 里创建），因此延迟到 Start 里补挂。
        _registerClient = new HttpClient(registerHandler)
        {
            Timeout = TimeSpan.FromSeconds(5),
        };
        _registerHandler = registerHandler;
    }

    public bool IsRunning => _server?.IsRunning == true;

    /// <summary>实际绑定成功的端口（端口回落时可能不是首选端口）。</summary>
    public int ActualPort => _actualPort;

    public string Fingerprint => _certificate?.Fingerprint ?? string.Empty;

    public string SaveDirectory => _saveDirectory;

    public IReadOnlyCollection<DeviceInfo> Peers
    {
        get
        {
            lock (_peers)
            {
                return _peers.Values.ToList();
            }
        }
    }

    public bool Start()
    {
        if (_disposed || IsRunning)
        {
            return IsRunning;
        }
        try
        {
            Directory.CreateDirectory(_saveDirectory);
            _certificate = new LocalSendCertificate(_saveDirectory, _log);
            _registerHandler.ClientCertificates.Add(_certificate.Certificate);

            // 端口自动回落（2026-12-12 用户要求）：本机若已装 LocalSend 官方客户端，
            // 两边会抢 53317。协议允许自定义端口（announce 里带 port 字段），
            // 所以这里从首选端口向后找第一个能绑的，并在广播里如实声明。
            _server = null;
            for (var port = _port; port < _port + PortFallbackCount; port++)
            {
                var candidate = new LocalSendServer(
                    port, _certificate, _saveDirectory, _alias, _log, _onFileReceived);
                candidate.RequiredPin = _pin;
                if (candidate.Start())
                {
                    _server = candidate;
                    _actualPort = port;
                    break;
                }
                candidate.Dispose();
                if (port == _port)
                {
                    _log($"LocalSend 端口 {port} 已被占用，尝试向后回落");
                }
            }

            if (_server is null)
            {
                _log($"LocalSend 启动失败：端口 {_port}~{_port + PortFallbackCount - 1} 全部被占用");
                Dispose();
                return false;
            }
            if (_actualPort != _port)
            {
                _log($"LocalSend 已改用到端口 {_actualPort}（会写在广播里，对端据此连接）");
            }

            _cts = new CancellationTokenSource();
            _udp = CreateMulticastSocket();
            _receiveLoop = Task.Run(() => ReceiveLoopAsync(_udp, _cts.Token));
            Announce(announce: true); // 启动即广播一次，让对方立刻看到我们
            _log($"LocalSend 已就绪：别名「{_alias}」 端口 {_actualPort} 指纹 {Fingerprint[..12]}… "
                + (string.IsNullOrEmpty(_pin) ? "PIN=未启用" : "PIN=已启用"));
            return true;
        }
        catch (Exception ex)
        {
            _log($"LocalSend 启动失败：{ex.GetType().Name}: {ex.Message}");
            Dispose();
            return false;
        }
    }

    /// <summary>网络地址变化时重新广播（事件驱动，非周期）。</summary>
    public void Announce()
    {
        if (IsRunning)
        {
            Announce(announce: true);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        try { _cts?.Cancel(); } catch { /* 退出路径忽略 */ }
        try { _udp?.Dispose(); } catch { /* 同上 */ }
        try { _receiveLoop?.Wait(TimeSpan.FromSeconds(2)); } catch { /* 同上 */ }
        _server?.Dispose();
        _server = null;
        _cts?.Dispose();
        _cts = null;
        _udp = null;
        _receiveLoop = null;
        _registerClient.Dispose();
    }

    private UdpClient CreateMulticastSocket()
    {
        var udp = new UdpClient();
        udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        udp.Client.Bind(new IPEndPoint(IPAddress.Any, _actualPort));
        // 同一台机器上跑两个实现调试时需要回环
        udp.MulticastLoopback = true;

        var group = IPAddress.Parse(LocalSendProtocol.MulticastAddress);
        var joined = 0;
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up ||
                nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
            {
                continue;
            }
            foreach (var addr in nic.GetIPProperties().UnicastAddresses)
            {
                if (addr.Address.AddressFamily != AddressFamily.InterNetwork)
                {
                    continue;
                }
                try
                {
                    udp.JoinMulticastGroup(group, addr.Address);
                    joined++;
                }
                catch
                {
                    // 某些虚拟网卡不支持多播，跳过即可
                }
            }
        }
        _log($"LocalSend 多播已加入 {joined} 个网卡（{LocalSendProtocol.MulticastAddress}:{_actualPort}）");
        return udp;
    }

    private void Announce(bool announce)
    {
        var udp = _udp;
        if (udp is null)
        {
            return;
        }
        try
        {
            var info = LocalSendProtocol.BuildInfo(_alias, Fingerprint, _actualPort);
            info.Announce = announce;
            var bytes = Encoding.UTF8.GetBytes(LocalSendProtocol.ToJson(info));
            udp.Send(bytes, bytes.Length, new IPEndPoint(IPAddress.Parse(LocalSendProtocol.MulticastAddress), _port));
            _log($"LocalSend 已广播设备信息（announce={announce.ToString().ToLowerInvariant()}）");
        }
        catch (Exception ex)
        {
            _log($"LocalSend 广播失败：{ex.GetType().Name}: {ex.Message}");
        }
    }

    private async Task ReceiveLoopAsync(UdpClient udp, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult result;
            try
            {
                result = await udp.ReceiveAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                if (ct.IsCancellationRequested)
                {
                    break;
                }
                _log($"LocalSend 接收失败：{ex.GetType().Name}");
                continue;
            }

            var json = Encoding.UTF8.GetString(result.Buffer);
            var peer = LocalSendProtocol.FromJson<DeviceInfo>(json);
            if (peer is null)
            {
                continue;
            }
            // 避免自己发现自己：协议要求比对 fingerprint
            if (string.Equals(peer.Fingerprint, Fingerprint, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var address = result.RemoteEndPoint.Address.ToString();
            var port = peer.Port ?? _port;
            var alias = peer.Alias ?? address;

            lock (_peers)
            {
                _peers[peer.Fingerprint ?? $"{address}:{port}"] = peer;
            }
            _log($"LocalSend 发现设备：{alias}（{address}:{port}，{peer.DeviceType ?? "?"}）");

            // 对方在"宣布"时，我们要主动 register 回去，否则对方看不到我们
            if (peer.Announce == true)
            {
                _ = RegisterToPeerAsync(address, port, alias, ct);
                Announce(announce: false); // 多播 fallback
            }
        }
    }

    private async Task RegisterToPeerAsync(string address, int port, string alias, CancellationToken ct)
    {
        try
        {
            var info = LocalSendProtocol.BuildInfo(_alias, Fingerprint, _actualPort);
            var content = new StringContent(LocalSendProtocol.ToJson(info), Encoding.UTF8, "application/json");
            using var response = await _registerClient
                .PostAsync($"https://{address}:{port}/api/localsend/v2/register", content, ct)
                .ConfigureAwait(false);
            _log(response.IsSuccessStatusCode
                ? $"LocalSend 已向 {alias} 自报设备信息（对方应能看到我们）"
                : $"LocalSend 向 {alias} 自报失败：HTTP {(int)response.StatusCode}");
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
            {
                _log($"LocalSend 向 {alias} 自报异常：{ex.GetType().Name}: {ex.Message}");
            }
        }
    }
}
