using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace PengchuanTray;

/// <summary>
/// 跨网鼠标中继客户端（方案 A）：托盘以 role=pc 加入房间（= 本机 PcQrId），
/// 手机端同房推送触控板指令，这里收帧后交给 TrayContext 执行。
///
/// 与手机端 MouseRelayClient 共用协议（D:\tools\harness-personal\pengchuan-relay\README.md）：
///  - 手机 → 电脑：move / click / active 帧；
///  - 电脑 → 手机：pref 帧（lan = 手机走局域网队列，relay = 手机走中继推送）；
///  - 中继 → 双端：peer 上下线通知，电脑收到 phone 上线要重发 pref。
///
/// 连接策略：常驻连接 + 指数退避重连（1s 起、5s 封顶）；
/// 托盘退出时 StopAsync 主动断开。
/// </summary>
public sealed class MouseRelayClient : IDisposable
{
    /// <summary>
    /// 中继地址由构造参数注入（来自 AppSettings.RelayUrl，可直接改 settings.json）。
    /// 本类不再持有地址字面量——权威来源是 pengchuan-relay/relay-config.json。
    /// </summary>
    private readonly Uri _relayUri;

    private readonly string _room;
    private readonly Action<RemoteMouse> _onMouse;
    private readonly Action<string> _log;
    private readonly CancellationTokenSource _cts = new();
    private Task? _loop;
    private int _connected; // 0/1，Interlocked 判在线，供 SendPref 决定是否排队重发

    /// <summary>对端（手机）在 hello 里声明的平台标识，如 harmony/ios/android/web</summary>
    public string PeerPlatform { get; private set; } = string.Empty;
    /// <summary>对端协议版本；低于 MouseProtocol.ProtocolVersion 时按最小能力集处理</summary>
    public int PeerVersion { get; private set; } = 1;
    /// <summary>对端声明的能力集合（MouseProtocol.Cap*）</summary>
    public string[] PeerCapabilities { get; private set; } = Array.Empty<string>();

