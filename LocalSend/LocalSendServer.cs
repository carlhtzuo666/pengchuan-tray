using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PengchuanTray.LocalSend;

/// <summary>
/// LocalSend 接收端：HTTPS 服务 + 会话管理 + 落盘（2026-12-12）。
///
/// 为什么手写 HTTP 而不是用 HttpListener/Kestrel：
///   · HttpListener 走 HTTPS 需要 netsh 预绑定证书 + 管理员权限，托盘是 asInvoker；
///   · Kestrel 会引入 ASP.NET Core 依赖，把 56 MB 的包再撑大。
///   因此用 TcpListener + SslStream 自己握手 + 最小 HTTP/1.1 解析，零新依赖、免管理员。
///
/// 协议按 LocalSend v2.2（官方 spec）：
///   POST /api/localsend/v2/prepare-upload  → 分配 sessionId 与每文件 token
///   POST /api/localsend/v2/upload?...      → 二进制落盘，按 sha256 校验
///   POST /api/localsend/v2/cancel?...      → 取消会话
///   POST /api/localsend/v2/register        → 回应对方的发现请求
///   GET  /api/localsend/v2/info            → 调试用
/// </summary>
internal sealed class LocalSendServer : IDisposable
{
    private const int MaxHeaderBytes = 16 * 1024;
    private const int MaxJsonBodyBytes = 1024 * 1024;
    private const int MaxConcurrentClients = 8;
    private static readonly TimeSpan SessionLifetime = TimeSpan.FromMinutes(10);

    private readonly int _port;
    private readonly LocalSendCertificate _certificate;
    private readonly string _saveDirectory;
    private readonly string _alias;
    private readonly Action<string> _log;

    /// <summary>文件接收成功回调：(最终路径, 发送方别名)。由托盘用于弹气泡。</summary>
    private readonly Action<string, string> _onFileReceived;

    private readonly object _sessionsLock = new();
    private readonly Dictionary<string, UploadSession> _sessions = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _clientSlots = new(MaxConcurrentClients, MaxConcurrentClients);

    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptLoop;
    private volatile bool _disposed;

    public LocalSendServer(
        int port,
        LocalSendCertificate certificate,
        string saveDirectory,
        string alias,
        Action<string> log,
        Action<string, string> onFileReceived)
    {
        _port = port;
        _certificate = certificate;
        _saveDirectory = saveDirectory;
        _alias = alias;
        _log = log;
        _onFileReceived = onFileReceived;
    }

    public bool IsRunning => _acceptLoop is { IsCompleted: false };

    public string Fingerprint => _certificate.Fingerprint;

    public string SaveDirectory => _saveDirectory;

    /// <summary>要求发送方提供的 PIN；为空表示不校验（2026-12-13）</summary>
    public string? RequiredPin { get; set; }

    /// <summary>对外暴露的设备信息（announce / register / info 共用）。</summary>
    public DeviceInfo Info() => LocalSendProtocol.BuildInfo(_alias, _certificate.Fingerprint, _port);

    public bool Start()
    {
        if (_disposed || IsRunning)
        {
            return IsRunning;
        }
        try
        {
            Directory.CreateDirectory(_saveDirectory);
            _listener = new TcpListener(IPAddress.Any, _port);
            _listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            _listener.Start();
            _cts = new CancellationTokenSource();
            _acceptLoop = Task.Run(() => AcceptLoopAsync(_cts.Token));
            _log($"LocalSend 已启动：HTTPS :{_port}（保存到 {_saveDirectory}）");
            return true;
        }
        catch (Exception ex)
        {
            // 端口冲突是常见且可恢复的（上层会自动回落到下一个端口），
            // 因此这里只报"端口不可用"，不要用"启动失败"误导用户。
            _log($"LocalSend 端口 {_port} 不可用：{ex.GetType().Name}: {ex.Message}");
            Dispose();
            return false;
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
        try { _listener?.Stop(); } catch { /* 同上 */ }
        try { _acceptLoop?.Wait(TimeSpan.FromSeconds(2)); } catch { /* 同上 */ }
        _listener = null;
        _acceptLoop = null;
        _cts?.Dispose();
        _cts = null;
        _clientSlots.Dispose();
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener is not null)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                // 监听器被关闭属于正常退出；其它错误记一次后继续
                if (ct.IsCancellationRequested)
                {
                    break;
                }
                _log($"LocalSend 接受连接失败：{ex.GetType().Name}");
                continue;
            }

