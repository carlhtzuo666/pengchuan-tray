using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PengchuanTray;

/// <summary>
/// FR-59 第二批：托盘侧「手机网页遥控」配对码与内存会话（2026-12-25）。
///
/// 协议依据（字段与原文不得擅改）：
///  - D:\tools\harness-personal\docs\bot-团队\贴传-FR59-协议冻结-v1.md §4~§6；
///  - D:\tools\harness-personal\docs\bot-团队\贴传-FR59-手机浏览器轻量网页端-技术方案-v1.md §4。
/// 本类只做纯状态机与验签：不读写磁盘、不写日志、不碰手机端配对密钥；会话密钥每会话独立，
/// 退出进程即全部失效。只接受中继写入的来源标记 `_fromRole="webremote"` 与 `_wid`，不接受客户端伪造。
/// </summary>
internal sealed class WebRemoteService
{
    internal const string KindPairReq = "web_pair_req";
    internal const string KindPairResult = "web_pair_result";
    internal const string KindResumeReq = "web_resume_req";
    internal const string KindResumeResult = "web_resume_result";
    internal const string KindBye = "web_bye";
    internal const string KindRemote = "remote";
    internal const string KindRemoteState = "remote_state";
    internal const string KindRemoteAck = "remote_ack";

    internal const string ReasonInvalidCode = "INVALID_CODE";
    internal const string ReasonExpired = "EXPIRED";
    internal const string ReasonRemoteOff = "REMOTE_OFF";
    internal const string ReasonTooMany = "TOO_MANY";
    internal const string ReasonUnknownSession = "UNKNOWN_SESSION";
    internal const string ReasonSessionExpired = "SESSION_EXPIRED";
    internal const string ReasonSessionClosed = "SESSION_CLOSED";
    internal const string ReasonBadSig = "BAD_SIG";
    internal const string ReasonClockSkew = "CLOCK_SKEW";
    internal const string ReasonReplay = "REPLAY";

    internal const string ActText = "text";
    internal const string ActKey = "key";
    internal const string ActPing = "ping";
    internal const string SourceRole = "webremote";

    /// <summary>配对码有效期：5 分钟。</summary>
    internal const long PairTtlMs = 5 * 60 * 1000;
    /// <summary>同一 pending 允许错码次数：第 5 次错码后作废。</summary>
    internal const int MaxWrongAttempts = 5;
    /// <summary>同时活跃的网页会话上限（冻结协议只列 TOO_MANY，未冻结数字；先取 4，已在交付报告列为待确认）。</summary>
    internal const int MaxActiveSessions = 4;
    /// <summary>会话空闲有效期（冻结协议未给数字；取 24 小时滑动，仅在内存计时）。</summary>
    internal const long SessionIdleTtlMs = 24L * 60 * 60 * 1000;
    /// <summary>时间戳允许偏差 ±120 秒（与 RemoteInput 一致）。</summary>
    internal const long ClockSkewMs = 120_000;
    /// <summary>网页文本单帧 UTF-16 码元上限。</summary>
    internal const int MaxTextUtf16Chars = 2000;

    private const uint CodeSpace = 1_000_000;
    // 2^32 内 CodeSpace 的最大整倍数（4294000000），拒绝采样去掉尾部的模偏差区。
    private const uint CodeSampleLimit = uint.MaxValue - (uint.MaxValue % CodeSpace);

    private readonly object _gate = new();
    private readonly string _room;
    private readonly Func<bool> _remoteEnabled;
    private readonly Func<string> _pcName;
    private readonly Func<long> _nowMs;
    private PendingPair? _pending;
    private readonly Dictionary<string, long> _revokedCodes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, WebSession> _sessions = new(StringComparer.Ordinal);

    private sealed class PendingPair
    {
        public string Code = string.Empty;
        public string Room = string.Empty;
        public long CreatedAt;
        public int WrongAttempts;
    }

    private enum SessionState
    {
        Active,
        Suspended,
        Closed,
        Expired
    }