    /// <summary>对端是否声明了某项能力（用于选择传输路径）</summary>
    public bool PeerHasCapability(string capability)
    {
        var caps = PeerCapabilities;
        for (var i = 0; i < caps.Length; i++)
        {
            if (string.Equals(caps[i], capability, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>中继连上后的回调：托盘据此立刻按当前发现状态发一次 pref</summary>
    public Action? OnConnected { get; set; }

    /// <summary>手机端（phone 角色）上线回调：托盘补发当前通道偏好</summary>
    public Action? OnPhoneOnline { get; set; }

    /// <summary>
    /// 收到手机推送的文字/实时帧（方案 A 推送架构，2026-11-28）。
    /// 在后台线程回调，调用方需自行封送；为 null 时该帧被忽略（仅靠轮询兜底）。
    /// </summary>
    public Action<RelayClip>? OnClip { get; set; }

    /// <summary>
    /// 收到手机发来的演示遥控键（语义键名：next/prev/start/black/exit/space）。
    /// 后台线程回调，调用方需自行封送 UI；为 null 时该帧被忽略。
    /// </summary>
    public Action<string>? OnKey { get; set; }

    /// <summary>
    /// 收到手机「云端上传完成」通知（2026-12-01）：参数为 (本批文件数, 首个文件名)。
    /// 后台线程回调，调用方需自行封送 UI；为 null 时该帧被忽略。
    /// </summary>
    public Action<int, string>? OnCloudArrived { get; set; }

    /// <summary>
    /// 注入类下行帧的验签回调（2026-12-16）：返回 true 才允许执行。
    /// 为 null 时保持旧行为（不验签）；托盘生产装配时一律设置，避免无鉴权中继帧注入本机。
    /// </summary>
    public Func<JsonElement, bool>? VerifyRemote { get; set; }

    /// <summary>
    /// 旧触控板帧是否也强制验签（2026-12-17）：遥控开关开启时置 true，
    /// 关闭时保留历史行为（房间号即凭据），不破坏旧触控板中继通道。
    /// </summary>
    public bool RequireAuthForLegacy { get; set; }

    /// <summary>
    /// 遥控状态查询回调（2026-12-16）：返回 (state, pcName)，state 取 MouseProtocol.RemoteState*。
    /// 手机遥控页每次心跳发带签名的 ping，这里回一帧 remote_state，手机据此在
    /// 已连接 / 未开启 / 未配对 / 重连中 之间切换（见 docs\ui\remote-control-ui-spec-v1.md S2~S8）。
    /// </summary>
    public Func<(string State, string PcName)>? RemoteStateProvider { get; set; }

    /// <summary>
    /// 中继配对密钥提供者（2026-12-23）：返回当前遥控配对密钥；遥控未开启或为空时返回空串。
    /// 托盘在装配时注入，只给同一中继房间且在遥控开启期间的请求放行。
    /// </summary>
    public Func<string?>? PairKeyProvider { get; set; }

    /// <summary>
    /// 已验签的遥控页心跳回调（2026-12-16）：仅当遥控已开启、密钥匹配且状态为 ok 时触发。
    /// 托盘据此刷新「手机遥控：已连接」状态行与「断开手机遥控」菜单项（后台线程回调）。
    /// </summary>
    public Action? OnRemoteActive { get; set; }

    /// <summary>
    /// 已验签的遥控功能请求回调（FR-57，2026-12-19）：参数 (act, key, text)。
    /// 仅用于不走输入注入的控制类动作（apps/focus），后台线程回调，调用方需自行封送 UI。
    /// </summary>
    public Action<string, string, string>? OnRemoteRequest { get; set; }

    /// <summary>
    /// FR-59 网页遥控下行帧回调（2026-12-25）：仅中继标记 `_fromRole="webremote"` 的帧进入，
    /// 在后台接收线程回调；参数为已解析的 JSON 根元素（仅在回调期间有效）。调用方自行封送/加锁。
    /// </summary>
    public Action<JsonElement>? OnWebRemoteFrame { get; set; }

    /// <param name="room">房间号 = 本机 PcQrId（手机扫码后入同一房间）</param>
    /// <param name="relayUrl">中继 WebSocket 地址（settings.json 的 relayUrl，默认值见 AppSettings）</param>
    /// <param name="onMouse">收到手机触控板指令的回调（在后台线程执行，调用方需自行封送）</param>
    public MouseRelayClient(string room, string relayUrl, Action<RemoteMouse> onMouse, Action<string> log)
    {
        _room = room;
        // 地址非法直接抛给调用方（StartRelay 有 try/catch 会记日志），
        // 这里不再写第二份默认地址——默认值只存在于 AppSettings.RelayUrl 一处。
        if (!Uri.TryCreate(relayUrl, UriKind.Absolute, out var uri))
        {
            throw new ArgumentException($"中继地址非法：{relayUrl}", nameof(relayUrl));
        }
        _relayUri = uri;
        _onMouse = onMouse;
        _log = log;
    }

    /// <summary>中继当前是否在线</summary>
    public bool IsConnected => Volatile.Read(ref _connected) == 1;

    /// <summary>
    /// 最近一次收到下行帧（含中继每 30 秒的应用层心跳）的时间，心跳诊断用。
    /// 「socket 还 Established、但这里很久没动」= 僵尸连接（见 ReceiveTimeout 注释）。
    /// </summary>
    private DateTime _lastInboundUtc = DateTime.UtcNow;
    public DateTime LastInboundUtc => _lastInboundUtc;

    /// <summary>
    /// 单次接收的最长等待：中继每 30 秒会发一帧应用层心跳，90 秒无任何下行即判定链路已死。
    ///
    /// 2026-11-30 事故（换网后「文字边打边传」彻底失效）的关键一环：
    /// 换网瞬间 TCP 往往被静默掐断（没有 RST），而 <c>ClientWebSocket.ReceiveAsync</c>
    /// **本身没有超时**，await 会永久挂住 —— 既不抛异常也不重连，socket 一直呈 Established，
    /// 而 <c>EnsureRunning()</c> 只看 Task 状态，永远看不到问题。
    /// 加了这个超时后，链路一静默就主动 Abort + 重连，协议探测（hello→pref）也随之恢复。
    /// </summary>
    private static readonly TimeSpan ReceiveTimeout = TimeSpan.FromSeconds(90);

    /// <summary>启动常驻连接循环（幂等）</summary>
    public void Start()
    {
        if (_loop is not null && !_loop.IsCompleted)
        {
            return;
        }
        _loop = Task.Run(RunAsync);
    }

    /// <summary>
    /// 自愈检查：由托盘定时调用。若连接循环已意外结束则重新拉起。
    ///
    /// 为什么要这一层：跨网触控板**完全**依赖这条循环，它一旦结束（未观察异常、
    /// 线程池饥饿、底层 socket 异常逃逸等），进程还在、托盘图标还在，但永远收不到
    /// 指令，用户只能重启——真机踩过（循环静默停摆 26 分钟无日志）。
    /// 这层检查成本是一次属性读取，可以放心高频调用。
    /// </summary>
    public void EnsureRunning()
    {
        if (_cts.IsCancellationRequested)
        {
            return;
        }
        if (_loop is null || _loop.IsCompleted)
        {
            _log($"中继连接循环已停止（{( _loop is null ? "未启动" : $"状态={_loop.Status}" )}），自动重启");
            _loop = Task.Run(RunAsync);
        }
    }

    /// <summary>
    /// 向手机声明通道偏好。发现局域网手机 → lan（指令走 30ms 轮询，不绕公网）；
    /// 发现不到 → relay（手机改走中继推送，跨网唯一通路）。
    /// 未在线时静默丢弃：下一次连上/对端上线会重发（协议已约定）。
    /// </summary>
    public void SendPref(bool lanReachable)
    {
        SendPrefCore(lanReachable, false);
    }

    /// <summary>
    /// 强制重发通道偏好（忽略去重）。用于手机刚连上/对端上线等「新对端不知道当前偏好」的时机。
    /// </summary>
    public void ForcePref(bool lanReachable)
    {
        SendPrefCore(lanReachable, true);
    }

    private void SendPrefCore(bool lanReachable, bool force)
    {
        if (!IsConnected)
        {
            return;
        }
        var channel = lanReachable ? MouseProtocol.ChannelLan : MouseProtocol.ChannelRelay;
        // 正常路径只在偏好真正变化时发送：触控板激活期间 tick 是 30ms，
        // 每 tick 都发会把中继与链路刷爆（实测一秒 33 帧 pref）。
        // force=true 时跳过该去重（新对端需要无条件知道当前偏好）。
        if (!force && _lastPref == channel)
        {
            return;
        }
        _lastPref = channel;
        _log($"通道偏好 -> {channel}（{(lanReachable ? "已发现手机，走局域网轮询" : "未发现手机，走公网中继")}）");
        _ = SendAsync(new { kind = MouseProtocol.KindPref, channel });
    }

    /// <summary>上次已发送的通道偏好（去重：只在变化时发送）</summary>
    private string _lastPref = string.Empty;

    /// <summary>
    /// 常驻重连循环。**这个方法永远不会因为异常而退出**（只会在 Stop/Dispose 时返回）——
    /// 跨网触控板完全依赖这条循环存活，它一旦静默终止，用户看到的就是「触控板突然失效、
    /// 重启才好」。真机踩过：网络切换期间中继连续返回 503 约 20 分钟后，循环停摆、
    /// 26 分钟内没有任何日志，而进程本身还活着。
    /// 因此最外层再包一层 while + catch-all：任何未预期异常都记录并继续。
    /// </summary>
    private async Task RunAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                await RunOnceAsync();
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                // 循环体本身崩溃（理论上不该发生）：记录后等一会儿重来，绝不让 Task 结束
                _log($"中继循环异常（将自动重启）：{ex.GetType().Name}: {ex.Message}");
                try
                {
                    await Task.Delay(2000, _cts.Token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    private async Task RunOnceAsync()
    {
        var delayMs = 1000;
        while (!_cts.IsCancellationRequested)
        {
            using var ws = new ClientWebSocket();
            try
            {
                // 2026-12-17：.NET ClientWebSocket 默认按系统 WinINET 代理连接外侧地址，
                // 本机系统代理开启时会把中继连接挂到超时（日志只见「中继断开：... canceled」）。
                // 中继是自有公网直连服务，显式禁用代理，确保房间能连上。
                ws.Options.Proxy = null;
                var url = $"{_relayUri}?room={Uri.EscapeDataString(_room)}&role={MouseProtocol.RolePc}";
                await ws.ConnectAsync(new Uri(url), _cts.Token);
                Volatile.Write(ref _connected, 1);
                _sendWs = ws;
                // 新连接上没有任何偏好声明，必须重置去重标记，否则重连后不会再发 pref
                _lastPref = string.Empty;
                _log($"中继已连接 room={_room}");
                OnConnected?.Invoke();
                delayMs = 1000;
                await ReceiveLoopAsync(ws);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                _log($"中继断开：{ex.Message}");
            }
            finally
            {
                Volatile.Write(ref _connected, 0);
                _sendWs = null;
            }
            try
            {
                await Task.Delay(delayMs, _cts.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            delayMs = Math.Min(delayMs * 2, 5000);
        }
    }

    private async Task ReceiveLoopAsync(ClientWebSocket ws)
    {
        var buffer = new byte[2048];
        var message = new StringBuilder();
        while (ws.State == WebSocketState.Open && !_cts.IsCancellationRequested)
        {
            WebSocketReceiveResult result;
            // 每次接收都套一层「90 秒静默」超时（见 ReceiveTimeout 注释）：
            // 超时说明链路已死，必须主动 Abort + 让外层循环重连，不能无限 await。
            using (var receiveCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token))
            {
                receiveCts.CancelAfter(ReceiveTimeout);
                try
                {
                    result = await ws.ReceiveAsync(buffer, receiveCts.Token);
                }
                catch (OperationCanceledException) when (!_cts.IsCancellationRequested)
                {
                    _log($"中继下行静默 {(int)ReceiveTimeout.TotalSeconds} 秒（连心跳都没到），判定链路已死，主动重建连接");
                    try
                    {
                        ws.Abort();
                    }
                    catch
                    {
                        // Abort 失败不影响外层重建
                    }
                    return;
                }
            }
            _lastInboundUtc = DateTime.UtcNow;
            if (result.MessageType == WebSocketMessageType.Close)
            {
                return;
            }
            if (result.MessageType != WebSocketMessageType.Text)
            {
                continue;
            }
            message.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));
            if (!result.EndOfMessage)
            {
                continue;
            }
            var text = message.ToString();
            message.Clear();
            HandleFrame(ws, text);
        }
    }

    /// <summary>处理中继下行帧：手机指令直接执行，peer 上线时重发通道偏好</summary>
    private void HandleFrame(ClientWebSocket ws, string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (!root.TryGetProperty("kind", out var kindEl) || kindEl.ValueKind != JsonValueKind.String)
            {
                return;
            }
            var kind = kindEl.GetString();
            // FR-59（2026-12-25）：带中继来源标记的帧只按标记分流，绝不回落到旧 phone/pc 路径。
            // 只有中继写入的 _fromRole="webremote" 才交给网页遥控会话；缺 _wid 由会话层拒收。
            if (root.TryGetProperty("_fromRole", out var fromRoleEl))
            {
                if (fromRoleEl.ValueKind == JsonValueKind.String
                    && string.Equals(fromRoleEl.GetString(), WebRemoteService.SourceRole, StringComparison.Ordinal))
                {
                    OnWebRemoteFrame?.Invoke(root);
                }
                return;
            }
            // 网页帧缺来源标记说明不是中继转发，直接丢弃，避免伪造 web_pair/web_resume 等。
            if (kind is not null && kind.StartsWith("web_", StringComparison.Ordinal))
            {
                return;
            }
            if (kind == MouseProtocol.KindHello)
            {
                // 手机刚连上：立即按当前 mDNS 发现状态强制回一次偏好。
                // 这修复了「电脑先连上、pref 早已发完，手机后连上收不到」的时序缺陷——
                // 跨网时手机会一直停在默认通道，指令全丢（真机实测）。
                //
                // 同时记录对端声明的平台与能力（2026-12-06 多平台铺路）：
                // 托盘后续据此选传输路径，例如 iOS 没有 lan-http 能力时直接走云端，
                // 不再靠「试一遍局域网再失败」浪费时间。
                var peerPlatform = root.TryGetProperty(MouseProtocol.FieldPlatform, out var platEl)
                    && platEl.ValueKind == JsonValueKind.String
                    ? platEl.GetString() ?? string.Empty
                    : string.Empty;
                var peerVersion = root.TryGetProperty(MouseProtocol.FieldVersion, out var verEl)
                    && verEl.ValueKind == JsonValueKind.Number
                    ? verEl.GetInt32()
                    : 1;
                var caps = new List<string>();
                if (root.TryGetProperty(MouseProtocol.FieldCaps, out var capsEl)
                    && capsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var one in capsEl.EnumerateArray())
                    {
                        if (one.ValueKind == JsonValueKind.String)
                        {
                            var s = one.GetString();
                            if (!string.IsNullOrWhiteSpace(s)) { caps.Add(s!); }
                        }
                    }
                }
                PeerPlatform = peerPlatform;
                PeerVersion = peerVersion;
                PeerCapabilities = caps.ToArray();
                _log($"[中继] 手机上线 platform={(peerPlatform.Length > 0 ? peerPlatform : "(未声明)")} "
                    + $"v={peerVersion} caps=[{string.Join(",", caps)}]");
                OnPhoneOnline?.Invoke();
                return;
            }
            if (kind == MouseProtocol.KindPeer)
            {                var role = root.TryGetProperty("role", out var roleEl) ? roleEl.GetString() : null;
                var online = root.TryGetProperty("online", out var onlineEl) && onlineEl.ValueKind == JsonValueKind.True;
                if (role == MouseProtocol.RolePhone && online)
                {
                    // 手机上线：新连上的对端不知道当前偏好，必须无条件重发一次
                    OnPhoneOnline?.Invoke();
                }
                return;
            }
            // 云端到达帧（2026-12-01）：手机云端上传成功后推来，通知上层打开云端取件页
            if (kind == MouseProtocol.KindCloud)
            {
                var cloudCount = root.TryGetProperty("count", out var ccEl) && ccEl.ValueKind == JsonValueKind.Number
                    ? ccEl.GetInt32()
                    : 0;
                var firstName = root.TryGetProperty("firstName", out var fnEl) && fnEl.ValueKind == JsonValueKind.String
                    ? fnEl.GetString() ?? string.Empty
                    : string.Empty;
                _log($"[中继] 收到云端到达 count={cloudCount} 首个={(firstName.Length > 0 ? firstName : "(未提供)")}");
                OnCloudArrived?.Invoke(cloudCount, firstName);
                return;
            }
            // 演示遥控帧（手机 → 电脑，2026-11-30）：语义键名交给上层转真实按键
            if (kind == MouseProtocol.KindKey)
            {
                var semantic = root.TryGetProperty("key", out var keyEl) && keyEl.ValueKind == JsonValueKind.String
                    ? keyEl.GetString() ?? string.Empty
                    : string.Empty;
                if (semantic.Length == 0)
                {
                    _log("[中继] 收到 key 帧但缺 key 字段，丢弃");
                    return;
                }
                _log($"[中继] 收到遥控键 key={semantic}");
                OnKey?.Invoke(semantic);
                return;
            }
            // 文字/实时帧推送（方案 A，2026-11-28）：手机主动推来，不依赖托盘能否访问手机 HTTP
            if (kind == MouseProtocol.KindClip)
            {
                // 收到就留痕：排查「手机说发了、电脑说没收到」时必须能区分
                // 「帧没到」与「到了但解析/处理失败」（2026-11-29）。
                // 同时打印 fileIds：跨网时它决定了能否走云端兜底——
                // 为空说明手机没生成分享记录（多为未登录或上传失败），
                // 这时文件只能走局域网，跨网必然失败（2026-12-06 实测定位用）。
                var clip = ParseRelayClip(root);
                if (clip is null)
                {
                    _log("[中继] 收到 clip 帧但解析失败（缺 clipId 或字段非法）");
                    return;
                }
                if (OnClip is null)
                {
                    _log($"[中继] 收到 clip 帧但无处理回调，丢弃 id={clip.Id}");
                    return;
                }
                _log($"[中继] 收到 clip 帧 id={clip.Id} fileDeliver={clip.FileDeliver} "
                    + $"fileIds={(clip.FileIds is null ? 0 : clip.FileIds.Length)}");
                OnClip.Invoke(clip);
                return;
            }
            // 一键回输入框请求（2026-12-21）：房间级独立 kind，不注入文字/按键，也不要求开启遥控配对；
            // 只做回焦点击，执行与回执复用 OnRemoteRequest 的 refocus 分支（回执走 kind=remote/refocus_result）。
            if (kind == MouseProtocol.KindRefocus)
            {
                var refocusHandler = OnRemoteRequest;
                if (refocusHandler is null)
                {
                    _log("[回焦] 收到 refocus 请求但无处理回调，丢弃");
                    return;
                }
                _log("[回焦] 收到中继 refocus 请求");
                refocusHandler.Invoke(MouseProtocol.RemoteActRefocus, string.Empty, string.Empty);
                return;
            }
            // 中继配对请求（2026-12-23）：遥控配对密钥不再只靠 LAN 轮询下发，
            // 手机被切到后台/换网/重开遥控后都能经中继重新取到当前密钥。
            // 安全边界：只回到同一中继房间的 phone 连接，且仅遥控开启时下发；
            // 未开启时回 remote_state，让手机及时进入 S2 而不是干等超时。
            if (kind == MouseProtocol.KindPairReq)
            {
                var pairKey = PairKeyProvider?.Invoke() ?? string.Empty;
                if (pairKey.Length == 64)
                {
                    var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    if (nowMs - _lastPairGrantMs >= 1000)
                    {
                        _lastPairGrantMs = nowMs;
                        SendPairGrant(pairKey, Environment.MachineName);
                        _log("[遥控] 收到中继配对请求，已下发当前配对密钥");
                    }
                }
                else
                {
                    var stateInfo = RemoteStateProvider?.Invoke()
                        ?? (MouseProtocol.RemoteStateOff, string.Empty);
                    SendRemoteState(stateInfo.State, string.Empty);
                    _log("[遥控] 收到中继配对请求，但遥控未开启，已回状态=" + stateInfo.State);
                }
                return;
            }
            // 手机「遥控电脑」页统一帧（2026-12-16）：必须验签通过才执行
            if (kind == MouseProtocol.KindRemote)
            {
                var firstAct = root.TryGetProperty("act", out var factEl) && factEl.ValueKind == JsonValueKind.String
                    ? factEl.GetString() ?? string.Empty
                    : string.Empty;
                // ping 只查询状态、不执行任何本机动作：验签失败也回状态（关开关/未配对/密钥失效时
                // 手机才能进入 S2/S4 而不是干等超时进 S8）。验签通过而电脑状态却是 ok 以外的值，
                // 说明电脑已关闭遥控或已重置密钥——同样直接回真实状态，让手机提示未配对。
                if (firstAct == MouseProtocol.RemoteActPing)
                {
                    var verified = VerifyRemote is not null && VerifyRemote(root);
                    var st = RemoteStateProvider?.Invoke() ?? (MouseProtocol.RemoteStateOff, string.Empty);
                    var state = st.State;
                    if (!verified && state == MouseProtocol.RemoteStateOk)
                    {
                        state = MouseProtocol.RemoteStateUnpaired;
                    }
                    if (verified && state == MouseProtocol.RemoteStateOk)
                    {
                        OnRemoteActive?.Invoke();
                    }
                    SendRemoteState(state, state == MouseProtocol.RemoteStateOk ? st.PcName : string.Empty);
                    return;
                }
                if (VerifyRemote is null || !VerifyRemote(root))
                {
                    _log("[遥控] remote 帧验签失败或未启用，丢弃");
                    return;
                }
                var rActive = root.TryGetProperty("active", out var raEl) && raEl.ValueKind == JsonValueKind.True;
                var rDx = root.TryGetProperty("dx", out var rdxEl) && rdxEl.TryGetInt32(out var rdxv) ? rdxv : 0;
                var rDy = root.TryGetProperty("dy", out var rdyEl) && rdyEl.TryGetInt32(out var rdyv) ? rdyv : 0;
                var rClicks = root.TryGetProperty("clicks", out var rcEl) && rcEl.TryGetInt32(out var rcv) ? rcv : 0;
                var rAct = root.TryGetProperty("act", out var ractEl) && ractEl.ValueKind == JsonValueKind.String
                    ? ractEl.GetString() ?? string.Empty
                    : string.Empty;
                var rText = root.TryGetProperty("text", out var rtextEl) && rtextEl.ValueKind == JsonValueKind.String
                    ? rtextEl.GetString() ?? string.Empty
                    : string.Empty;
                var rKey = root.TryGetProperty("key", out var rkeyEl) && rkeyEl.ValueKind == JsonValueKind.String
                    ? rkeyEl.GetString() ?? string.Empty
                    : string.Empty;
                var rMods = root.TryGetProperty("mods", out var rmodsEl) && rmodsEl.ValueKind == JsonValueKind.String
                    ? rmodsEl.GetString() ?? string.Empty
                    : string.Empty;
                var rScroll = root.TryGetProperty("scroll", out var rscrollEl) && rscrollEl.TryGetInt32(out var rscrollv) ? rscrollv : 0;
                // 端到端时延采样统一在 TrayContext.ExecuteMouseCommand 里做（中继与局域网共用一处），
                // 这里只负责透传 rTs 供其记录；口径为「手机发帧时间戳 → 托盘收到并准备注入」，含双端时钟差。
                var rTs = root.TryGetProperty("ts", out var rtsEl) && rtsEl.TryGetInt64(out var rtsv) ? rtsv : 0;
                // FR-57 控制类动作：只请求数据/切焦点，绝不注入输入；交给托盘在 UI 线程处理并回帧
                // 一键回输入框（2026-12-21）：refocus 同样只执行回焦点击，绝不走文字注入
                if (rAct == MouseProtocol.RemoteActApps || rAct == MouseProtocol.RemoteActFocus
                    || rAct == MouseProtocol.RemoteActRefocus)
                {
                    var handler = OnRemoteRequest;
                    if (handler is null)
                    {
                        _log($"[遥控] 收到 {rAct} 请求但无处理回调，丢弃");
                        return;
                    }
                    handler.Invoke(rAct, rKey, rText);
                    return;
                }
                // 中继路径已在本函数内验签（VerifyRemote），构造时标记 Verified=true
                _onMouse(new RemoteMouse(MouseProtocol.KindRemote, rActive, rDx, rDy, rClicks, rAct, rText, rKey, rMods, rScroll, true, 0, rTs, string.Empty));
                return;
            }
            if (kind is not (MouseProtocol.KindMove or MouseProtocol.KindClick or MouseProtocol.KindActive))
            {
                return;
            }
            // 旧触控板帧同样必须验签（中继房间键只有通道 A，不能只靠房间号防注入）
            if (RequireAuthForLegacy && (VerifyRemote is null || !VerifyRemote(root)))
            {
                _log($"[遥控] {kind} 帧验签失败，丢弃");
                return;
            }
            var active = root.TryGetProperty("active", out var activeEl) && activeEl.ValueKind == JsonValueKind.True;
            var dx = root.TryGetProperty("dx", out var dxEl) && dxEl.TryGetInt32(out var dxv) ? dxv : 0;
            var dy = root.TryGetProperty("dy", out var dyEl) && dyEl.TryGetInt32(out var dyv) ? dyv : 0;
            var clicks = root.TryGetProperty("clicks", out var cEl) && cEl.TryGetInt32(out var cv) ? cv : 0;
            _onMouse(new RemoteMouse(kind!, active, dx, dy, clicks));
        }
        catch (JsonException)
        {
            // 半截/非法帧丢弃，不影响连接
        }
    }

    /// <summary>
    /// 解析手机推来的文字/实时帧（方案 A）。字段缺失按保守默认：
    /// realtime 缺省 false＝按「普通发送」处理，宁可多注入一次也不静默丢字。
    /// 缺 clipId 视为非法帧，返回 null 丢弃（不影响连接）。
    /// </summary>
    private static RelayClip? ParseRelayClip(JsonElement root)
    {
        if (!root.TryGetProperty("clipId", out var idEl) || !idEl.TryGetInt64(out var id))
        {
            return null;
        }
        var text = root.TryGetProperty("text", out var tEl) && tEl.ValueKind == JsonValueKind.String
            ? tEl.GetString() ?? string.Empty
            : string.Empty;
        var enter = root.TryGetProperty("enter", out var eEl) && eEl.ValueKind == JsonValueKind.True;
        var mode = root.TryGetProperty("mode", out var mEl) && mEl.ValueKind == JsonValueKind.String
            ? mEl.GetString() ?? string.Empty
            : string.Empty;
        var fileDeliver = root.TryGetProperty("fileDeliver", out var fEl) && fEl.ValueKind == JsonValueKind.True;
        var realtime = root.TryGetProperty("realtime", out var rEl) && rEl.ValueKind == JsonValueKind.True;
        var names = new List<string>();
        if (root.TryGetProperty("fileNames", out var nEl) && nEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var one in nEl.EnumerateArray())
            {
                if (one.ValueKind == JsonValueKind.String)
                {
                    var s = one.GetString();
                    if (!string.IsNullOrWhiteSpace(s))
                    {
                        names.Add(s!);
                    }
                }
            }
        }
        // 云端分享 id（2026-12-05 跨网根治）：局域网不可达时凭它匿名取件
        var fileIds = new List<string>();
        if (root.TryGetProperty("fileIds", out var idsEl) && idsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var one in idsEl.EnumerateArray())
            {
                if (one.ValueKind == JsonValueKind.String)
                {
                    var s = one.GetString();
                    if (!string.IsNullOrWhiteSpace(s)) { fileIds.Add(s!); }
                }
            }
        }
        return new RelayClip(id, text, enter, mode, fileDeliver, names.ToArray(), realtime, fileIds.ToArray());
    }

    /// <summary>
    /// 经中继下发一帧电脑剪贴板同步（电脑 → 手机，2026-12-16 新增）。
    /// 中继单帧上限 8192 字节（含 JSON 包装），这里按 UTF-8 序列化结果预判，
    /// 超出上限直接返回 false，调用方按失败处理（弹 60 秒节流的失败提示），
    /// 绝不把必然被中继拒绝的大帧发出去。返回 true 只代表已交给发送队列，
    /// 不代表手机最终收到（中继无应用层确认）；调用方按成功记录去重即可。
    /// </summary>
    public bool SendPcSync(long syncId, string text, string pcName, long ts)
    {
        if (!IsConnected || string.IsNullOrEmpty(text))
        {
            return false;
        }
        var frame = new
        {
            kind = MouseProtocol.KindPcSync,
            syncId,
            text,
            pcName = string.IsNullOrWhiteSpace(pcName) ? "电脑" : pcName,
            ts
        };
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(frame));
        if (bytes.Length > 8000)
        {
            _log($"[剪贴板] 文本过长，无法经中继发送 bytes={bytes.Length}（上限 8000）");
            return false;
        }
        _ = SendAsync(frame);
        return true;
    }

