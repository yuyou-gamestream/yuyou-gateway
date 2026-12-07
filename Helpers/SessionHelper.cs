using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using YuYou.Gateway.Models;

namespace YuYou.Gateway.Helpers;

/// <summary>
/// Owns live sessions and the routing between a viewer's socket and the node that
/// streams it. One session = one (node, target) + one codec stream + **一台设备**
/// 的观众；多个人一起看只能走分享链接（<see cref="TakeOver"/> 说明了这条规矩）。
/// 每个观众在节点上都有自己的 PeerConnection，所以分享观众是真正的多路。
///
/// 会话同时活在两处：这里是内存缓存（几十条，随时可丢），数据库里那份是
/// Gateway 重启之后唯一记得"我在串什么"的东西（HA 前提，协议文档 §10.4）。
/// 每一次状态变化两边都写，读的时候内存优先。
/// </summary>
public sealed class SessionHelper(
    NodeRegistryHelper nodes,
    ViewerRegistryHelper viewers,
    TurnCredentialHelper turn,
    PasswordHelper passwords,
    IServiceScopeFactory scopes,
    ILogger<SessionHelper> log)
{
    private readonly ConcurrentDictionary<string, Session> _sessions = new();

    public Session? Get(string sessionId) => _sessions.TryGetValue(sessionId, out var s) ? s : null;

    public Session[] All => _sessions.Values.ToArray();

    /// <summary>
    /// 这张 Target 上已经有一路会话了吗。
    ///
    /// 判据从"这台机器"降到"(机器, Target)"：一条连接可以同时跑几路，只要各绑
    /// 不同的 Target；但一张独占的 Target（PS5/Xbox 的协议限制）同一时刻只能被
    /// 一路占着。
    /// </summary>
    /// <summary>这个资源上正在跑的那路会话（没有就 null）。</summary>
    public Session? FindByTarget(string nodeId, string targetId)
        => _sessions.Values.FirstOrDefault(s => s.NodeId == nodeId && s.TargetId == targetId
                                                && s.State != SessionState.Stopped);

    public bool IsTargetBusy(string nodeId, string targetId)
        => _sessions.Values.Any(s => s.NodeId == nodeId
                                     && s.TargetId == targetId
                                     && s.State is not (SessionState.Stopped or SessionState.Failed));

    /// <summary>Creates the session on the node and waits for it to be accepted.</summary>
    public async Task<Session> CreateAsync(string ownerUserId, string nodeId, string targetId,
                                           ProfileDto profile, SessionCommands? commands,
                                           string virtualDisplay, CancellationToken ct)
    {
        ErrorWhen(string.IsNullOrWhiteSpace(targetId), 400, "缺少 Target");

        var connection = nodes.Get(nodeId);
        ErrorWhenNull(connection, 409, "节点不在线");

        // Target 的现况只有节点说了算，但"它存在吗、它独占吗"这两个问题在 hello
        // 里已经有答案，先在这里拦一次比让用户等 20 秒再拿到 target.busy 好。
        var targets = connection!.Caps.Targets;
        if (targets.Length > 0)
        {
            var target = targets.FirstOrDefault(t => t.Id == targetId);
            ErrorWhenNull(target, 404, "这张 Target 不存在");

            // 三态里的"不可用"才是拦人的那个。offline 是旧值，留着兼容。
            // idle 一律放行 —— 插件进程没在跑也无所谓，节点会按需把它拉起来。
            ErrorWhen(target!.State is "unavailable" or "offline", 409,
                      string.IsNullOrWhiteSpace(target.StateDetail)
                          ? "Target 不可用"
                          : target.StateDetail);
            ErrorWhen(target.State == "waking", 409, "Target 正在唤醒，稍后再试");
            ErrorWhen(target.State == "linking", 409, "Target 还没绑定，先在 Target 设置里完成绑定");
            ErrorWhen(target.Exclusive && IsTargetBusy(nodeId, targetId), 409,
                      "这张 Target 正在被会话占用");
        }

        var sessionId = Guid.NewGuid().ToString("n");

        // The identity the relay knows the node by is this session id, which is
        // also what its TURN username carries — so reserving the port here makes
        // the address knowable before anyone allocates.
        var session = new Session
        {
            SessionId = sessionId,
            NodeId = nodeId,
            TargetId = targetId,
            OwnerUserId = ownerUserId,
            // 记住"这次要的是什么"，用来判断下一次请求能不能挂到这一路上
            RequestedCodec = profile.Codec ?? "",
            RequestedWidth = profile.Width,
            RequestedHeight = profile.Height,
            RequestedFps = profile.Fps,
        };
        _sessions[session.SessionId] = session;
        _ = PersistAsync(session);

        var request = new SessionCreateData
        {
            SessionId = session.SessionId,
            TargetId = targetId,
            // 选哪块屏是节点自己的事（它取主屏），发起方没什么可挑的。
            Profile = profile,
            Ice = turn.MintIce(session.SessionId),
            SessionToken = passwords.RandomToken(16),
            Commands = commands,
            VirtualDisplay = virtualDisplay,
        };

        // 20 秒：上游握手 + 建流真的慢（PS5 实测 4 秒量级），预算要跟着最慢的
        // 合法路径走，否则用户会在"其实已经串上了"的时候看到一个超时（§9.1）。
        const int budgetSeconds = 20;

        try
        {
            var ack = await connection.RequestAsync("session.create", request,
                                                    TimeSpan.FromSeconds(budgetSeconds), ct);

            // ok lives on the envelope, not inside its data: reading it from the
            // wrong place made a refused session look like a started one.
            if (ack.Ok is false)
            {
                _sessions.TryRemove(session.SessionId, out _);
                session.State = SessionState.Failed;
                _ = PersistAsync(session);

                // 节点说的是"这张 Target 正忙""这个源给不了这个 codec"这种具体
                // 原因。把它压成一句笼统的失败，人就只能盲猜了。
                var (code, message) = NodeError(ack);
                if (code == NodeErrorCodes.ResourceExhausted && string.IsNullOrWhiteSpace(message))
                    message = "这台机器已经跑满它能同时串的路数";

                log.LogWarning("session.create refused by node {NodeId} for target {TargetId}: {Code} {Message}",
                               nodeId, targetId, code, message);

                Error(409, string.IsNullOrWhiteSpace(message) ? "节点拒绝了会话" : message);
            }

            // ack 只说明"收到了"。**必须**等到 session.created（引擎真的起来了）
            // 再返回：前端拿到 start 的响应就会去连 viewer socket，而节点可能还在
            // 起编码器（本机 846 ms，PS5 4 秒量级）。早到的 viewer.join 会被节点
            // 当成"会话不存在"丢掉，然后会话 30 秒后因为"没人看"被回收。
            await session.Ready.Task.WaitAsync(TimeSpan.FromSeconds(budgetSeconds), ct);

            // 节点在起来的过程中把会话结束掉了（引擎起不来、目标离线……）：那不是一个
            // 可以交给前端的会话。节点说了原因就把原因给出去 —— "启动失败"四个字
            // 帮不了任何人。
            ErrorWhenFalse(session.State is SessionState.Connected or SessionState.Streaming,
                           500, string.IsNullOrWhiteSpace(session.FailureReason)
                                    ? "节点没能把这场会话跑起来"
                                    : session.FailureReason);
        }
        catch (Exception ex) when (ex is not SimApi.Exceptions.SimApiException)
        {
            _sessions.TryRemove(session.SessionId, out _);
            log.LogError(ex, "session.create to node {NodeId} failed", nodeId);

            // The node may have started even though the answer never arrived —
            // leaving it streaming would burn a GPU with nobody watching.
            Fire(connection!, "session.stop", new SessionRefRequest { SessionId = session.SessionId },
                 TimeSpan.FromSeconds(5));
            session.State = SessionState.Failed;
            _ = PersistAsync(session);
            Error(500, ex is TimeoutException ? "节点没能在预算内把会话跑起来" : "节点无响应");
        }

        session.State = SessionState.Signaling;
        _ = PersistAsync(session);
        return session;
    }

    // ── The node's own events ─────────────────────────────────────────────────
    //
    // 读到就派发：一条连接上事件是主动推过来的，不再需要谁发个空请求把它们带回来。

    public void OnNodeEnvelope(Envelope envelope)
    {
        if (envelope.Type.StartsWith("signal.", StringComparison.Ordinal))
        {
            _ = RelayToViewerAsync(envelope, CancellationToken.None);
            return;
        }

        ApplyNodeEvent(envelope);
    }

    // ── Viewers ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Mints a viewer without telling the node yet. The offer must not be produced
    /// before the viewer's socket is registered, or the gateway has nowhere to
    /// relay it to and the first offer is lost.
    /// </summary>
    public Viewer NewViewer(string sessionId, ViewerRole role, string userId)
    {
        var session = Get(sessionId);
        ErrorWhenNull(session, 404, "会话不存在");

        var viewerId = "v" + Guid.NewGuid().ToString("n")[..12];

        return new Viewer
        {
            ViewerId = viewerId,
            SessionId = sessionId,
            NodeId = session!.NodeId,
            Role = role,
            UserId = userId,
        };
    }

    /// <summary>
    /// Asks the node to build the PeerConnection for this viewer.
    ///
    /// <paramref name="relayOnly"/> 不传时跟随全局的强制中继配置：运营商限上行时，
    /// 直连从一开始就不可用，所以第一次连接就只走中继，不先试直连。
    /// </summary>
    public async Task NotifyViewerJoinedAsync(Viewer viewer, CancellationToken ct, bool? relayOnly = null)
    {
        // Somebody is watching again: call off the reaper this session queued.
        CancelReap(viewer.SessionId);

        var connection = nodes.Get(viewer.NodeId);
        if (connection is null) return;

        // Gateway 不再预知中继地址：中继是别人的进程，它给哪个 relay 端口只有
        // 分配那一刻才知道。所以 peerAddress 恒为空，双方走标准 ICE 交换
        // candidate（§6.1：空字符串是正常值，不是缺字段）。
        await connection.SendAsync("viewer.join", new ViewerJoinData
        {
            SessionId = viewer.SessionId,
            ViewerId = viewer.ViewerId,
            Role = viewer.Role.ToString().ToLowerInvariant(),
            PeerAddress = "",
            PeerPort = 0,
            Relay = relayOnly ?? turn.Ice.ForceRelay,
            Ice = null,
        }, ct);

        log.LogInformation("viewer {ViewerId}: node will run standard ICE (no preallocated peer address)",
                           viewer.ViewerId);
    }

    /// <summary>
    /// Rebuilds this viewer's connection in the requested mode. Both sides get a
    /// new PeerConnection, because iceTransportPolicy is fixed at construction —
    /// the "switch" is a restart, and the viewer sees a short freeze.
    /// </summary>
    public async Task SwitchPathAsync(Viewer viewer, bool relayOnly, CancellationToken ct)
    {
        await NotifyViewerJoinedAsync(viewer, ct, relayOnly);
    }

    /// <summary>
    /// Ends whatever a machine is streaming, named by that machine. The gateway's
    /// own table is not consulted on purpose: after a restart it is empty while the
    /// node is still streaming, and that is exactly when this is needed.
    /// </summary>
    public async Task StopNodeStreamAsync(string nodeId, string sessionId, CancellationToken ct)
    {
        var connection = nodes.Get(nodeId);
        if (connection is null) return;

        await connection.RequestAsync("session.stop", new SessionRefRequest { SessionId = sessionId },
                                      TimeSpan.FromSeconds(5), ct);
    }

    /// <summary>The viewer's decoder lost a picture and wants the next one whole.</summary>
    public async Task RequestKeyframeAsync(Viewer viewer, CancellationToken ct)
    {
        var connection = nodes.Get(viewer.NodeId);
        if (connection is null) return;

        Fire(connection, "session.keyframe", new SessionRefRequest { SessionId = viewer.SessionId },
             TimeSpan.FromSeconds(1));
    }

    /// <summary>Client → node: SDP answer or ICE candidate.</summary>
    public async Task RelayFromClientAsync(ViewerSocketHelper socket, string type, string? sdp,
                                           string? candidate, string? mid, string channel,
                                           CancellationToken ct)
    {
        var connection = nodes.Get(socket.Viewer.NodeId);
        if (connection is null)
        {
            await socket.SendAsync("ended", new SessionEndedData
            {
                SessionId = socket.Viewer.SessionId,
                Reason = "node_offline",
            }, ct);
            return;
        }

        await connection.SendAsync("signal." + type, new SignalToNodeData
        {
            SessionId = socket.Viewer.SessionId,
            ViewerId = socket.Viewer.ViewerId,
            Channel = channel,
            Sdp = sdp,
            Candidate = candidate,
            Mid = mid,
        }, ct);
    }

    /// <summary>Node → client: offer, answer or ICE. False when the viewer is gone.</summary>
    public async Task<bool> RelayToViewerAsync(Envelope envelope, CancellationToken ct)
    {
        switch (envelope.Type)
        {
            case "signal.offer":
            case "signal.answer":
            {
                var data = envelope.As<SdpData>();
                if (data is null) return false;
                var socket = viewers.Get(data.ViewerId);
                if (socket is null) return false;
                await socket.SendAsync("sdp", new ClientSdpData { Channel = data.Channel, Sdp = data.Sdp }, ct);
                return true;
            }
            case "signal.ice":
            {
                var data = envelope.As<SignalIceData>();
                if (data is null) return false;
                var socket = viewers.Get(data.ViewerId);
                if (socket is null) return false;
                await socket.SendAsync("ice", new ClientIceData { Channel = data.Channel, Candidate = data.Candidate, Mid = data.Mid }, ct);
                return true;
            }
            default:
                return false;
        }
    }

    /// <summary>Applies a node event to the session it names.</summary>
    public void ApplyNodeEvent(Envelope envelope)
    {
        switch (envelope.Type)
        {
            case "session.created":
            {
                var data = envelope.As<SessionCreatedData>();
                if (data is null || !_sessions.TryGetValue(data.SessionId, out var session)) return;
                session.State = SessionState.Connected;
                session.Codec = data.Negotiated.Codec;
                session.Encoder = data.Negotiated.Encoder;
                session.Route = data.Negotiated.Route;
                session.Width = data.Negotiated.Width;
                session.Height = data.Negotiated.Height;
                session.Fps = data.Negotiated.Fps;
                _ = PersistAsync(session);

                // 引擎起来了：等在这里的 `sessions/start` 可以返回了。
                session.Ready.TrySetResult(true);

                log.LogInformation(
                    "session {SessionId} on {TargetId}: {Codec} {Width}x{Height}@{Fps} via {Encoder} ({Mode} {Route}, {StartupMs} ms)",
                    session.SessionId, session.TargetId, session.Codec, session.Width, session.Height,
                    session.Fps, session.Encoder, data.Negotiated.Mode, session.Route,
                    data.Negotiated.StartupMs);
                return;
            }
            case "session.stats":
            {
                var data = envelope.As<SessionStatsData>();
                if (data is null || !_sessions.TryGetValue(data.SessionId, out var session)) return;
                session.State = SessionState.Streaming;
                _ = PersistAsync(session);
                return;
            }
            case "session.ended":
            {
                var data = envelope.As<SessionEndedData>();
                if (data is null) return;
                if (data.Err is not null)
                    log.LogWarning("session {SessionId} failed: {Code} — {Msg}",
                        data.SessionId, data.Err.Code, data.Err.Msg);
                if (_sessions.TryGetValue(data.SessionId, out var session))
                {
                    session.State = SessionState.Stopped;
                    // 节点给的原因（插件起不来的那个具体理由）留着，等着的 start 要拿它回话。
                    if (data.Err is not null)
                        session.FailureReason = string.IsNullOrWhiteSpace(data.Err.Msg)
                            ? data.Err.Code
                            : data.Err.Msg;
                    // 还没起来就结束了（比如节点起编码器失败）：别让等着的 start 挂满预算。
                    session.Ready.TrySetResult(false);
                    _ = PersistAsync(session);
                }

                EndViewers(data.SessionId, data.Reason);
                _sessions.TryRemove(data.SessionId, out _);
                return;
            }
            case "viewer.closed":
            {
                // Node 侧的 PeerConnection 挂了：它能踢人，这里跟着把人踢掉（§8）。
                var data = envelope.As<ViewerClosedData>();
                if (data is null) return;
                viewers.Remove(data.ViewerId);
                return;
            }
        }
    }

    /// <summary>Ends every viewer socket of a session and forgets it.</summary>
    public void EndViewers(string sessionId, string reason)
    {
        foreach (var socket in viewers.ForSession(sessionId))
        {
            _ = socket.SendAsync("ended", new SessionEndedData { SessionId = sessionId, Reason = reason });
            _ = socket.CloseAsync(reason);
            viewers.Remove(socket.Viewer.ViewerId);
        }
    }

    /// <summary>
    /// 一台设备就够了：新观众上来，同一路会话上**其他设备**的观众下线。
    ///
    /// "加入"这个词在这里是错的——那张卡代表一台机器，两个人同时看它既没有意义
    /// （键鼠会互相打架），也不是部署者想要的样子。要多人看，走分享链接：
    /// 分享观众（<see cref="Viewer.IsShare"/>）不参与接管，他们本来就是另一路。
    ///
    /// 被顶掉的那台会先收到 `taken_over`，再被关 socket；关 socket 的收尾会照常
    /// 告诉 node `viewer.closed`，那条 PeerConnection 也随之拆掉。
    /// </summary>
    public void TakeOver(string sessionId, Viewer newcomer)
    {
        // 分享进来的观众不顶人：他自己就是"多流"的那一路。
        if (newcomer.IsShare) return;

        foreach (var socket in viewers.ForSession(sessionId))
        {
            if (socket.Viewer.ViewerId == newcomer.ViewerId) continue;
            if (socket.Viewer.IsShare) continue;

            _ = socket.SendAsync("taken_over", new ViewerTakenOverData
            {
                SessionId = sessionId,
                ViewerId = socket.Viewer.ViewerId,
            });
            _ = socket.CloseAsync("taken_over");
            viewers.Remove(socket.Viewer.ViewerId);

            log.LogInformation("viewer {ViewerId} on {SessionId}: taken over by {NewViewerId}",
                               socket.Viewer.ViewerId, sessionId, newcomer.ViewerId);
        }
    }

    public async Task EndAsync(string sessionId, string reason, CancellationToken ct)
    {
        if (!_sessions.TryRemove(sessionId, out var session)) return;
        session.State = SessionState.Stopped;
        _ = PersistAsync(session);
        EndViewers(sessionId, reason);

        var connection = nodes.Get(session.NodeId);
        if (connection is not null)
            Fire(connection, "session.stop", new SessionRefRequest { SessionId = sessionId },
                 TimeSpan.FromSeconds(5));
    }

    /// <summary>A node going away takes its sessions with it.</summary>
    public void OnNodeLost(string nodeId)
    {
        foreach (var session in _sessions.Values.Where(s => s.NodeId == nodeId))
        {
            session.State = SessionState.Failed;
            _ = PersistAsync(session);

            EndViewers(session.SessionId, "node_lost");
            _sessions.TryRemove(session.SessionId, out _);
        }
    }

    // ── Sessions nobody watches ───────────────────────────────────────────────
    //
    // A viewer that goes away (a closed tab, a reload, a lost browser) used to
    // leave the node streaming for nobody and the Target marked busy for ever.
    // The last viewer out starts a grace period: long enough for a reload to
    // rejoin, short enough that a forgotten tab does not heat the GPU.

    private static readonly TimeSpan ReapGrace = TimeSpan.FromSeconds(15);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _reapers = new();

    /// <summary>Called when a viewer's socket closes. Starts the grace period if it was the last.</summary>
    public void OnViewerLeft(string sessionId)
    {
        if (viewers.ForSession(sessionId).Length > 0) return;

        // A live share keeps the session standing: whoever holds the link may open
        // it a minute or an hour from now, and the node should still be streaming.
        var session = Get(sessionId);
        if (session is not null && session.KeepAliveUntil > DateTime.UtcNow)
        {
            log.LogInformation("session {SessionId}: last viewer left, kept alive by a share until {Until:u}",
                               sessionId, session.KeepAliveUntil);
            return;
        }

        var cts = new CancellationTokenSource();
        if (!_reapers.TryAdd(sessionId, cts)) return;

        log.LogInformation("session {SessionId}: last viewer left, ending in {Seconds}s unless someone rejoins",
                           sessionId, ReapGrace.TotalSeconds);

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(ReapGrace, cts.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            _reapers.TryRemove(sessionId, out _);
            if (viewers.ForSession(sessionId).Length == 0)
                await EndAsync(sessionId, "no_viewers", CancellationToken.None);
        });
    }

    public void CancelReap(string sessionId)
    {
        if (_reapers.TryRemove(sessionId, out var cts)) cts.Cancel();
    }

    /// <summary>
    /// Pins a session open until <paramref name="until"/>: a share link is out
    /// there, so the owner closing the tab must not end what a guest is about to
    /// open. Passing a past time gives the normal reaping back.
    ///
    /// The node is told as well — it has its own "nobody watched for 30 seconds"
    /// reaper, and it is the one that would otherwise stop streaming while the
    /// link is still in somebody's chat. The row is stamped too, so a restart
    /// does not resurrect a session nobody holds a link for.
    /// </summary>
    public async Task KeepAliveAsync(string sessionId, DateTime until, CancellationToken ct)
    {
        var session = Get(sessionId);
        if (session is null) return;

        session.KeepAliveUntil = until;
        _ = PersistAsync(session);

        if (until > DateTime.UtcNow)
        {
            CancelReap(sessionId);
        }
        else if (viewers.ForSession(sessionId).Length == 0)
        {
            // 没有有效分享了：如果此刻也没人看，就按正常规则把它收掉。
            OnViewerLeft(sessionId);
        }

        var connection = nodes.Get(session.NodeId);
        if (connection is null) return;

        Fire(connection, "session.keepalive", new SessionKeepAliveRequest
        {
            SessionId = sessionId,
            Until = until > DateTime.UtcNow
                ? new DateTimeOffset(until.ToUniversalTime()).ToUnixTimeSeconds()
                : 0,
        }, TimeSpan.FromSeconds(1));
    }

    // ── 重启之后 ──────────────────────────────────────────────────────────────

    /// <summary>
    /// 给 hello 用的 resume 列表：Node 说它还在串的那几路就留，其余一律收掉。
    ///
    /// 判据只能是 hello（Node 是唯一知道"现在真的在串什么"的一方）。数据库里那条
    /// 记录负责告诉我们"这一路是谁的、开在哪张 Target 上"；对不上的一律 stop，
    /// 让 Node 发 session.ended{reason:"orphaned"}。
    /// </summary>
    public async Task<ResumeDto?> BuildResumeAsync(string nodeId, TargetDto[] targets,
                                                   CancellationToken ct)
    {
        // 节点自报的"正在串"的会话 → 它绑的那张 Target。
        var live = targets
            .Where(t => !string.IsNullOrEmpty(t.SessionId))
            .ToDictionary(t => t.SessionId, t => t.Id);

        var resume = new List<ResumeSessionDto>();

        foreach (var (sessionId, targetId) in live)
        {
            // 内存里可能已经没有它了（Gateway 刚重启）：按节点说的话接管回来，
            // 这样观众仍然能 join 进这一路。
            if (!_sessions.ContainsKey(sessionId))
            {
                _sessions[sessionId] = new Session
                {
                    SessionId = sessionId,
                    NodeId = nodeId,
                    TargetId = targetId,
                    State = SessionState.Signaling,
                };
            }

            resume.Add(new ResumeSessionDto { SessionId = sessionId, TargetId = targetId, Action = "keep" });
        }

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<YuyouDb>();
        var rows = await db.Sessions
            .Where(s => s.NodeId == nodeId && s.State != "stopped" && s.State != "failed")
            .ToArrayAsync(ct);

        foreach (var row in rows)
        {
            if (live.ContainsKey(row.SessionId)) continue;

            // 库里有、节点说没有：这一路已经不存在了，让它收干净。
            resume.Add(new ResumeSessionDto
            {
                SessionId = row.SessionId,
                TargetId = row.TargetId,
                Action = "stop",
            });
        }

        return resume.Count == 0 ? null : new ResumeDto { Sessions = resume.ToArray() };
    }

    // ── 落库 ──────────────────────────────────────────────────────────────────

    /// <summary>写完就忘：落库失败不该让一串一帧都发不出去，日志里有痕迹就够。</summary>
    private async Task PersistAsync(Session session)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<YuyouDb>();

            var row = await db.Sessions.FirstOrDefaultAsync(s => s.SessionId == session.SessionId);
            if (row is null)
            {
                row = new SessionEntity { SessionId = session.SessionId };
                db.Sessions.Add(row);
            }

            row.NodeId = session.NodeId;
            row.TargetId = session.TargetId;
            row.OwnerUserId = session.OwnerUserId;
            row.State = session.State.ToString().ToLowerInvariant();
            row.Codec = session.Codec;
            row.Encoder = session.Encoder;
            row.Route = session.Route;
            row.Width = session.Width;
            row.Height = session.Height;
            row.Fps = session.Fps;
            row.KeepAliveUntil = session.KeepAliveUntil;

            await db.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            log.LogWarning("session {SessionId}: cannot persist state {State}: {Message}",
                           session.SessionId, session.State, ex.Message);
        }
    }

    /// <summary>
    /// 一条带 id 的请求，但没人等它的应答。
    ///
    /// 协议里 session.stop / tune / keyframe / keepalive 都是请求（§A.1），必须带 id
    /// —— 缺 id 的会被节点当作事件忽略，而"停不掉的会话"就是这样来的。但持有
    /// viewer socket 的线程也不该为一个关键帧等一个往返，所以发出去、不管结果。
    /// </summary>
    private static void Fire(INodeConnection connection, string type, object? data, TimeSpan timeout)
    {
        _ = Task.Run(async () =>
        {
            try { await connection.RequestAsync(type, data, timeout, CancellationToken.None); }
            catch { /* 连接自己会判死；这里没有人在等 */ }
        });
    }

    /// <summary>The code and message a node put on a refusal, so it can be passed on.</summary>
    private static (string Code, string Message) NodeError(Envelope ack)
    {
        // The node puts the refusal beside `data`, not inside it.
        if (ack.Err is not { ValueKind: System.Text.Json.JsonValueKind.Object } err) return ("", "");

        var code = err.TryGetProperty("code", out var c) ? c.GetString() ?? "" : "";
        var message = err.TryGetProperty("msg", out var m) ? m.GetString() ?? "" : "";
        return (code, message);
    }
}


