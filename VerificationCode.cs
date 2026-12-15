using System.Text;

namespace PengchuanTray;

/// <summary>
/// 从手机推来的文字里识别验证码（纯本地规则，与鸿蒙端 VerificationCodeExtractor 同口径）：
/// 1) 整段文本（去掉空白与常见标点）正好是 6 位数字；
/// 2) 否则必须有「验证码 / 校验码 / OTP / verification code」等关键词锚定，
///    在关键词前后 20 个字符窗口内找 4~8 位纯数字；
/// 3) 数字紧邻英文字母（型号/编号）或后接日期/金额单位时跳过；
/// 4) 宁可少识别也不误报；不联网、不写日志、不落盘。
/// </summary>
internal static class VerificationCode
{
    private static readonly string[] Keywords =
    {
        "验证码", "校验码", "动态码", "确认码", "安全码", "登录码", "短信码",
        "verification code", "verify code", "one-time code", "security code", "otp"
    };
    private const int MinLen = 4;
    private const int MaxLen = 8;
    private const int Window = 20;
    private const string UnitAfter = "%％年月日元角分万亿块秒";
    private const string StripChars = "，。；：！？、,.;:!?";

    /// <summary>
    /// 提取验证码：命中返回验证码数字串，否则返回 null。
    /// </summary>
    public static string? Extract(string raw)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return null;
        }
        var text = Normalize(raw);
        // 规则一：整段文本（去掉空白与常见标点）本身就是 6 位数字
        var bare = new string(text.Where(ch => !char.IsWhiteSpace(ch) && StripChars.IndexOf(ch) < 0).ToArray());
        if (bare.Length == 6 && bare.All(IsDigit))
        {
            return bare;
        }
        var lower = text.ToLowerInvariant();
        // 规则二：关键词之后的窗口（取最靠近关键词的合法数字）
        foreach (var kw in Keywords)
        {
            var from = 0;
            while (true)
            {
                var pos = lower.IndexOf(kw, from, StringComparison.Ordinal);
                if (pos < 0)
                {
                    break;
                }
                var afterStart = pos + kw.Length;
                var hitAfter = FindCode(text, afterStart, Math.Min(text.Length, afterStart + Window), preferLast: false);
                if (hitAfter.Length > 0)
                {
                    return hitAfter;
                }
                from = pos + kw.Length;
            }
        }
        // 规则三：关键词之前的窗口（如「123456 是您的验证码」，取最靠近关键词的合法数字）
        foreach (var kw in Keywords)
        {
            var from = 0;
            while (true)
            {
                var pos = lower.IndexOf(kw, from, StringComparison.Ordinal);
                if (pos < 0)
                {
                    break;
                }
                var hitBefore = FindCode(text, Math.Max(0, pos - Window), pos, preferLast: true);
                if (hitBefore.Length > 0)
                {
                    return hitBefore;
                }
                from = pos + kw.Length;
            }
        }
        return null;
    }

    /// <summary>在 [start, end) 窗口内找数字段；preferLast 为 true 时取窗口内最后一个合法数字。</summary>
    private static string FindCode(string text, int start, int end, bool preferLast)
    {
        var found = string.Empty;
        var i = start;
        while (i < end && i < text.Length)
        {
            if (!IsDigit(text[i]))
            {
                i++;
                continue;
            }
            // 找到这一整段连续数字的末尾（可能超出窗口，仍按整段长度判断）
            var j = i;
            while (j < text.Length && IsDigit(text[j]))
            {
                j++;
            }
            var run = text.Substring(i, j - i);
            if (run.Length >= MinLen && run.Length <= MaxLen && LooksLikeCode(text, i, j))
            {
                if (preferLast)
                {
                    found = run;
                }
                else
                {
                    return run;
                }
            }
            i = j;
        }
        return found;
    }

    /// <summary>数字段前后的字符是否说明它是验证码而非型号/日期/金额。</summary>
    private static bool LooksLikeCode(string text, int start, int end)
    {
        var before = start > 0 ? text[start - 1] : '\0';
        var after = end < text.Length ? text[end] : '\0';
        if (IsAsciiLetter(before) || IsAsciiLetter(after))
        {
            return false;
        }
        if (after != '\0' && UnitAfter.IndexOf(after) >= 0)
        {
            return false;
        }
        return true;
    }

    private static bool IsDigit(char ch) => ch >= '0' && ch <= '9';

    private static bool IsAsciiLetter(char ch) => (ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z');

    /// <summary>全角数字转半角、不间断空格转普通空格，避免「１２３４５６」这类短信识别失败。</summary>
    private static string Normalize(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw)
        {
            if (ch >= '０' && ch <= '９')
            {
                sb.Append((char)(ch - '０' + '0'));
            }
            else if (ch == '\u00A0')
            {
                sb.Append(' ');
            }
            else
            {
                sb.Append(ch);
            }
        }
        return sb.ToString();
    }
}