    private sealed class WebSession
    {
        public string Sid = string.Empty;
        public string KeyHex = string.Empty;
        public string BoundWid = string.Empty;
        public SessionState State;
        public long LastSeq;
        public long CreatedAt;
        public long LastSeenAt;
        public long ExpiresAt;
        public readonly HashSet<long> UsedResumeTs = new();
        public readonly HashSet<long> UsedByeTs = new();
    }

    private sealed class WebRemoteCommand
    {
        public string Wid = string.Empty;
        public string Sid = string.Empty;
        public long Seq;
        public string Act = string.Empty;
        public string Text = string.Empty;
        public string Key = string.Empty;
        public string Mods = string.Empty;
    }

    /// <summary>
    /// 出站回调：字典已带 `toWid`，由 MouseRelayClient 定向发给指定网页连接。
    /// 可能在锁外由后台线程或 UI 线程调用，装配方需保证线程安全。
    /// </summary>
    internal Action<Dictionary<string, object?>>? SendFrame { get; set; }

    /// <summary>
    /// 执行白名单网页动作：参数 (act, text, key, mods, done)。done(ok) 回传真实执行结果，
    /// 只能调用一次；托盘装配时封送 UI 线程执行后回调。为空时按执行失败回执。
    /// </summary>
    internal Action<string, string, string, string, Action<bool>>? ExecuteRemote { get; set; }

    internal string Room => _room;

    internal WebRemoteService(string room, Func<bool> remoteEnabled, Func<string> pcName, Func<long>? nowMs = null)
    {
        if (string.IsNullOrWhiteSpace(room))
        {
            throw new ArgumentException("网页遥控房间号不能为空", nameof(room));
        }
        _room = room;
        _remoteEnabled = remoteEnabled ?? throw new ArgumentNullException(nameof(remoteEnabled));
        _pcName = pcName ?? throw new ArgumentNullException(nameof(pcName));
        _nowMs = nowMs ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    /// <summary>配对窗口打开或点「刷新配对码」：作废旧 pending，生成新的 6 位数字码；已有会话不受影响。</summary>
    internal string RefreshPairing()
    {
        lock (_gate)
        {
            var now = _nowMs();
            PruneRevokedLocked(now);
            RevokePendingLocked(now);
            string code;
            do
            {
                code = GeneratePairCode();
            }
            while (_revokedCodes.ContainsKey(code));
            _pending = new PendingPair
            {
                Code = code,
                Room = _room,
                CreatedAt = now
            };
            return code;
        }
    }

    /// <summary>配对窗口关闭：立即作废未使用的 pending；已建立会话不受影响。</summary>
    internal void InvalidatePairing()
    {
        lock (_gate)
        {
            var now = _nowMs();
            RevokePendingLocked(now);
            PruneRevokedLocked(now);
        }
    }

    /// <summary>二维码内容：站点页 /r/，房间与 6 位码只放 fragment，不进 CDN/访问日志或 Referer。</summary>
    internal static string BuildPairingUrl(string siteBase, string room, string code)
    {
        var root = (siteBase ?? string.Empty).TrimEnd('/');
        return $"{root}/r/#r={Uri.EscapeDataString(room ?? string.Empty)}&c={Uri.EscapeDataString(code ?? string.Empty)}";
    }

    /// <summary>遥控开关关闭时：把活跃会话置 suspended，并向原绑定连接定向发 remote_state off。</summary>
    internal void OnRemoteEnabledChanged(bool enabled)
    {
        if (enabled)
        {
            return;
        }
        var outgoing = new List<Dictionary<string, object?>>();
        lock (_gate)
        {
            var now = _nowMs();
            foreach (var session in _sessions.Values)
            {
                EnsureSessionStateLocked(session, now);
                if (session.State != SessionState.Active)
                {
                    continue;
                }
                session.State = SessionState.Suspended;
                if (IsUsableWid(session.BoundWid))
                {
                    outgoing.Add(RemoteStateFrame(session.BoundWid, MouseProtocol.RemoteStateOff, string.Empty, now));
                }
            }
        }
        foreach (var frame in outgoing)
        {
            SendFrame?.Invoke(frame);
        }
    }

    /// <summary>
    /// 中继下行的网页分支入口：只认 `_fromRole=webremote` 且带可用 `_wid` 的帧；其余来源标记或缺失标记一律丢弃。
    /// </summary>
    internal void HandleFrame(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return;
        }
        if (!TryGetString(root, "_fromRole", out var fromRole) || !string.Equals(fromRole, SourceRole, StringComparison.Ordinal))
        {
            return;
        }
        if (!TryGetString(root, "_wid", out var wid) || !IsUsableWid(wid))
        {
            return;
        }
        if (!TryGetString(root, "kind", out var kind))
        {
            return;
        }
        var outgoing = new List<Dictionary<string, object?>>();
        WebRemoteCommand? command = null;
        lock (_gate)
        {
            var now = _nowMs();
            switch (kind)
            {
                case KindPairReq:
                    HandlePairLocked(root, wid, now, outgoing);
                    break;
                case KindResumeReq:
                    HandleResumeLocked(root, wid, now, outgoing);
                    break;
                case KindBye:
                    HandleByeLocked(root, wid, now);
                    break;
                case KindRemote:
                    HandleRemoteLocked(root, wid, now, outgoing, ref command);
                    break;
                default:
                    // 网页首版只认上述 4 种业务帧；web_file/file_ack 属后续批次，不在此处伪造成功。
                    break;
            }
        }
        foreach (var frame in outgoing)
        {
            SendFrame?.Invoke(frame);
        }
        if (command is not null)
        {
            DispatchRemote(command);
        }
    }