    /// <summary>
    /// 经中继向手机回一帧遥控状态（2026-12-16）。断开时静默丢弃：
    /// 手机侧有 10 秒无回执进入重连、最终失败的状态机，不依赖单帧必达。
    /// pcName 为空时不带电脑名，避免未验签的 ping 套出机器名。
    /// </summary>
    public void SendRemoteState(string state, string pcName)
    {
        if (!IsConnected || string.IsNullOrEmpty(state))
        {
            return;
        }
        _ = SendAsync(new
        {
            kind = MouseProtocol.KindRemoteState,
            state,
            pcName = pcName ?? string.Empty,
            ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        });
    }

    /// <summary>
    /// FR-59（2026-12-25）：定向发送一帧到指定网页连接，frame 必须带 toWid。
    /// 未连上、缺 toWid 或超过中继安全上限 8000 字节时直接丢弃并返回 false；
    /// 不打印帧内容（配对/恢复成功帧含会话密钥）。
    /// </summary>
    public bool SendWebFrame(object? frame)
    {
        if (!IsConnected || frame is null)
        {
            return false;
        }
        var bytes = JsonSerializer.SerializeToUtf8Bytes(frame);
        if (bytes.Length > 8000)
        {
            _log($"[网页遥控] 下行帧过大 bytes={bytes.Length}（上限 8000），丢弃");
            return false;
        }
        _ = SendAsync(frame);
        return true;
    }

