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

    /// <summary>协议里的 fingerprint：证书 DER 的 SHA-256（小写十六进制）。</summary>
    public string Fingerprint { get; }

    private X509Certificate2 LoadOrCreate()
    {
        // 复用旧证书：换证书会让对端把我们当成新设备，历史配对记录全部失效
        if (File.Exists(_pfxPath))
        {
            try
            {
                var loaded = LoadPersisted(_pfxPath);
                if (loaded.HasPrivateKey && loaded.NotAfter > DateTime.Now.AddDays(30))
                {
                    _log($"LocalSend 证书已复用：有效期至 {loaded.NotAfter:yyyy-MM-dd}");
                    return loaded;
                }
                _log("LocalSend 证书将过期，重新生成");
            }
            catch (Exception ex)
            {
                _log($"LocalSend 旧证书读取失败，重新生成：{ex.GetType().Name}");
            }
        }

        // CN 只用于人眼识别，协议不校验它
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest(
            "CN=PengchuanTray LocalSend", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

        // 仅用于 TLS 服务端：需要 Server Authentication EKU
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new("1.3.6.1.5.5.7.3.1") }, critical: false));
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

    private static string ComputeFingerprint(X509Certificate2 cert)
        => Convert.ToHexString(SHA256.HashData(cert.RawData)).ToLowerInvariant();
}
