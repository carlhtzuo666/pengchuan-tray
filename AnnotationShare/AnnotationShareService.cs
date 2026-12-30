using PengchuanTray.ScreenAnnotation.Domain;
using PengchuanTray.ScreenAnnotation.Infrastructure;

namespace PengchuanTray.AnnotationShare;

/// <summary>
/// 批注素材外发服务（R6 屏幕批注二期批次1，2026-12-29）：独立模块，不写进 ScreenAnnotation 核心。
///
/// 口径：整包 zip（说明.md + 原图 + 各标记裁剪图，复用 AnnotationExport.MakeZip）。
///   · 发到手机：复用现有 PC→手机局域网通道（PhoneClient.UploadAsync → 手机 /dav 分片上传）；
///   · 上传到云端：调新增 share-annotation 云函数（AnnotationCloudClient），返回现有 /s/share.html 分享链接；
/// 任何失败都只提示与记日志，不改动素材原目录。
/// </summary>
internal sealed class AnnotationShareService
{
    private readonly AnnotationStore _store;
    private readonly Func<DiscoveredPhone?> _resolvePhone;
    private readonly Func<Task> _probePhone;
    private readonly PhoneClient _phone;
    private readonly AnnotationCloudClient _cloud;
    private readonly Action<string> _log;
    private readonly Action<string, string> _notify;
    private int _busy;

    public AnnotationShareService(
        AnnotationStore store,
        Func<DiscoveredPhone?> resolvePhone,
        Func<Task> probePhone,
        PhoneClient phone,
        string apiBaseUrl,
        Action<string> log,
        Action<string, string> notify)
    {
        _store = store;
        _resolvePhone = resolvePhone;
        _probePhone = probePhone;
        _phone = phone;
        _cloud = new AnnotationCloudClient(apiBaseUrl);
        _log = log;
        _notify = notify;
    }

    public bool IsCloudConfigured => _cloud.IsConfigured;

    public string CloudEndpoint => _cloud.Endpoint;

    /// <summary>入口（UI 线程调用后立即返回）：整包 zip 经贴传局域网通道发到手机。</summary>
    public void SendToPhone(AnnotationDocument doc)
    {
        if (!TryEnter("发到手机"))
        {
            return;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                await SendToPhoneAsync(doc).ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Exchange(ref _busy, 0);
            }
        });
    }

    /// <summary>入口（UI 线程调用后立即返回）：整包 zip 上传到云端并生成分享链接。</summary>
    public void UploadToCloud(AnnotationDocument doc)
    {
        if (!TryEnter("上传到云端"))
        {
            return;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                await UploadToCloudAsync(doc).ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Exchange(ref _busy, 0);
            }
        });
    }

    internal async Task<bool> SendToPhoneAsync(AnnotationDocument doc)
    {
        var zipPath = MakeZipSafe(doc);
        if (zipPath is null)
        {
            _log($"批注素材: 发手机失败（打包失败） {doc.Id}");
            _notify("发送失败", "批注素材打包失败，素材未改动");
            return false;
        }
        try
        {
            var phone = _resolvePhone();
            if (phone is null)
            {
                try
                {
                    await _probePhone().ConfigureAwait(false);
                }
                catch
                {
                    // 探测失败交给下面的统一提示
                }
                phone = _resolvePhone();
            }
            if (phone is null)
            {
                _log($"批注素材: 发手机失败（未发现手机） {doc.Id}");
                _notify("发送失败", "未发现手机，请确认手机贴传已打开且与本机在同一 Wi-Fi");
                return false;
            }
            var zipName = Path.GetFileName(zipPath);
            _log($"批注素材: 开始通过贴传发到手机 {zipName} -> {phone.Display}（整包 zip，素材 {doc.Id}）");
            await _phone.UploadAsync(phone, zipPath).ConfigureAwait(false);
            var size = new FileInfo(zipPath).Length;
            _log($"批注素材: 已通过贴传发到手机 {zipName} 大小={size} 素材={doc.Id}");
            _notify("已发送到手机", $"「{zipName}」已发送（整包 zip，含说明与标记图），在手机贴传「接收文件」里查看");
            return true;
        }
        catch (Exception ex)
        {
            _log($"批注素材: 发手机失败 {ex.GetType().Name}: {ex.Message}（素材未改动）");
            _notify("发送失败", $"素材未发送成功：{ex.Message}；素材原文件未改动");
            return false;
        }
    }

    internal async Task<bool> UploadToCloudAsync(AnnotationDocument doc)
    {
        if (!_cloud.IsConfigured)
        {
            _log("批注素材: 上传云端失败（未配置云端地址）");
            _notify("上传失败", "未配置云端地址，请检查托盘设置");
            return false;
        }
        var zipPath = MakeZipSafe(doc);
        if (zipPath is null)
        {
            _log($"批注素材: 上传云端失败（打包失败） {doc.Id}");
            _notify("上传失败", "批注素材打包失败，素材未改动");
            return false;
        }
        var zipName = Path.GetFileName(zipPath);
        _log($"批注素材: 开始上传到云端 {zipName}（整包 zip，素材 {doc.Id}）");
        var result = await _cloud.UploadAsync(zipPath).ConfigureAwait(false);
        if (!result.Success)
        {
            _log($"批注素材: 上传云端失败 code={result.ErrorCode} msg={result.ErrorMessage}（素材未改动）");
            _notify("上传失败", $"上传到云端失败：{result.ErrorMessage}；素材原文件未改动");
            return false;
        }
        var expireText = FormatExpire(result.ExpireAt);
        _log($"批注素材: 已上传到云端 shareId={result.ShareId} 有效期至={expireText} 素材={doc.Id}");
        _notify("已上传到云端", $"链接有效至 {expireText}：{result.Link}");
        return true;
    }

    private bool TryEnter(string action)
    {
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
        {
            _log($"批注素材: {action}被忽略（上一次发送尚未结束）");
            _notify("批注素材", "上一次发送尚未结束，请稍候");
            return false;
        }
        return true;
    }

    private string? MakeZipSafe(AnnotationDocument doc)
    {
        try
        {
            return AnnotationExport.MakeZip(_store, doc);
        }
        catch (Exception ex)
        {
            _log($"批注素材: 打包失败 {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    private static string FormatExpire(long unixMillis)
    {
        if (unixMillis <= 0)
        {
            return "约 1 小时内";
        }
        try
        {
            return DateTimeOffset.FromUnixTimeMilliseconds(unixMillis).ToLocalTime().ToString("yyyy-MM-dd HH:mm");
        }
        catch
        {
            return "约 1 小时内";
        }
    }
}
