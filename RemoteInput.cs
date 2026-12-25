using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PengchuanTray;

/// <summary>
/// 手机遥控指令的验签与执行（2026-12-16 P0）。
///
/// 为什么需要这一层：中继房间号（= 本机 PcQrId）不是密钥，任何知道房间号的人都能往房间里
/// 发 remote / move / click 帧。若托盘照单执行，等于把本机鼠标键盘暴露给同一中继上的任意客户端。
/// 因此所有注入类中继帧都必须带配对密钥的 HMAC-SHA256 签名，并带序号 + 时间戳防重放。
///
/// 签名原文（两端一致，字段按固定顺序用 | 连接）：
///   seq|ts|act|dx|dy|scroll|text|key|mods
/// 旧触控板帧没有 act 字段，用 kind 作为 act 参与签名。
/// HMAC 密钥 = 配对密钥 hex 字符串的 UTF-8 字节（两端都存 hex 字符串，避免各自解码歧义）。
/// </summary>
internal static class RemoteInput
{
    private const int MaxTextChars = 2000;
    private const long MaxClockSkewMs = 120_000;
    private static readonly object SeenLock = new();
    private static readonly Dictionary<string, long> Seen = new();

    /// <summary>中继注入帧验签：校验配对密钥、时间窗（±120 秒）与签名唯一性（防重放）。</summary>
    internal static bool VerifyFrame(JsonElement root, string keyHex, out string reason)
    {
        reason = string.Empty;
        if (string.IsNullOrEmpty(keyHex) || keyHex.Length != 64)
        {
            reason = "未开启遥控或配对密钥为空";
            return false;
        }
        if (!root.TryGetProperty("seq", out var seqEl) || !seqEl.TryGetInt64(out var seq) || seq <= 0)
        {
            reason = "缺少序号";
            return false;
        }
        if (!root.TryGetProperty("ts", out var tsEl) || !tsEl.TryGetInt64(out var ts))
        {
            reason = "缺少时间戳";
            return false;
        }
        if (!root.TryGetProperty("sig", out var sigEl) || sigEl.ValueKind != JsonValueKind.String)
        {
            reason = "缺少签名";
            return false;
        }
        var sig = (sigEl.GetString() ?? string.Empty).ToLowerInvariant();
        var act = GetString(root, "act");
        if (act.Length == 0)
        {
            act = GetString(root, "kind");
        }
        return VerifySigned(seq, ts, act, GetInt(root, "dx"), GetInt(root, "dy"), GetInt(root, "scroll"),
            GetString(root, "text"), GetString(root, "key"), GetString(root, "mods"), sig, keyHex, out reason);
    }

    /// <summary>
    /// 局域网直连帧验签（2026-12-17）：帧来自电脑自己带令牌轮询拉回的队列，
    /// 与新遥控页共用同一套签名原文与防重放表；未验签的局域网 remote 帧一律不执行。
    /// </summary>
    internal static bool VerifyLan(RemoteMouse cmd, string keyHex, out string reason)
    {
        return VerifySigned(cmd.Seq, cmd.Ts, cmd.Act, cmd.Dx, cmd.Dy, cmd.Scroll,
            cmd.Text ?? string.Empty, cmd.Key ?? string.Empty, cmd.Mods ?? string.Empty, cmd.Sig ?? string.Empty,
            keyHex, out reason);
    }

