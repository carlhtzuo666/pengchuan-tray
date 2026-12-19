using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace PengchuanTray.ScreenAnnotation.Application;

/// <summary>
/// 长截图拼接（P1 基础版）：在相邻两帧之间寻找最佳纵向重叠偏移，只把新滚出来的
/// 底部若干行接到画布上。找不到可信重叠或页面变化太大时返回明确错误，不做模糊拼接。
/// 只看灰度行采样（64 列），对文字/图片滚动都稳定，且与 DPI 无关（帧都是物理像素）。
/// </summary>
internal sealed class LongScreenshotStitcher : IDisposable
{
    /// <summary>最小可拼接滚动量（物理像素）。</summary>
    public const int MinScrollPx = 8;

    /// <summary>画布高度上限，超过后提示分段截图。</summary>
    public const int MaxHeightPx = 20000;

    private const int SampleColumns = 64;
    private const int MinOverlapRows = 24;
    private const double MaxMatchError = 9.0;
    private const double MinMatchMargin = 3.0;

    private Bitmap? _stitched;
    private byte[,]? _lastSignature;
    // 单帧原始尺寸（画布会随拼接增高，不能拿画布高度当帧高来比较）
    private int _frameWidth;
    private int _frameHeight;

    public int Width => _stitched?.Width ?? 0;

    public int Height => _stitched?.Height ?? 0;

    /// <summary>已接入的帧数。</summary>
    public int FrameCount { get; private set; }

    /// <summary>
    /// 追加一帧：首帧作为画布底图；之后找偏移并只追加新行。
    /// 返回新追加的行数；失败返回 -1 并通过 error 给出原因（调用方原样提示用户）。
    /// </summary>
    public int Append(Bitmap frame, out string error)
    {
        error = string.Empty;
        if (frame.Width <= 0 || frame.Height <= 0)
        {
            error = "截取区域无效";
            return -1;
        }
        var sig = BuildSignature(frame);
        if (_stitched is null)
        {
            _stitched = Clone(frame);
            _frameWidth = frame.Width;
            _frameHeight = frame.Height;
            _lastSignature = sig;
            FrameCount = 1;
            return frame.Height;
        }
        if (frame.Width != _frameWidth || frame.Height != _frameHeight)
        {
            error = "截取区域尺寸发生变化，无法拼接";
            return -1;
        }
        var offset = FindScrollOffset(_lastSignature!, sig, frame.Height, out var reason);
        if (offset < 0)
        {
            error = reason;
            return -1;
        }
        if (offset == 0)
        {
            // 画面未滚动：不是错误，交给调用方保持等待状态
            return 0;
        }
        if (offset < MinScrollPx)
        {
            error = "未检测到可拼接的新内容";
            return -1;
        }
        if (_stitched.Height + offset > MaxHeightPx)
        {
            error = $"已达最大高度上限（{MaxHeightPx} px），请分段截图";
            return -1;
        }
        var target = new Bitmap(_stitched.Width, _stitched.Height + offset, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(target))
        {
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.NearestNeighbor;
            g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;
            g.DrawImageUnscaled(_stitched, 0, 0);
            g.DrawImage(frame, new Rectangle(0, _stitched.Height, frame.Width, offset), 0, frame.Height - offset, frame.Width, offset, GraphicsUnit.Pixel);
        }
        _stitched.Dispose();
        _stitched = target;
        _lastSignature = sig;
        FrameCount++;
        return offset;
    }

    /// <summary>取当前画布副本（调用方负责释放）；没有帧时返回 null。</summary>
    public Bitmap? Snapshot() => _stitched is null ? null : Clone(_stitched);

    public void Dispose()
    {
        _stitched?.Dispose();
        _stitched = null;
        _lastSignature = null;
    }