    private void HandlePairLocked(JsonElement root, string wid, long now, List<Dictionary<string, object?>> outgoing)
    {
        // v 必须为 2；缺失或版本不符不进入配对状态机。
        if (!TryGetInt(root, "v", out var version) || version != 2)
        {
            return;
        }
        var code = TryGetString(root, "code", out var rawCode) ? rawCode : string.Empty;
        PruneRevokedLocked(now);
        if (_pending is null)
        {
            outgoing.Add(PairFailFrame(wid, ReasonExpired, now));
            return;
        }
        if (now >= _pending.CreatedAt + PairTtlMs)
        {
            RevokePendingLocked(now);
            outgoing.Add(PairFailFrame(wid, ReasonExpired, now));
            return;
        }
        if (!_remoteEnabled())
        {
            // 遥控未开启：就算码正确也不授予会话；不消耗 pending、不计错码。
            outgoing.Add(PairFailFrame(wid, ReasonRemoteOff, now));
            return;
        }
        if (_revokedCodes.ContainsKey(code))
        {
            // 已刷新/已消费/已作废的旧码按 EXPIRED，避免把它当普通错码继续累计。
            outgoing.Add(PairFailFrame(wid, ReasonExpired, now));
            return;
        }
        if (!FixedTimeEqualsCode(_pending.Code, code))
        {
            _pending.WrongAttempts++;
            if (_pending.WrongAttempts >= MaxWrongAttempts)
            {
                RevokePendingLocked(now);
            }
            outgoing.Add(PairFailFrame(wid, ReasonInvalidCode, now));
            return;
        }
        PruneClosedSessionsLocked(now);
        if (ActiveSessionCountLocked(now) >= MaxActiveSessions)
        {
            // 会话名额满：不消费正确码、不计错码，等待已有会话断开/过期后再试。
            outgoing.Add(PairFailFrame(wid, ReasonTooMany, now));
            return;
        }
        var consumed = _pending;
        _pending = null;
        AddRevokedLocked(consumed.Code, now);

        var session = new WebSession
        {
            Sid = NewHex(16),
            KeyHex = NewHex(32),
            BoundWid = wid,
            State = SessionState.Active,
            CreatedAt = now,
            LastSeenAt = now,
            ExpiresAt = now + SessionIdleTtlMs
        };
        _sessions[session.Sid] = session;
        outgoing.Add(new Dictionary<string, object?>
        {
            ["kind"] = KindPairResult,
            ["toWid"] = wid,
            ["ok"] = true,
            ["sid"] = session.Sid,
            ["key"] = session.KeyHex,
            ["pcName"] = PcNameSafe(),
            ["ts"] = now
        });
    }

