using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace PengchuanTray.LocalSend;

/// <summary>
/// LocalSend 用的自签名 HTTPS 证书（2026-12-12）。
///
/// 为什么必须自己生成：
///   LocalSend 协议默认走 HTTPS，但用的是**自签名证书**，靠 fingerprint 识别对端
///   （fingerprint = 证书 DER 的 SHA-256）。也就是说证书不需要被系统信任，
///   只要**每次启动保持同一张**，对端才会把它认成"同一台设备"。
///
/// 为什么不用 HttpListener：
///   .NET 的 HttpListener 做 HTTPS 需要 netsh 预绑定证书 + 管理员权限；
///   托盘是 asInvoker 运行，无法要求管理员。因此服务端用 TcpListener + SslStream 自己握手，
///   只要进程有证书私钥即可，**不需要管理员、不需要改系统配置**。
/// </summary>
internal sealed class LocalSendCertificate
{
    private readonly string _pfxPath;
    private readonly Action<string> _log;

    public LocalSendCertificate(string storageDirectory, Action<string> log)
    {
        _pfxPath = Path.Combine(storageDirectory, "localsend-cert.pfx");
        _log = log;
        Certificate = LoadOrCreate();
        Fingerprint = ComputeFingerprint(Certificate);
    }

    /// <summary>用于 SslStream 服务端握手的证书（含私钥）。</summary>
    public X509Certificate2 Certificate { get; }

    /// <summary>协议里的 fingerprint：证书 DER 的 SHA-256（大写十六进制，与官方一致）。</summary>
    public string Fingerprint { get; }

    private X509Certificate2 LoadOrCreate()
    {
        // 复用旧证书：换证书会让对端把我们当成新设备，历史配对记录全部失效
        if (File.Exists(_pfxPath))
        {
            try
            {
                var loaded = LoadPersisted(_pfxPath);
                if (loaded.HasPrivateKey && loaded.NotAfter > DateTime.Now.AddDays(30) && IsSuitable(loaded))
                {
                    _log($"LocalSend 证书已复用：有效期至 {loaded.NotAfter:yyyy-MM-dd}");
                    return loaded;
                }
                // 旧格式证书（CN 不对 / 缺 clientAuth EKU）对官方 LocalSend 不可用，
                // 必须重新生成——否则发给官方的连接依然会被按「无证书」拒绝。
                _log("LocalSend 旧证书不符合当前要求（CN 或 EKU），重新生成");
                try { File.Delete(_pfxPath); } catch { /* 下面会覆盖 */ }
            }
            catch (Exception ex)
            {
                _log($"LocalSend 旧证书读取失败，重新生成：{ex.GetType().Name}");
            }
        }

        // CN 必须是 "CN=LocalSend User"（2026-12-13 实测根因）：
        //   官方 LocalSend 1.19+ 强制 mTLS，rustls 服务端的 CertificateRequest 里
        //   带的 CA 提示就是它自己的 DN（CN=LocalSend User）；Windows schannel 只会把
        //   「签发者能匹配提示」的证书作为客户端证书发出。用别的 CN 时 schannel 静默不发证书，
        //   官方按「无证书」拒绝 —— 表现为 TLS 握手成功但请求立刻被 RST，
        //   排查时极具误导性（客户端以为握手正常）。
        //   协议本身不校验 CN（身份只看证书指纹），这里对齐纯粹是为了过 schannel 的选择逻辑。
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest(
            "CN=LocalSend User", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

        // EKU 必须同时含 serverAuth 与 clientAuth：本证书既是本机 HTTPS 服务端证书，
        // 又要能作为客户端证书发给官方 LocalSend。只有 serverAuth 时，
        // schannel 会因「不具备客户端认证用途」而拒绝使用它。
        var eku = new OidCollection();
        eku.Add(new Oid("1.3.6.1.5.5.7.3.1")); // serverAuth
        eku.Add(new Oid("1.3.6.1.5.5.7.3.2")); // clientAuth
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(eku, critical: false));
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));

        using var generated = request.CreateSelfSigned(
            DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddYears(10));

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_pfxPath)!);
            // 局域网 TLS 用的自签名证书，不含任何用户数据，明文保存可接受；
            // 若将来用于对外服务必须改为受保护存储。
            File.WriteAllBytes(_pfxPath, generated.Export(X509ContentType.Pfx, (string?)null));
            _log($"LocalSend 证书已生成：{_pfxPath}（有效至 {generated.NotAfter:yyyy-MM-dd}）");
            // 关键：CreateSelfSigned 得到的私钥是**临时密钥（ephemeral）**，
            // Windows Schannel 拒绝用临时密钥做服务端握手（报
            // "the platform does not support ephemeral keys"）。
            // 因此必须经 PFX 重新加载，让私钥落进密钥容器再交给 SslStream。
            return LoadPersisted(_pfxPath);
        }
        catch (Exception ex)
        {
            _log($"LocalSend 证书保存失败（本次握手会失败）：{ex.GetType().Name}: {ex.Message}");
            throw;
        }
    }

    /// <summary>从 PFX 加载证书并持久化私钥（PersistKeySet 才能被 Schannel 使用）。</summary>
    private static X509Certificate2 LoadPersisted(string pfxPath)
        => X509CertificateLoader.LoadPkcs12FromFile(
            pfxPath,
            (string?)null,
            X509KeyStorageFlags.Exportable
            | X509KeyStorageFlags.PersistKeySet
            | X509KeyStorageFlags.UserKeySet);

    /// <summary>
    /// 证书是否满足当前要求：CN=LocalSend User（过 schannel 的 CA 提示过滤）
    /// 且 EKU 含 clientAuth（能作为客户端证书发给官方 LocalSend）。
    /// </summary>
    private static bool IsSuitable(X509Certificate2 cert)
    {
        if (!string.Equals(cert.Subject, "CN=LocalSend User", StringComparison.Ordinal))
        {
            return false;
        }
        foreach (var ext in cert.Extensions)
        {
            if (ext is X509EnhancedKeyUsageExtension eku)
            {
                foreach (var oid in eku.EnhancedKeyUsages)
                {
                    if (oid.Value == "1.3.6.1.5.5.7.3.2") // clientAuth
                    {
                        return true;
                    }
                }
            }
        }
        return false;
    }

    /// <summary>
    /// 协议里的 fingerprint：证书 DER 的 SHA-256。
    /// 用**大写**十六进制——与官方实现一致（官方 fingerprint_from_cert_der 输出大写），
    /// 官方用大写计算后与我们 announce 里声明的值比对，格式对齐避免任何大小写歧义。
    /// </summary>
    private static string ComputeFingerprint(X509Certificate2 cert)
        => Convert.ToHexString(SHA256.HashData(cert.RawData));
}