    /// <summary>
    /// 计算偏移 d（上一帧第 d 行对齐下一帧第 0 行）：0 &lt; d &lt; H - 最小重叠。
    /// 置信度不足（均值误差大或存在相近的次优解）时返回 -1 并给出可读原因。
    /// </summary>
    private static int FindScrollOffset(byte[,] prev, byte[,] next, int height, out string error)
    {
        error = string.Empty;
        var maxOffset = height - Math.Max(MinOverlapRows, height / 3);
        if (maxOffset < MinScrollPx)
        {
            error = "截图区域高度太小，无法拼接";
            return -1;
        }
        // 先判「完全没动」：画面与上一帧一致（误差接近 0）时返回 0
        var rowStep0 = Math.Max(1, height / SampleColumns);
        double sum0 = 0;
        var count0 = 0;
        for (var y = 0; y < height; y += rowStep0)
        {
            for (var c = 0; c < SampleColumns; c++)
            {
                sum0 += Math.Abs(prev[y, c] - next[y, c]);
                count0++;
            }
        }
        if (sum0 / Math.Max(1, count0) < 2.5)
        {
            return 0;
        }
        // 行采样步长：让比较覆盖约 64 个采样行，兼顾速度与精度
        var rowStep = Math.Max(1, (height - maxOffset) / SampleColumns);
        double best = double.MaxValue;
        double second = double.MaxValue;
        var bestD = -1;
        for (var d = MinScrollPx; d <= maxOffset; d++)
        {
            double sum = 0;
            var count = 0;
            for (var y = 0; y < height - d; y += rowStep)
            {
                for (var c = 0; c < SampleColumns; c++)
                {
                    sum += Math.Abs(prev[y + d, c] - next[y, c]);
                    count++;
                }
            }
            var avg = sum / Math.Max(1, count);
            if (avg < best)
            {
                second = best;
                best = avg;
                bestD = d;
            }
            else if (avg < second)
            {
                second = avg;
            }
        }
        if (bestD < 0)
        {
            error = "未找到可拼接的重叠区域";
            return -1;
        }
        if (best > MaxMatchError)
        {
            error = "页面滚动太快或内容变化太大，请慢一点滚动后重试。";
            return -1;
        }
        if (second - best < MinMatchMargin)
        {
            error = "画面内容重复或变化不足，无法确认滚动位置，请慢一点滚动后重试。";
            return -1;
        }
        // 重叠区必须有信息量：整块纯色（空白页）时匹配没有意义
        if (IsFlat(next, height - bestD))
        {
            error = "重叠区域没有足够内容，无法确认滚动位置，请慢一点滚动后重试。";
            return -1;
        }
        return bestD;
    }

    private static bool IsFlat(byte[,] sig, int rows)
    {
        double sum = 0, sumSq = 0;
        var n = 0;
        for (var y = 0; y < rows; y += 2)
        {
            for (var c = 0; c < SampleColumns; c++)
            {
                double v = sig[y, c];
                sum += v;
                sumSq += v * v;
                n++;
            }
        }
        if (n == 0)
        {
            return true;
        }
        var mean = sum / n;
        var variance = sumSq / n - mean * mean;
        return variance < 4.0;
    }

    /// <summary>把位图转成「行 × 64 列」的灰度签名（32bpp 直接读字节，避免逐像素 GetPixel）。</summary>
    private static byte[,] BuildSignature(Bitmap bmp)
    {
        var w = bmp.Width;
        var h = bmp.Height;
        var sig = new byte[h, SampleColumns];
        var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var stride = data.Stride;
            var bytes = new byte[stride * h];
            Marshal.Copy(data.Scan0, bytes, 0, bytes.Length);
            var colStep = Math.Max(1, w / SampleColumns);
            for (var y = 0; y < h; y++)
            {
                var rowBase = y * stride;
                for (var c = 0; c < SampleColumns; c++)
                {
                    var x = Math.Min(w - 1, c * colStep + colStep / 2);
                    var i = rowBase + x * 4;
                    // BGR → 灰度（整数近似，够用且快）
                    sig[y, c] = (byte)((bytes[i] * 29 + bytes[i + 1] * 150 + bytes[i + 2] * 77) >> 8);
                }
            }
        }
        finally
        {
            bmp.UnlockBits(data);
        }
        return sig;
    }

    private static Bitmap Clone(Bitmap src)
    {
        var copy = new Bitmap(src.Width, src.Height, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(copy);
        g.DrawImageUnscaled(src, 0, 0);
        return copy;
    }
}