    private void HandleResumeLocked(JsonElement root, string wid, long now, List<Dictionary<string, object?>> outgoing)
    {
        var hasSid = TryGetString(root, "sid", out var sid);
        if (!hasSid || !IsLowerHex(sid, 32) || !_sessions.TryGetValue(sid, out var session))
        {
            outgoing.Add(ResumeFailFrame(wid, ReasonUnknownSession, now));
            return;
        }
        EnsureSessionStateLocked(session, now);
        if (session.State == SessionState.Closed)
        {
            outgoing.Add(ResumeFailFrame(wid, ReasonSessionClosed, now));
            return;
        }
        if (session.State == SessionState.Expired)
        {
            outgoing.Add(ResumeFailFrame(wid, ReasonSessionExpired, now));
            return;
        }
        if (!TryGetLong(root, "ts", out var ts) || ts <= 0 || ts > now + ClockSkewMs || ts < now - ClockSkewMs)
        {
            outgoing.Add(ResumeFailFrame(wid, ReasonClockSkew, now));
            return;
        }
        if (!TryGetString(root, "sig", out var sig) || !IsLowerHex(sig, 64))
        {
            outgoing.Add(ResumeFailFrame(wid, ReasonBadSig, now));
            return;
        }
        var expected = HmacHex(session.KeyHex, $"web_resume|{sid}|{ts.ToString(CultureInfo.InvariantCulture)}");
        if (!FixedTimeEqualsHex(expected, sig))
        {
            outgoing.Add(ResumeFailFrame(wid, ReasonBadSig, now));
            return;
        }
        PruneUsedTs(session.UsedResumeTs, now);
        if (!session.UsedResumeTs.Add(ts))
        {
            outgoing.Add(ResumeFailFrame(wid, ReasonReplay, now));
            return;
        }
        if (!_remoteEnabled())
        {
            // 会话仍存在但遥控关闭：按冻结枚举返回 REMOTE_OFF（页面 W4），不改变绑定与有效期。
            session.State = SessionState.Suspended;
            outgoing.Add(ResumeFailFrame(wid, ReasonRemoteOff, now));
            return;
        }
        session.State = SessionState.Active;
        session.BoundWid = wid;
        session.LastSeenAt = now;
        session.ExpiresAt = now + SessionIdleTtlMs;
        outgoing.Add(new Dictionary<string, object?>
        {
            ["kind"] = KindResumeResult,
            ["toWid"] = wid,
            ["ok"] = true,
            ["state"] = MouseProtocol.RemoteStateOk,
            ["pcName"] = PcNameSafe(),
            ["ts"] = now
        });
    }

    private void HandleByeLocked(JsonElement root, string wid, long now)
    {
        if (!TryGetString(root, "sid", out var sid) || !IsLowerHex(sid, 32) || !_sessions.TryGetValue(sid, out var session))
        {
            return;
        }
        EnsureSessionStateLocked(session, now);
        if (session.State is SessionState.Closed or SessionState.Expired)
        {
            return;
        }
        // 断开也要来自会话当前绑定的连接；恢复后旧连接不能再操作。
        if (!string.Equals(session.BoundWid, wid, StringComparison.Ordinal))
        {
            return;
        }
        if (!TryGetLong(root, "ts", out var ts) || ts <= 0 || ts > now + ClockSkewMs || ts < now - ClockSkewMs)
        {
            return;
        }
        if (!TryGetString(root, "sig", out var sig) || !IsLowerHex(sig, 64))
        {
            return;
        }
        var expected = HmacHex(session.KeyHex, $"web_bye|{sid}|{ts.ToString(CultureInfo.InvariantCulture)}");
        if (!FixedTimeEqualsHex(expected, sig))
        {
            return;
        }
        PruneUsedTs(session.UsedByeTs, now);
        if (!session.UsedByeTs.Add(ts))
        {
            return;
        }
        // 立即从可执行集合移除并清掉会话密钥；保留 closed 墓碑让后续恢复得到 SESSION_CLOSED。
        session.State = SessionState.Closed;
        session.KeyHex = string.Empty;
        session.BoundWid = string.Empty;
        session.LastSeenAt = now;
        session.UsedResumeTs.Clear();
    }

