using System.Text.Json;
using System.Text.Json.Serialization;

namespace PengchuanTray.LocalSend;

/// <summary>
/// LocalSend 协议 v2.2 的数据契约（2026-12-12 接入）。
///
/// 为什么值得接：LocalSend 是 AirDrop 替代的事实标准（GitHub 10 万+ star），
/// 接入后 iPhone / Android / Mac / Linux 上装了 LocalSend 的用户都能直接把文件发给贴传电脑端，
/// 反之亦然 —— 等于把贴传从"自家生态"变成"开放生态的一个节点"。
///
/// 协议要点（按官方 spec v2.2，勿凭记忆改）：
///   · 发现：多播 UDP 53317 → 224.0.0.167，announce 里的 announce=true 才要求对方回应；
///   · 接收：POST /api/localsend/v2/prepare-upload 拿 sessionId + 每文件 token，
///           再 POST /api/localsend/v2/upload?sessionId&fileId&token 传二进制；
///   · 加密：HTTPS，fingerprint = 证书 DER 的 SHA-256（用于避免自己发现自己）。
/// </summary>
internal static class LocalSendProtocol
{
    /// <summary>协议版本（major.minor），与官方 spec 对齐。</summary>
    public const string Version = "2.0";

    /// <summary>默认多播地址。</summary>
    public const string MulticastAddress = "224.0.0.167";

    /// <summary>默认端口（UDP 发现与 TCP 传输共用）。</summary>
    public const int DefaultPort = 53317;

    /// <summary>本机向外界暴露的设备信息。</summary>
    public static DeviceInfo BuildInfo(string alias, string fingerprint, int port, bool download = false) => new()
    {
        Alias = alias,
        Version = Version,
        DeviceModel = "Windows",
        DeviceType = "desktop",
        Fingerprint = fingerprint,
        Port = port,
        Protocol = "https",
        Download = download,
        Announce = false,
    };

    /// <summary>序列化选项：协议字段是 camelCase。</summary>
    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true,
    };

    public static string ToJson<T>(T value) => JsonSerializer.Serialize(value, Json);

    public static T? FromJson<T>(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(json, Json);
        }
        catch
        {
            return default; // 对端字段不符时按"无法解析"处理，绝不抛给调用方
        }
    }
}

/// <summary>设备信息（announce / register / info 共用同一形状）。</summary>
internal sealed class DeviceInfo
{
    public string? Alias { get; set; }
    public string? Version { get; set; }
    public string? DeviceModel { get; set; }
    public string? DeviceType { get; set; }
    public string? Fingerprint { get; set; }
    public int? Port { get; set; }
    public string? Protocol { get; set; }
    public bool? Download { get; set; }
    public bool? Announce { get; set; }
}

/// <summary>prepare-upload 请求体。</summary>
internal sealed class PrepareUploadRequest
{
    public DeviceInfo? Info { get; set; }
    public Dictionary<string, FileMetadata>? Files { get; set; }
}

/// <summary>单个文件的元数据。</summary>
internal sealed class FileMetadata
{
    public string? Id { get; set; }
    public string? FileName { get; set; }
    public long Size { get; set; }
    public string? FileType { get; set; }
    public string? Sha256 { get; set; }
    public string? Preview { get; set; }
    public FileTimestamps? Metadata { get; set; }
}

internal sealed class FileTimestamps
{
    public string? Modified { get; set; }
    public string? Accessed { get; set; }
}

/// <summary>prepare-upload 响应体。</summary>
internal sealed class PrepareUploadResponse
{
    public string? SessionId { get; set; }
    public Dictionary<string, string>? Files { get; set; }
}
