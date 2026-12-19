using System.Drawing;

namespace PengchuanTray.ScreenAnnotation.Domain;

/// <summary>
/// 批注五色（UI 规范 v1 §③ / §⑨，数字键 1–5 依次选择）及颜色转换。
/// 纯值对象，不依赖 WinForms / Win32。
/// </summary>
internal static class AnnotationPalette
{
    public const string Red = "#E53935";
    public const string Blue = "#1E88E5";
    public const string Purple = "#8E24AA";
    public const string Green = "#43A047";
    public const string Yellow = "#FDD835";

    /// <summary>按数字键 1–5 的顺序排列的默认色板。</summary>
    public static readonly string[] All = { Red, Blue, Purple, Green, Yellow };

    /// <summary>把 #RRGGBB 十六进制色转成 GDI+ 颜色；非法值兜底为红色。</summary>
    public static Color ToColor(string? hex)
    {
        if (hex is { Length: 7 } && hex[0] == '#')
        {
            try
            {
                return Color.FromArgb(
                    Convert.ToInt32(hex.Substring(1, 2), 16),
                    Convert.ToInt32(hex.Substring(3, 2), 16),
                    Convert.ToInt32(hex.Substring(5, 2), 16));
            }
            catch
            {
                // 非法色值按红色兜底
            }
        }
        return hex == Red ? Color.FromArgb(229, 57, 53) : ToColor(Red);
    }

    /// <summary>GDI+ 颜色转回 #RRGGBB 存储格式。</summary>
    public static string FromColor(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";
}
