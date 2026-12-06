using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace PengchuanTray;

/// <summary>
/// 云端取件客户端（2026-12-05 跨网根治）。
///
/// 背景：手机与电脑频繁切换不同的 Wi-Fi / 热点，局域网直连（回连手机 8080）必然失效，
/// 而文字走公网中继所以一直没事——只有文件投递会「点了没反应」。
///
/// 方案：手机选完文件先上传云端并创建一个**分享记录**，帧里带 shareId；
/// 本类用 shareResolve 匿名换取临时直链（该动作不需要登录，服务端按设备限频防枚举），
/// 因此托盘无需实现账号登录即可跨网取文件——只要中继那条公网通道通，文件就一定能到。
/// </summary>
public sealed class CloudPickupClient
{
    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(20)
    };

    private readonly string _apiUrl;

    /// <summary>云端取件依赖云函数基址（与 QrOfferClient 同一注入来源 AppSettings.ApiBaseUrl）</summary>
    public CloudPickupClient(string apiBaseUrl)
    {
        _apiUrl = apiBaseUrl;
    }

    /// <summary>
    /// 凭 shareId 换取临时下载直链。失败返回 null（调用方据此提示「云端取件不可用」）。
    /// </summary>
    public async Task<CloudPickedFile?> ResolveAsync(string shareId, CancellationToken ct = default)
    {
        var outcome = await ResolveDetailedAsync(shareId, ct);
        return outcome.File;
    }

    /// <summary>
    /// 带错误分类的解析（2026-12-06 延迟优化配套）。
    ///
    /// 为什么需要分类：方案③ 让手机「先发帧、后建分享」，托盘收到帧时分享记录可能还不存在
    /// （服务端返回 SHARE_NOT_FOUND / FILE_NOT_FOUND）。这类错误是**暂时性**的，
    /// 应短间隔重试；而「分享已过期/已撤销」是**终态**，重试没有意义。
    /// </summary>
    public async Task<CloudResolveOutcome> ResolveDetailedAsync(string shareId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(shareId))
        {
            return CloudResolveOutcome.Failed(string.Empty);
        }
        try
        {
            var payload = JsonSerializer.Serialize(new { action = "shareResolve", shareId });
            using var content = new StringContent(payload, System.Text.Encoding.UTF8, "application/json");
            using var response = await Http.PostAsync(_apiUrl, content, ct);
            var data = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: ct);
            if (data.ValueKind != JsonValueKind.Object)
            {
                return CloudResolveOutcome.Failed(string.Empty);
            }
            var ok = data.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True;
            if (!ok)
            {
                var code = data.TryGetProperty("code", out var codeEl) && codeEl.ValueKind == JsonValueKind.String
                    ? codeEl.GetString() ?? string.Empty
                    : string.Empty;
                // 分享/文件尚未就绪：可重试；其它（过期、撤销、非法）不可重试
                var retryable = code is "SHARE_NOT_FOUND" or "FILE_NOT_FOUND";
                return new CloudResolveOutcome(null, code, retryable);
            }
            if (!data.TryGetProperty("url", out var urlEl) || urlEl.ValueKind != JsonValueKind.String)
            {
                return CloudResolveOutcome.Failed(string.Empty);
            }
            var url = urlEl.GetString();
            if (string.IsNullOrWhiteSpace(url))
            {
                return CloudResolveOutcome.Failed(string.Empty);
            }
            var name = data.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String
                ? nameEl.GetString() ?? string.Empty
                : string.Empty;
            var size = data.TryGetProperty("size", out var sizeEl) && sizeEl.ValueKind == JsonValueKind.Number
                ? sizeEl.GetInt64()
                : 0L;
            return new CloudResolveOutcome(new CloudPickedFile(url!, name, size), string.Empty, false);
        }
        catch
        {
            // 网络抖动/超时都按「本轮不可用」处理，绝不抛给 UI 线程
            return CloudResolveOutcome.Failed(string.Empty);
        }
    }

    /// <summary>
    /// 下载到指定目录，返回本地路径。文件名取自服务端返回的 name，重名自动加序号。
    /// </summary>
    public async Task<string?> DownloadAsync(CloudPickedFile file, string directory, CancellationToken ct = default)
    {
        try
        {
            Directory.CreateDirectory(directory);
            var name = SanitizeName(file.Name);
            var path = UniquePath(directory, name);
            using var response = await Http.GetAsync(file.Url, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }
            await using var input = await response.Content.ReadAsStreamAsync(ct);
            await using var output = File.Create(path);
            await input.CopyToAsync(output, ct);
            return path;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>去掉路径分隔符等非法字符：服务端文件名不可信，绝不直接拼进本地路径</summary>
    private static string SanitizeName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "cloud-file";
        }
        var invalid = Path.GetInvalidFileNameChars();
        var builder = new System.Text.StringBuilder(name.Length);
        foreach (var ch in name)
        {
            builder.Append(Array.IndexOf(invalid, ch) >= 0 ? '_' : ch);
        }
        var result = builder.ToString().Trim();
        return result.Length == 0 ? "cloud-file" : result;
    }

    private static string UniquePath(string directory, string name)
    {
        var path = Path.Combine(directory, name);
        if (!File.Exists(path))
        {
            return path;
        }
        var stem = Path.GetFileNameWithoutExtension(name);
        var ext = Path.GetExtension(name);
        for (var i = 2; i < 1000; i++)
        {
            var candidate = Path.Combine(directory, $"{stem} ({i}){ext}");
            if (!File.Exists(candidate))
            {
                return candidate;
            }
        }
        return Path.Combine(directory, $"{stem}-{Guid.NewGuid():N}{ext}");
    }
}

/// <summary>云端取件结果：临时直链 + 服务端给的文件名与大小</summary>
public sealed record CloudPickedFile(string Url, string Name, long Size);

/// <summary>
/// 解析结果（含错误分类）。Retryable=true 表示「分享/文件还没准备好」，
/// 调用方应短间隔重试；其余失败属于终态，重试无意义。
/// </summary>
public sealed record CloudResolveOutcome(CloudPickedFile? File, string Code, bool Retryable)
{
    public static CloudResolveOutcome Failed(string code) => new(null, code, false);
}