    /// <summary>中继配对密钥下发（2026-12-23）：仅由 KindPairReq 处理分支调用。</summary>
    private void SendPairGrant(string key, string pcName)
    {
        if (!IsConnected || string.IsNullOrEmpty(key))
        {
            return;
        }
        _ = SendAsync(new
        {
            kind = MouseProtocol.KindPairGrant,
            key,
            pcName = pcName ?? string.Empty,
            ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        });
    }

    /// <summary>最近一次下发配对密钥的时间戳（毫秒），用于防止手机重试刷屏。</summary>
    private long _lastPairGrantMs;

    /// <summary>
    /// 经中继向手机回一帧遥控功能结果（FR-57，2026-12-19）：沿用 kind=remote，act 区分结果类型。
    /// 中继单帧上限 8192 字节：序列化后超 8000 字节直接丢弃并记日志，绝不发送必然被拒的大帧。
    /// </summary>
    public bool SendRemoteReply(string act, string key, string text)
    {
        if (!IsConnected || string.IsNullOrEmpty(act))
        {
            return false;
        }
        var frame = new
        {
            kind = MouseProtocol.KindRemote,
            act,
            key = key ?? string.Empty,
            text = text ?? string.Empty,
            ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(frame);
        if (bytes.Length > 8000)
        {
            _log($"[遥控] 回复帧 {act} 过大 bytes={bytes.Length}（上限 8000），丢弃");
            return false;
        }
        _ = SendAsync(frame);
        return true;
    }

    private async Task SendAsync(object frame)    {
        // 发送互斥：WebSocket 不允许并发 Send
        lock (this)
        {
            _pending = frame;
            _ = DrainSendAsync();
        }
    }

    private object? _pending;
    private bool _sending;

    private async Task DrainSendAsync()
    {
        if (_sending)
        {
            return;
        }
        _sending = true;
        try
        {
            while (true)
            {
                object? frame;
                lock (this)
                {
                    frame = _pending;
                    _pending = null;
                }
                if (frame is null)
                {
                    return;
                }
                // 发送用独立短连接状态检查：这里借由字段持有当前 ws 不便，
                // 简化为失败即弃（pref 类帧会由 peer/重连事件补发，指令帧手机会持续推）
                if (_sendWs is null || _sendWs.State != WebSocketState.Open)
                {
                    return;
                }
                var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(frame));
                await _sendWs.SendAsync(bytes, WebSocketMessageType.Text, true, _cts.Token);
            }
        }
        catch
        {
            // 发送失败静默：下一次重连后事件会补发
        }
        finally
        {
            _sending = false;
        }
    }

    private ClientWebSocket? _sendWs;

    public void Dispose()
    {
        _cts.Cancel();
        try
        {
            _loop?.Wait(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // 取消等待超时不影响退出
        }
        _cts.Dispose();
    }
}