    /// <summary>
    /// 统一验签实现（中继帧与局域网帧共用）：序号&gt;0、时间窗 ±120 秒、HMAC-SHA256 签名一致、签名只用一次（防重放）。
    /// </summary>
    private static bool VerifySigned(long seq, long ts, string act, int dx, int dy, int scroll,
        string text, string key, string mods, string sigRaw, string keyHex, out string reason)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (!VerifySignedStateless(seq, ts, act, dx, dy, scroll, text, key, mods, sigRaw, keyHex, now, out reason))
        {
            return false;
        }
        var sig = (sigRaw ?? string.Empty).ToLowerInvariant();
        lock (SeenLock)
        {
            Prune(now);
            if (Seen.ContainsKey(sig))
            {
                reason = "重复帧（重放）";
                return false;
            }
            Seen[sig] = now;
        }
        return true;
    }

    /// <summary>
    /// 无全局 Seen 表的验签（FR-59 网页会话复用，2026-12-25）：规则与 VerifySigned 完全一致，
    /// 只把「签名是否用过」交给调用方按会话/帧类型独立防重放，避免不同网页会话互相挤占签名表。
    /// </summary>
    internal static bool VerifySignedStateless(long seq, long ts, string act, int dx, int dy, int scroll,
        string text, string key, string mods, string sigRaw, string keyHex, long nowMs, out string reason)
    {
        reason = string.Empty;
        if (string.IsNullOrEmpty(keyHex) || keyHex.Length != 64)
        {
            reason = "未开启遥控或配对密钥为空";
            return false;
        }
        if (seq <= 0)
        {
            reason = "缺少序号";
            return false;
        }
        if (ts <= 0)
        {
            reason = "缺少时间戳";
            return false;
        }
        var sig = (sigRaw ?? string.Empty).ToLowerInvariant();
        if (sig.Length != 64)
        {
            reason = "签名格式非法";
            return false;
        }
        if (ts > nowMs + MaxClockSkewMs || ts < nowMs - MaxClockSkewMs)
        {
            reason = "时间戳超出允许窗口";
            return false;
        }
        var canonical = Canonical(seq, ts, act, dx, dy, scroll, text, key, mods);
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(keyHex));
        var expected = Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
        var a = Encoding.ASCII.GetBytes(expected);
        var b = Encoding.ASCII.GetBytes(sig);
        if (!CryptographicOperations.FixedTimeEquals(a, b))
        {
            reason = "签名不匹配";
            return false;
        }
        return true;
    }

    /// <summary>执行一条遥控指令（在 UI 线程调用，SendInput 需要前台线程语义）。</summary>
    internal static bool Execute(RemoteMouse cmd)
    {
        var text = cmd.Text ?? string.Empty;
        var mods = cmd.Mods ?? string.Empty;
        switch (cmd.Act)
        {
            case MouseProtocol.RemoteActPing:
                // 心跳只用于确认链路与在线状态，不执行任何本机动作
                return true;
            case MouseProtocol.RemoteActActive:
                // 激活/退出标记：轮询节奏由调用方按 cmd.Active 切换，这里无需注入
                return true;
            case MouseProtocol.RemoteActMove:
                return TextInjector.MoveMouse(cmd.Dx, cmd.Dy);
            case MouseProtocol.RemoteActClick:
            {
                var times = Math.Max(1, Math.Min(3, cmd.Clicks));
                var ok = true;
                for (var i = 0; i < times; i++)
                {
                    ok = TextInjector.LeftClick() && ok;
                }
                return ok;
            }
            case MouseProtocol.RemoteActDown:
                return TextInjector.LeftDown();
            case MouseProtocol.RemoteActUp:
                return TextInjector.LeftUp();
            case MouseProtocol.RemoteActRight:
                return TextInjector.RightClick();
            case MouseProtocol.RemoteActScroll:
                return TextInjector.ScrollWheel(cmd.Scroll);
            case MouseProtocol.RemoteActKey:
                return TextInjector.PressRemoteKey(cmd.Key ?? string.Empty, mods);
            case MouseProtocol.RemoteActText:
                if (text.Length == 0)
                {
                    return true;
                }
                if (text.Length > MaxTextChars)
                {
                    text = text.Substring(0, MaxTextChars);
                }
                return TextInjector.TypeText(text, 2);
            default:
                return false;
        }
    }

    /// <summary>两端约定的签名原文</summary>
    internal static string Canonical(long seq, long ts, string act, int dx, int dy, int scroll,
        string text, string key, string mods)
    {
        return $"{seq}|{ts}|{act}|{dx}|{dy}|{scroll}|{text}|{key}|{mods}";
    }

    private static void Prune(long now)
    {
        if (Seen.Count < 512)
        {
            return;
        }
        var expired = new List<string>();
        foreach (var one in Seen)
        {
            if (now - one.Value > 180_000)
            {
                expired.Add(one.Key);
            }
        }
        foreach (var one in expired)
        {
            Seen.Remove(one);
        }
    }

    private static string GetString(JsonElement root, string name)
    {
        return root.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString() ?? string.Empty
            : string.Empty;
    }

    private static int GetInt(JsonElement root, string name)
    {
        return root.TryGetProperty(name, out var el) && el.TryGetInt32(out var v) ? v : 0;
    }
}