    private void HandleRemoteLocked(JsonElement root, string wid, long now,
        List<Dictionary<string, object?>> outgoing, ref WebRemoteCommand? command)
    {
        if (!TryGetString(root, "sid", out var sid) || !IsLowerHex(sid, 32) || !_sessions.TryGetValue(sid, out var session))
        {
            return;
        }
        EnsureSessionStateLocked(session, now);
        if (session.State is SessionState.Closed or SessionState.Expired)
        {
            return;
        }
        if (!string.Equals(session.BoundWid, wid, StringComparison.Ordinal))
        {
            return;
        }
        if (session.State == SessionState.Suspended || !_remoteEnabled())
        {
            if (!_remoteEnabled())
            {
                session.State = SessionState.Suspended;
                outgoing.Add(RemoteStateFrame(wid, MouseProtocol.RemoteStateOff, string.Empty, now));
            }
            // 未验签的帧不推进 seq、不回执、不注入；关闭态回 remote_state 供页面落 W4。
            return;
        }
        if (session.State != SessionState.Active)
        {
            return;
        }
        if (!TryGetLong(root, "seq", out var seq) || seq <= 0 || seq <= session.LastSeq)
        {
            // 重复/倒退 seq：不执行、不回 remote_ack（冻结协议 §6 防重放要求）。
            return;
        }
        if (!TryGetString(root, "act", out var act) || act.Length == 0)
        {
            return;
        }
        if (!TryGetLong(root, "ts", out var ts) || ts <= 0 || ts > now + ClockSkewMs || ts < now - ClockSkewMs)
        {
            return;
        }
        if (!TryGetString(root, "sig", out var sig) || !IsLowerHex(sig, 64))
        {
            return;
        }
        if (!TryGetIntDefault(root, "dx", out var dx) || !TryGetIntDefault(root, "dy", out var dy)
            || !TryGetIntDefault(root, "scroll", out var scroll)
            || !TryGetStringDefault(root, "text", out var text)
            || !TryGetStringDefault(root, "key", out var key)
            || !TryGetStringDefault(root, "mods", out var mods))
        {
            return;
        }
        if (!RemoteInput.VerifySignedStateless(seq, ts, act, dx, dy, scroll, text, key, mods, sig,
                session.KeyHex, now, out _))
        {
            return;
        }
        // 验签通过才消耗 seq 并续期，非法签名帧不能推进状态。
        session.LastSeq = seq;
        session.LastSeenAt = now;
        session.ExpiresAt = now + SessionIdleTtlMs;

        if (!IsAllowedRemoteCommand(act, dx, dy, scroll, text, key, mods))
        {
            // 已验签但不在网页白名单：零注入，如实回 ok:false（不伪造成功）。
            outgoing.Add(AckFrame(wid, sid, seq, act, false, now));
            return;
        }
        if (act == ActPing || (act == ActText && text.Length == 0))
        {
            // ping 仅探活、空 text 按无注入处理：均可直接回执成功。
            outgoing.Add(AckFrame(wid, sid, seq, act, true, now));
            return;
        }
        command = new WebRemoteCommand
        {
            Wid = wid,
            Sid = sid,
            Seq = seq,
            Act = act,
            Text = text,
            Key = key,
            Mods = mods
        };
    }

    /// <summary>
    /// 首版白名单：仅 text / key / ping；动作字段必须为 0/空；key 走 TextInjector 既有白名单；
    /// mods 仅 ctrl/shift/alt/win、不可重复且按 ctrl→shift→alt→win 升序（如 ctrl,shift）。
    /// </summary>
    private static bool IsAllowedRemoteCommand(string act, int dx, int dy, int scroll,
        string text, string key, string mods)
    {
        if (dx != 0 || dy != 0 || scroll != 0)
        {
            return false;
        }
        switch (act)
        {
            case ActText:
                return key.Length == 0 && mods.Length == 0 && text.Length <= MaxTextUtf16Chars;
            case ActKey:
                return text.Length == 0 && TextInjector.IsAllowedRemoteKey(key) && IsCanonicalMods(mods);
            case ActPing:
                return text.Length == 0 && key.Length == 0 && mods.Length == 0;
            default:
                return false;
        }
    }