            _ = Task.Run(async () =>
            {
                await _clientSlots.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    await HandleClientAsync(client, ct).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    if (!ct.IsCancellationRequested)
                    {
                        _log($"LocalSend 处理请求异常：{ex.GetType().Name}: {ex.Message}");
                    }
                }
                finally
                {
                    try { client.Close(); } catch { /* 忽略 */ }
                    _clientSlots.Release();
                }
            }, ct);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        client.NoDelay = true;
        await using var network = client.GetStream();
        await using var tls = new SslStream(network, leaveInnerStreamOpen: true);

        using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        handshakeCts.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            // LocalSend 客户端用的是自签名证书 + fingerprint 校验，这里不需要客户端证书
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = _certificate.Certificate,
                ClientCertificateRequired = false,
                EnabledSslProtocols = System.Security.Authentication.SslProtocols.Tls12
                                      | System.Security.Authentication.SslProtocols.Tls13,
                CertificateRevocationCheckMode = System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck,
            }, handshakeCts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // 对端不是 TLS（例如有人用 http 探测）时会走到这里，属正常噪音，只记调试级
            _log($"LocalSend TLS 握手失败：{ex.GetType().Name}: {ex.Message}");
            return;
        }

        var request = await ReadRequestHeadAsync(tls, ct).ConfigureAwait(false);
        if (request is null)
        {
            return;
        }

        await RouteAsync(tls, request, ct).ConfigureAwait(false);
    }

    /// <summary>读取请求行与头部（不读 body）。</summary>
    private static async Task<RequestHead?> ReadRequestHeadAsync(Stream stream, CancellationToken ct)
    {
        var buffer = new MemoryStream();
        var one = new byte[1];
        var matched = 0;
        while (buffer.Length < MaxHeaderBytes)
        {
            var read = await stream.ReadAsync(one, ct).ConfigureAwait(false);
            if (read <= 0)
            {
                return null;
            }
            buffer.WriteByte(one[0]);
            // 逐字节找 \r\n\r\n：LocalSend 的请求头很小，这样最简单也最稳
            if ((matched == 0 && one[0] == (byte)'\r') ||
                (matched == 1 && one[0] == (byte)'\n') ||
                (matched == 2 && one[0] == (byte)'\r') ||
                (matched == 3 && one[0] == (byte)'\n'))
            {
                matched++;
                if (matched == 4)
                {
                    break;
                }
            }
            else
            {
                matched = one[0] == (byte)'\r' ? 1 : 0;
            }
        }

        var text = Encoding.ASCII.GetString(buffer.ToArray());
        var lines = text.Split("\r\n", StringSplitOptions.None);
        if (lines.Length == 0)
        {
            return null;
        }

        var parts = lines[0].Split(' ');
        if (parts.Length < 3)
        {
            return null;
        }

        var head = new RequestHead { Method = parts[0].ToUpperInvariant(), Target = parts[1] };
        var queryIndex = head.Target.IndexOf('?');
        if (queryIndex >= 0)
        {
            head.Path = head.Target[..queryIndex];
            head.Query = ParseQuery(head.Target[(queryIndex + 1)..]);
        }
        else
        {
            head.Path = head.Target;
        }

        for (var i = 1; i < lines.Length; i++)
        {
            var colon = lines[i].IndexOf(':');
            if (colon <= 0)
            {
                continue;
            }
            head.Headers[lines[i][..colon].Trim()] = lines[i][(colon + 1)..].Trim();
        }
        return head;
    }

    private static Dictionary<string, string> ParseQuery(string raw)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in raw.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            if (eq < 0)
            {
                result[Uri.UnescapeDataString(pair)] = string.Empty;
            }
            else
            {
                result[Uri.UnescapeDataString(pair[..eq])] = Uri.UnescapeDataString(pair[(eq + 1)..]);
            }
        }
        return result;
    }

    private async Task RouteAsync(Stream stream, RequestHead request, CancellationToken ct)
    {
        var contentLength = request.ContentLength;

        switch (request.Path)
        {
            case "/api/localsend/v2/register":
            {
                var body = await ReadBodyAsync(stream, contentLength, MaxJsonBodyBytes, ct).ConfigureAwait(false);
                var peer = LocalSendProtocol.FromJson<DeviceInfo>(Encoding.UTF8.GetString(body));
                _log($"LocalSend 发现请求来自：{peer?.Alias ?? "未知设备"}（{peer?.DeviceType ?? "?"}）");
                await WriteJsonAsync(stream, 200, Info(), ct).ConfigureAwait(false);
                return;
            }

            case "/api/localsend/v2/info":
            {
                await WriteJsonAsync(stream, 200, Info(), ct).ConfigureAwait(false);
                return;
            }

            case "/api/localsend/v2/prepare-upload":
            {
                // PIN 校验放在 prepare 阶段（协议约定）：错误就直接 401，不建会话
                if (!string.IsNullOrEmpty(RequiredPin))
                {
                    var supplied = request.Query.TryGetValue("pin", out var pin) ? pin : string.Empty;
                    if (!string.Equals(supplied, RequiredPin, StringComparison.Ordinal))
                    {
                        _log($"LocalSend 拒绝发送请求：PIN 不正确（来自 {request.Query.GetValueOrDefault("pin", "未提供")}）");
                        await WriteEmptyAsync(stream, 401, ct).ConfigureAwait(false);
                        return;
                    }
                }
                var body = await ReadBodyAsync(stream, contentLength, MaxJsonBodyBytes, ct).ConfigureAwait(false);
                await HandlePrepareUploadAsync(stream, body, ct).ConfigureAwait(false);
                return;
            }

            case "/api/localsend/v2/upload":
            {
                await HandleUploadAsync(stream, request, ct).ConfigureAwait(false);
                return;
            }

            case "/api/localsend/v2/cancel":
            {
                if (request.Query.TryGetValue("sessionId", out var sessionId))
                {
                    lock (_sessionsLock)
                    {
                        _sessions.Remove(sessionId);
                    }
                    _log($"LocalSend 会话已取消：{sessionId}");
                }
                await WriteEmptyAsync(stream, 200, ct).ConfigureAwait(false);
                return;
            }

            default:
                await WriteEmptyAsync(stream, 404, ct).ConfigureAwait(false);
                return;
        }
    }

    private async Task HandlePrepareUploadAsync(Stream stream, byte[] body, CancellationToken ct)
    {
        var request = LocalSendProtocol.FromJson<PrepareUploadRequest>(Encoding.UTF8.GetString(body));
        if (request?.Files is null || request.Files.Count == 0)
        {
            await WriteEmptyAsync(stream, 204, ct).ConfigureAwait(false); // 协议：无文件需要传
            return;
        }

        var alias = request.Info?.Alias ?? "未知设备";
        var sessionId = Guid.NewGuid().ToString("N");
        var tokens = new Dictionary<string, string>(StringComparer.Ordinal);
        var files = new Dictionary<string, PendingFile>(StringComparer.Ordinal);

        foreach (var (key, meta) in request.Files)
        {
            var fileId = string.IsNullOrWhiteSpace(meta.Id) ? key : meta.Id!;
            var token = Guid.NewGuid().ToString("N");
            tokens[fileId] = token;
            files[fileId] = new PendingFile
            {
                FileId = fileId,
                FileName = SanitizeRelativePath(meta.FileName),
                Size = meta.Size,
                Sha256 = string.IsNullOrWhiteSpace(meta.Sha256) ? null : meta.Sha256!.ToLowerInvariant(),
                Token = token,
            };
        }

        lock (_sessionsLock)
        {
            PruneExpiredSessions();
            _sessions[sessionId] = new UploadSession
            {
                SessionId = sessionId,
                PeerAlias = alias,
                CreatedTicks = Environment.TickCount64,
                Files = files,
            };
        }

        _log($"LocalSend 接收会话已建立：{alias} 发来 {files.Count} 个文件（session={sessionId[..8]}…）");
        await WriteJsonAsync(stream, 200, new PrepareUploadResponse
        {
            SessionId = sessionId,
            Files = tokens,
        }, ct).ConfigureAwait(false);
    }

    private async Task HandleUploadAsync(Stream stream, RequestHead request, CancellationToken ct)
    {
        if (!request.Query.TryGetValue("sessionId", out var sessionId) ||
            !request.Query.TryGetValue("fileId", out var fileId) ||
            !request.Query.TryGetValue("token", out var token))
        {
            await WriteEmptyAsync(stream, 400, ct).ConfigureAwait(false);
            return;
        }

        UploadSession? session;
        PendingFile? file;
        lock (_sessionsLock)
        {
            _sessions.TryGetValue(sessionId, out session);
            file = session?.Files.GetValueOrDefault(fileId);
        }

        if (session is null || file is null)
        {
            await WriteEmptyAsync(stream, 403, ct).ConfigureAwait(false);
            return;
        }
        if (!string.Equals(file.Token, token, StringComparison.Ordinal))
        {
            await WriteEmptyAsync(stream, 403, ct).ConfigureAwait(false);
            return;
        }
        // 上传体两种形式：定长（Content-Length）或分块（Transfer-Encoding: chunked）。
        // 官方 LocalSend 的 Rust 客户端上传用 chunked（2026-12-13 实测 CLI 返回 400），
        // 只认 Content-Length 会把官方客户端的上传全部拒掉。
        var isChunked = request.Headers.TryGetValue("Transfer-Encoding", out var te)
                        && te.Contains("chunked", StringComparison.OrdinalIgnoreCase);
        if (request.ContentLength <= 0 && !isChunked)
        {
            await WriteEmptyAsync(stream, 400, ct).ConfigureAwait(false);
            return;
        }

        var targetPath = BuildUniquePath(file.FileName);
        var tempPath = targetPath + ".part";
        string actualHash;
        try
        {
            actualHash = isChunked
                ? await CopyChunkedBodyToFileAsync(stream, tempPath, ct).ConfigureAwait(false)
                : await CopyBodyToFileAsync(stream, request.ContentLength, tempPath, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log($"LocalSend 写入失败：{ex.GetType().Name}: {ex.Message}");
            TryDelete(tempPath);
            await WriteEmptyAsync(stream, 500, ct).ConfigureAwait(false);
            return;
        }

        if (file.Sha256 is not null && !string.Equals(actualHash, file.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            TryDelete(tempPath);
            _log($"LocalSend 校验失败：{file.FileName}（期望 {file.Sha256[..8]}… 实际 {actualHash[..8]}…）");
            await WriteEmptyAsync(stream, 422, ct).ConfigureAwait(false);
            return;
        }

        try
        {
            File.Move(tempPath, targetPath, overwrite: false);
        }
        catch (Exception ex)
        {
            TryDelete(tempPath);
            _log($"LocalSend 保存失败：{ex.GetType().Name}: {ex.Message}");
            await WriteEmptyAsync(stream, 500, ct).ConfigureAwait(false);
            return;
        }

        _log($"LocalSend 已收到：{Path.GetFileName(targetPath)}（{file.Size} 字节，来自 {session.PeerAlias}）");
        await WriteEmptyAsync(stream, 200, ct).ConfigureAwait(false);
        _onFileReceived(targetPath, session.PeerAlias);
    }

    /// <summary>把 body 流式写入文件并计算 SHA-256（同名文件已存在时自动加序号，绝不覆盖）。</summary>
    private static async Task<string> CopyBodyToFileAsync(
        Stream stream, long contentLength, string path, CancellationToken ct)
    {
        await using var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None,
            81920, useAsync: true);
        using var sha = SHA256.Create();
        var buffer = new byte[81920];
        var remaining = contentLength;
        while (remaining > 0)
        {
            var want = (int)Math.Min(buffer.Length, remaining);
            var read = await stream.ReadAsync(buffer.AsMemory(0, want), ct).ConfigureAwait(false);
            if (read <= 0)
            {
                throw new IOException($"连接提前关闭，还差 {remaining} 字节");
            }
            await file.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            sha.TransformBlock(buffer, 0, read, null, 0);
            remaining -= read;
        }
        sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        return Convert.ToHexString(sha.Hash!).ToLowerInvariant();
    }

    /// <summary>
    /// 以 HTTP/1.1 chunked 编码读取请求体并写入文件，同时计算 SHA-256。
    /// 帧格式：`&lt;hex size&gt;[;ext]\r\n&lt;data&gt;\r\n`，size=0 结束（其后可能有 trailer 头，读到空行为止）。
    /// </summary>
    private static async Task<string> CopyChunkedBodyToFileAsync(
        Stream stream, string path, CancellationToken ct)
    {
        await using var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None,
            81920, useAsync: true);
        using var sha = SHA256.Create();
        var buffer = new byte[81920];

        while (true)
        {
            var sizeLine = await ReadLineAsync(stream, ct).ConfigureAwait(false);
            if (sizeLine is null)
            {
                throw new IOException("chunked 体意外结束（缺块大小行）");
            }
            var hex = sizeLine.Split(';')[0].Trim();
            if (!int.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out var chunkSize))
            {
                throw new IOException($"非法 chunk 大小：{sizeLine}");
            }
            if (chunkSize == 0)
            {
                // 读掉 trailer（若有）直到空行
                while (true)
                {
                    var trailer = await ReadLineAsync(stream, ct).ConfigureAwait(false);
                    if (trailer is null || trailer.Length == 0)
                    {
                        break;
                    }
                }
                break;
            }

            var remaining = chunkSize;
            while (remaining > 0)
            {
                var want = (int)Math.Min(buffer.Length, remaining);
                var read = await stream.ReadAsync(buffer.AsMemory(0, want), ct).ConfigureAwait(false);
                if (read <= 0)
                {
                    throw new IOException($"chunk 数据不完整，还差 {remaining} 字节");
                }
                await file.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                sha.TransformBlock(buffer, 0, read, null, 0);
                remaining -= read;
            }
            // 块尾 CRLF
            var crlf = await ReadLineAsync(stream, ct).ConfigureAwait(false);
            if (crlf is { Length: > 0 })
            {
                throw new IOException("chunk 尾部格式错误");
            }
        }

        sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        return Convert.ToHexString(sha.Hash!).ToLowerInvariant();
    }

    /// <summary>按行读取（遇 \r\n 结束，返回不含 CRLF 的内容；流结束返回 null）。</summary>
    private static async Task<string?> ReadLineAsync(Stream stream, CancellationToken ct)
    {
        var bytes = new List<byte>(64);
        var one = new byte[1];
        while (true)
        {
            var n = await stream.ReadAsync(one, ct).ConfigureAwait(false);
            if (n <= 0)
            {
                return bytes.Count == 0 ? null : Encoding.ASCII.GetString(bytes.ToArray());
            }
            if (one[0] == (byte)'\n')
            {
                // 去掉可能的 \r
                if (bytes.Count > 0 && bytes[^1] == (byte)'\r')
                {
                    bytes.RemoveAt(bytes.Count - 1);
                }
                return Encoding.ASCII.GetString(bytes.ToArray());
            }
            bytes.Add(one[0]);
            if (bytes.Count > 8192)
            {
                throw new IOException("行过长");
            }
        }
    }

    private string BuildUniquePath(string fileName)
    {
        // fileName 可能含子目录（发送文件夹时）；先建目录，再处理重名
        var full = Path.Combine(_saveDirectory, fileName.Replace('/', Path.DirectorySeparatorChar));
        var dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
        var path = full;
        if (!File.Exists(path))
        {
            return path;
        }
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        for (var i = 1; i < 1000; i++)
        {
            var candidate = Path.Combine(_saveDirectory, $"{stem} ({i}){ext}");
            if (!File.Exists(candidate))
            {
                return candidate;
            }
        }
        return Path.Combine(_saveDirectory, $"{Guid.NewGuid():N}{ext}");
    }

    /// <summary>
    /// 相对路径净化：允许子目录（发送文件夹时对端会带 "dir/sub/file.txt"），
    /// 但逐段清洗并拒绝 ".."，防止目录穿越（2026-12-13）。
    /// </summary>
    private static string SanitizeRelativePath(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "unnamed";
        }
        var segments = name!.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        var safeSegments = new List<string>();
        foreach (var segment in segments)
        {
            var trimmed = segment.Trim();
            if (trimmed.Length == 0 || trimmed == "." || trimmed == "..")
            {
                continue; // 丢弃穿越段
            }
            var safe = trimmed;
            foreach (var invalid in Path.GetInvalidFileNameChars())
            {
                safe = safe.Replace(invalid, '_');
            }
            safeSegments.Add(safe);
        }
        return safeSegments.Count == 0 ? "unnamed" : string.Join('/', safeSegments);
    }

    private void PruneExpiredSessions()
    {
        var now = Environment.TickCount64;
        var expired = _sessions
            .Where(kv => now - kv.Value.CreatedTicks > SessionLifetime.TotalMilliseconds)
            .Select(kv => kv.Key)
            .ToList();
        foreach (var id in expired)
        {
            _sessions.Remove(id);
        }
    }

    private static async Task<byte[]> ReadBodyAsync(Stream stream, long contentLength, int maxBytes, CancellationToken ct)
    {
        if (contentLength <= 0)
        {
            return Array.Empty<byte>();
        }
        if (contentLength > maxBytes)
        {
            throw new InvalidDataException($"请求体过大：{contentLength} > {maxBytes}");
        }
        var buffer = new byte[contentLength];
        var offset = 0;
        while (offset < contentLength)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset, (int)contentLength - offset), ct)
                .ConfigureAwait(false);
            if (read <= 0)
            {
                throw new IOException("连接提前关闭");
            }
            offset += read;
        }
        return buffer;
    }

    private static Task WriteJsonAsync<T>(Stream stream, int status, T payload, CancellationToken ct)
        => WriteAsync(stream, status, "application/json; charset=utf-8",
            Encoding.UTF8.GetBytes(LocalSendProtocol.ToJson(payload)), ct);

    private static Task WriteEmptyAsync(Stream stream, int status, CancellationToken ct)
        => WriteAsync(stream, status, null, Array.Empty<byte>(), ct);

    private static async Task WriteAsync(Stream stream, int status, string? contentType, byte[] body,
        CancellationToken ct)
    {
        var head = new StringBuilder();
        head.Append("HTTP/1.1 ").Append(status).Append(' ').Append(ReasonPhrase(status)).Append("\r\n");
        if (contentType is not null)
        {
            head.Append("Content-Type: ").Append(contentType).Append("\r\n");
        }
        head.Append("Content-Length: ").Append(body.Length).Append("\r\n");
        head.Append("Connection: close\r\n\r\n");
        var headBytes = Encoding.ASCII.GetBytes(head.ToString());
        await stream.WriteAsync(headBytes, ct).ConfigureAwait(false);
        if (body.Length > 0)
        {
            await stream.WriteAsync(body, ct).ConfigureAwait(false);
        }
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static string ReasonPhrase(int status) => status switch
    {
        200 => "OK",
        204 => "No Content",
        400 => "Bad Request",
        401 => "Unauthorized",
        403 => "Forbidden",
        404 => "Not Found",
        422 => "Unprocessable Entity",
        500 => "Internal Server Error",
        _ => "Status",
    };

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // 清理失败不影响主流程
        }
    }

    private sealed class RequestHead
    {
        public string Method { get; set; } = string.Empty;
        public string Target { get; set; } = string.Empty;
        public string Path { get; set; } = string.Empty;
        public Dictionary<string, string> Query { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> Headers { get; } = new(StringComparer.OrdinalIgnoreCase);

        public long ContentLength =>
            Headers.TryGetValue("Content-Length", out var raw) && long.TryParse(raw, out var value) ? value : 0;
    }

    private sealed class UploadSession
    {
        public string SessionId { get; init; } = string.Empty;
        public string PeerAlias { get; init; } = string.Empty;
        public long CreatedTicks { get; init; }
        public Dictionary<string, PendingFile> Files { get; init; } = new(StringComparer.Ordinal);
    }

    private sealed class PendingFile
    {
        public string FileId { get; init; } = string.Empty;
        public string FileName { get; init; } = "unnamed";
        public long Size { get; init; }
        public string? Sha256 { get; init; }
        public string Token { get; init; } = string.Empty;
    }
}
