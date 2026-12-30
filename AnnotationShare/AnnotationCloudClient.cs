using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PengchuanTray.AnnotationShare;

/// <summary>云端上传结果：成功带分享页路径/完整链接/过期时间；失败带稳定错误码与中文原因。</summary>
internal sealed record AnnotationCloudUploadResult(
    bool Success,
    string ShareId,
    string Path,
    string Link,
    long ExpireAt,
    string ErrorCode,
    string ErrorMessage)
{
    public static AnnotationCloudUploadResult Fail(string code, string message) =>
        new(false, string.Empty, string.Empty, string.Empty, 0, code, message);
}

/// <summary>
/// 批注素材云端上传客户端（R6 屏幕批注二期批次1，2026-12-29）。
///
/// 只调用新增的 share-annotation 云函数（annotationUploadInit / annotationUploadComplete）：
///   init 拿单对象短时 PUT 预签名 → PUT 传 zip → complete 校验后生成 share_links 记录，
///   返回 /s/share.html?s=... 路径；手机/浏览器用现有分享页（share-api shareResolve）下载，
///   过期后由现有 share-cleanup 清理。不触碰 share-api / share-web / share-cleanup。
/// </summary>
internal sealed class AnnotationCloudClient
{
    private const string PublicSiteBase = "https://share.ailinkfree.com";
    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromMinutes(3)
    };

    private readonly string _endpoint;
    private readonly string _deviceId;

    public AnnotationCloudClient(string apiBaseUrl)
    {
        _endpoint = ResolveAnnotationEndpoint(apiBaseUrl);
        _deviceId = BuildDeviceId();
    }

    public bool IsConfigured => _endpoint.Length > 0;

    public string Endpoint => _endpoint;

    /// <summary>
    /// 托盘设置里的 ApiBaseUrl 是 share-api 地址（…/share）；share-annotation 与它同网关同级，
    /// 固定映射为 …/share-annotation（不改设置键，不写死环境地址）。
    /// </summary>
    internal static string ResolveAnnotationEndpoint(string apiBaseUrl)
    {
        var trimmed = (apiBaseUrl ?? string.Empty).Trim().TrimEnd('/');
        if (trimmed.Length == 0)
        {
            return string.Empty;
        }
        if (trimmed.EndsWith("/share", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed.Substring(0, trimmed.Length - "/share".Length) + "/share-annotation";
        }
        return trimmed + "/share-annotation";
    }

    /// <summary>匿名限流用设备标识：按机器名+用户名哈希生成，满足 ^[A-Za-z0-9_-]{8,64}$，不落原始主机信息。</summary>
    internal static string BuildDeviceId()
    {
        var raw = $"{Environment.MachineName}|{Environment.UserName}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        var hex = Convert.ToHexString(hash).ToLowerInvariant();
        return "tray-" + hex.Substring(0, 32);
    }

    /// <summary>上传一个本地 zip：init → PUT 预签名地址 → complete，成功返回分享链接与过期时间。</summary>
    public async Task<AnnotationCloudUploadResult> UploadAsync(string filePath, CancellationToken ct = default)
    {
        if (!IsConfigured)
        {
            return AnnotationCloudUploadResult.Fail("NOT_CONFIGURED", "未配置云端地址");
        }
        FileInfo info;
        try
        {
            info = new FileInfo(filePath);
            if (!info.Exists)
            {
                return AnnotationCloudUploadResult.Fail("FILE_NOT_FOUND", "素材包不存在");
            }
        }
        catch (Exception ex)
        {
            return AnnotationCloudUploadResult.Fail("FILE_ERROR", ex.Message);
        }

        try
        {
            var (initHttpOk, initJson) = await PostAsync(
                new { action = "annotationUploadInit", name = info.Name, size = info.Length, deviceId = _deviceId },
                ct).ConfigureAwait(false);
            if (!IsOk(initHttpOk, initJson))
            {
                return ToFailure(initJson, "上传初始化失败");
            }
            var uploadId = Str(initJson, "uploadId");
            var uploadUrl = Str(initJson, "uploadUrl");
            if (uploadId.Length == 0 || uploadUrl.Length == 0)
            {
                return AnnotationCloudUploadResult.Fail("BAD_RESPONSE", "服务端返回缺少上传信息");
            }

            // 直接 PUT 到 COS 预签名地址：不额外带长期密钥；Content-Length 用文件真实大小
            await using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true))
            using (var fileContent = new StreamContent(fs))
            {
                fileContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                fileContent.Headers.ContentLength = info.Length;
                using var putResp = await Http.PutAsync(uploadUrl, fileContent, ct).ConfigureAwait(false);
                if (!putResp.IsSuccessStatusCode)
                {
                    return AnnotationCloudUploadResult.Fail(
                        "UPLOAD_FAILED",
                        $"文件上传失败（HTTP {(int)putResp.StatusCode}）");
                }
            }

            var (doneHttpOk, doneJson) = await PostAsync(
                new { action = "annotationUploadComplete", uploadId, deviceId = _deviceId },
                ct).ConfigureAwait(false);
            if (!IsOk(doneHttpOk, doneJson))
            {
                return ToFailure(doneJson, "上传确认失败");
            }
            var shareId = Str(doneJson, "shareId");
            var path = Str(doneJson, "path");
            var expireAt = Long(doneJson, "expireAt");
            if (shareId.Length == 0 || path.Length == 0)
            {
                return AnnotationCloudUploadResult.Fail("BAD_RESPONSE", "服务端返回缺少分享信息");
            }
            var link = PublicSiteBase + (path.StartsWith('/') ? path : "/" + path);
            return new AnnotationCloudUploadResult(true, shareId, path, link, expireAt, string.Empty, string.Empty);
        }
        catch (TaskCanceledException)
        {
            return AnnotationCloudUploadResult.Fail("TIMEOUT", "上传超时，请检查网络后重试");
        }
        catch (HttpRequestException ex)
        {
            return AnnotationCloudUploadResult.Fail("NETWORK", $"无法连接云端：{ex.Message}");
        }
        catch (JsonException)
        {
            return AnnotationCloudUploadResult.Fail("BAD_RESPONSE", "服务端返回格式异常");
        }
        catch (Exception ex)
        {
            return AnnotationCloudUploadResult.Fail("ERROR", ex.Message);
        }
    }

    private async Task<(bool HttpOk, JsonElement Json)> PostAsync(object payload, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(payload);
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var request = new HttpRequestMessage(HttpMethod.Post, _endpoint) { Content = content };
        request.Headers.TryAddWithoutValidation("X-Device-Id", _deviceId);
        using var response = await Http.SendAsync(request, ct).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        JsonElement body = default;
        try
        {
            using var doc = JsonDocument.Parse(text);
            body = doc.RootElement.Clone();
        }
        catch
        {
            // 非 JSON 响应按失败处理（保留 HTTP 状态码给上层判断）
        }
        return (response.IsSuccessStatusCode, body);
    }

    private static bool IsOk(bool httpOk, JsonElement json)
    {
        return httpOk && json.ValueKind == JsonValueKind.Object
            && json.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True;
    }

    private static AnnotationCloudUploadResult ToFailure(JsonElement json, string fallbackMessage)
    {
        var code = Str(json, "code");
        var message = Str(json, "message");
        return AnnotationCloudUploadResult.Fail(
            code.Length > 0 ? code : "REQUEST_FAILED",
            message.Length > 0 ? message : fallbackMessage);
    }

    private static string Str(JsonElement json, string name)
    {
        if (json.ValueKind != JsonValueKind.Object)
        {
            return string.Empty;
        }
        return json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;
    }

    private static long Long(JsonElement json, string name)
    {
        if (json.ValueKind != JsonValueKind.Object || !json.TryGetProperty(name, out var value))
        {
            return 0;
        }
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var n))
        {
            return n;
        }
        return 0;
    }
}