    private static bool IsCanonicalMods(string mods)
    {
        if (mods.Length == 0)
        {
            return true;
        }
        var lastRank = 0;
        foreach (var raw in mods.Split(','))
        {
            var rank = raw switch
            {
                "ctrl" => 1,
                "shift" => 2,
                "alt" => 3,
                "win" => 4,
                _ => 0
            };
            if (rank == 0 || rank <= lastRank)
            {
                return false;
            }
            lastRank = rank;
        }
        return true;
    }

    private void DispatchRemote(WebRemoteCommand command)
    {
        var doneOnce = 0;
        void Done(bool ok)
        {
            if (Interlocked.Exchange(ref doneOnce, 1) != 0)
            {
                return;
            }
            SendFrame?.Invoke(AckFrame(command.Wid, command.Sid, command.Seq, command.Act, ok, _nowMs()));
        }
        try
        {
            var execute = ExecuteRemote;
            if (execute is null)
            {
                Done(false);
                return;
            }
            execute(command.Act, command.Text, command.Key, command.Mods, Done);
        }
        catch
        {
            Done(false);
        }
    }

    private void RevokePendingLocked(long now)
    {
        if (_pending is null)
        {
            return;
        }
        AddRevokedLocked(_pending.Code, now);
        _pending = null;
    }

    private void AddRevokedLocked(string code, long now)
    {
        if (string.IsNullOrEmpty(code))
        {
            return;
        }
        _revokedCodes[code] = now + PairTtlMs;
        PruneRevokedLocked(now);
    }

    private void PruneRevokedLocked(long now)
    {
        if (_revokedCodes.Count == 0)
        {
            return;
        }
        var expired = new List<string>();
        foreach (var one in _revokedCodes)
        {
            if (one.Value <= now)
            {
                expired.Add(one.Key);
            }
        }
        foreach (var code in expired)
        {
            _revokedCodes.Remove(code);
        }
    }

    private void PruneClosedSessionsLocked(long now)
    {
        List<string>? expired = null;
        foreach (var one in _sessions)
        {
            if (one.Value.State == SessionState.Closed && now - one.Value.LastSeenAt >= SessionIdleTtlMs)
            {
                (expired ??= new List<string>()).Add(one.Key);
            }
        }
        if (expired is null)
        {
            return;
        }
        foreach (var sid in expired)
        {
            _sessions.Remove(sid);
        }
    }

    private int ActiveSessionCountLocked(long now)
    {
        var count = 0;
        foreach (var session in _sessions.Values)
        {
            EnsureSessionStateLocked(session, now);
            if (session.State is SessionState.Active or SessionState.Suspended)
            {
                count++;
            }
        }
        return count;
    }

    private static void EnsureSessionStateLocked(WebSession session, long now)
    {
        if (session.State is SessionState.Closed or SessionState.Expired)
        {
            return;
        }
        if (now >= session.ExpiresAt)
        {
            session.State = SessionState.Expired;
            session.KeyHex = string.Empty;
            session.BoundWid = string.Empty;
            session.UsedResumeTs.Clear();
            session.UsedByeTs.Clear();
        }
    }

    private static void PruneUsedTs(HashSet<long> used, long now)
    {
        used.RemoveWhere(ts => now - ts > ClockSkewMs);
    }

    private static Dictionary<string, object?> PairFailFrame(string wid, string reason, long now) =>
        new()
        {
            ["kind"] = KindPairResult,
            ["toWid"] = wid,
            ["ok"] = false,
            ["reason"] = reason,
            ["ts"] = now
        };

    private static Dictionary<string, object?> ResumeFailFrame(string wid, string reason, long now) =>
        new()
        {
            ["kind"] = KindResumeResult,
            ["toWid"] = wid,
            ["ok"] = false,
            ["reason"] = reason,
            ["ts"] = now
        };

    private static Dictionary<string, object?> RemoteStateFrame(string wid, string state, string pcName, long now) =>
        new()
        {
            ["kind"] = KindRemoteState,
            ["toWid"] = wid,
            ["state"] = state,
            ["pcName"] = pcName,
            ["ts"] = now
        };

