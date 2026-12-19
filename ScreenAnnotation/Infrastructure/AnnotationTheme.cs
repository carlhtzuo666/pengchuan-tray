using System.Drawing;
using System.Drawing.Drawing2D;

namespace PengchuanTray.ScreenAnnotation.Infrastructure;

/// <summary>批注界面共用配色、字体名与圆角矩形绘制（UI 规范 v1 §⑨）。</summary>
internal static class AnnotationTheme
{
    /// <summary>面板/工具条深底 RGB(28,32,38)；92% 不透明度版本用于浮层。</summary>
    public static readonly Color PanelDark = Color.FromArgb(28, 32, 38);

    public static readonly Color PanelDark92 = Color.FromArgb(235, 28, 32, 38);

    public static readonly Color Green = Color.FromArgb(46, 204, 113);

    public static readonly Color Yellow = Color.FromArgb(241, 196, 15);

    public static readonly Color Red = Color.FromArgb(231, 76, 60);

    public static readonly Color White = Color.White;

    /// <summary>选区外遮罩：黑色 47% 不透明。</summary>
    public static readonly Color DimOverlay = Color.FromArgb(120, 0, 0, 0);

    /// <summary>十字参考线：白色 50%。</summary>
    public static readonly Color Crosshair = Color.FromArgb(128, 255, 255, 255);

    public const string FontUi = "Microsoft YaHei UI";
    public const string FontDigits = "Segoe UI";

    /// <summary>生成圆角矩形路径（调用方 using 释放）。</summary>
    public static GraphicsPath RoundPath(RectangleF r, float radius)
    {
        var path = new GraphicsPath();
        if (radius <= 0 || r.Width <= 0 || r.Height <= 0)
        {
            path.AddRectangle(r);
            return path;
        }
        var d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    /// <summary>填充圆角矩形。</summary>
    public static void FillRound(Graphics g, RectangleF r, float radius, Color color)
    {
        using var path = RoundPath(r, radius);
        using var brush = new SolidBrush(color);
        g.FillPath(brush, path);
    }

    /// <summary>描边圆角矩形。</summary>
    public static void DrawRound(Graphics g, RectangleF r, float radius, Color color, float width)
    {
        using var path = RoundPath(r, radius);
        using var pen = new Pen(color, width);
        g.DrawPath(pen, path);
    }

    /// <summary>在矩形内居中绘制一行文字。</summary>
    public static void DrawTextCentered(Graphics g, string text, Font font, Color color, RectangleF r)
    {
        using var brush = new SolidBrush(color);
        using var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap, Trimming = StringTrimming.EllipsisCharacter };
        g.DrawString(text, font, brush, r, format);
    }

    /// <summary>在矩形内左对齐、垂直居中绘制一行文字（超长省略）。</summary>
    public static void DrawTextLeft(Graphics g, string text, Font font, Color color, RectangleF r)
    {
        using var brush = new SolidBrush(color);
        using var format = new StringFormat { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap, Trimming = StringTrimming.EllipsisCharacter };
        g.DrawString(text, font, brush, r, format);
    }

    /// <summary>绘制胶囊按钮（绿底白字）。</summary>
    public static void DrawCapsule(Graphics g, RectangleF r, bool enabled, string text, Font font)
    {
        FillRound(g, r, r.Height / 2f, enabled ? Green : Color.FromArgb(70, 80, 90));
        DrawTextCentered(g, text, font, enabled ? White : Color.FromArgb(150, 160, 170), r);
    }

    /// <summary>按 DPI 缩放不敏感的像素值取字号：字号用 pt 时随系统 DPI 放大，这里用像素单位（GraphicsUnit.Pixel）保证各 DPI 一致。</summary>
    public static Font PixelFont(string family, float px, FontStyle style = FontStyle.Regular) => new(family, px, style, GraphicsUnit.Pixel);
}