    private static Dictionary<string, object?> AckFrame(string wid, string sid, long seq, string act, bool ok, long now) =>
        new()
        {
            ["kind"] = KindRemoteAck,
            ["toWid"] = wid,
            ["sid"] = sid,
            ["seq"] = seq,
            ["act"] = act,
            ["ok"] = ok,
            ["ts"] = now
        };

    private string PcNameSafe()
    {
        var name = _pcName();
        return string.IsNullOrWhiteSpace(name) ? "电脑" : name;
    }

    private static string NewHex(int byteCount)
    {
        return Convert.ToHexString(RandomNumberGenerator.GetBytes(byteCount)).ToLowerInvariant();
    }

    /// <summary>6 位数字码：CSPRNG + 拒绝采样，避免模偏差；保留前导零。</summary>
    private static string GeneratePairCode()
    {
        Span<byte> bytes = stackalloc byte[4];
        while (true)
        {
            RandomNumberGenerator.Fill(bytes);
            var sample = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
            if (sample < CodeSampleLimit)
            {
                return (sample % CodeSpace).ToString("D6", CultureInfo.InvariantCulture);
            }
        }
    }

    private static string HmacHex(string keyHex, string canonical)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(keyHex));
        var digest = hmac.ComputeHash(Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexString(digest).ToLowerInvariant();
    }

    private static bool FixedTimeEqualsHex(string expectedLower, string provided)
    {
        var normalized = (provided ?? string.Empty).ToLowerInvariant();
        if (normalized.Length != expectedLower.Length)
        {
            return false;
        }
        return CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(expectedLower),
            Encoding.ASCII.GetBytes(normalized));
    }

    private static bool FixedTimeEqualsCode(string expected, string provided)
    {
        var a = Encoding.ASCII.GetBytes(expected ?? string.Empty);
        var b = Encoding.ASCII.GetBytes(provided ?? string.Empty);
        if (a.Length != b.Length)
        {
            return false;
        }
        return CryptographicOperations.FixedTimeEquals(a, b);
    }

    private static bool IsUsableWid(string wid)
    {
        if (wid.Length == 0 || wid.Length > 128)
        {
            return false;
        }
        foreach (var ch in wid)
        {
            if (!(char.IsAsciiLetterOrDigit(ch) || ch == '-' || ch == '_'))
            {
                return false;
            }
        }
        return true;
    }

    private static bool IsLowerHex(string value, int length)
    {
        if (value.Length != length)
        {
            return false;
        }
        foreach (var ch in value)
        {
            if (!((ch >= '0' && ch <= '9') || (ch >= 'a' && ch <= 'f')))
            {
                return false;
            }
        }
        return true;
    }

    private static bool TryGetString(JsonElement root, string name, out string value)
    {
        value = string.Empty;
        if (!root.TryGetProperty(name, out var el) || el.ValueKind != JsonValueKind.String)
        {
            return false;
        }
        value = el.GetString() ?? string.Empty;
        return true;
    }

    private static bool TryGetStringDefault(JsonElement root, string name, out string value)
    {
        value = string.Empty;
        if (!root.TryGetProperty(name, out var el))
        {
            return true;
        }
        if (el.ValueKind != JsonValueKind.String)
        {
            return false;
        }
        value = el.GetString() ?? string.Empty;
        return true;
    }

    private static bool TryGetLong(JsonElement root, string name, out long value)
    {
        value = 0;
        return root.TryGetProperty(name, out var el)
            && el.ValueKind == JsonValueKind.Number
            && el.TryGetInt64(out value);
    }

    private static bool TryGetInt(JsonElement root, string name, out int value)
    {
        value = 0;
        return root.TryGetProperty(name, out var el)
            && el.ValueKind == JsonValueKind.Number
            && el.TryGetInt32(out value);
    }

    private static bool TryGetIntDefault(JsonElement root, string name, out int value)
    {
        value = 0;
        if (!root.TryGetProperty(name, out var el))
        {
            return true;
        }
        return el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out value);
    }
}
