using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace YuYou.Gateway;

internal static class WsUtil
{
    public const int MaxMessageBytes = 256 * 1024;

    /// <summary>
    /// Reads one whole message. WebSocket frames are not messages: SDP routinely
    /// arrives split across several frames, and assuming one receive = one
    /// message is the classic way to lose every second offer.
    /// </summary>
    public static async Task<string?> ReceiveTextAsync(WebSocket socket, CancellationToken ct)
    {
        var buffer = new byte[8192];
        var builder = new MemoryStream();

        while (true)
        {
            var result = await socket.ReceiveAsync(buffer, ct);
            if (result.MessageType == WebSocketMessageType.Close) return null;
            if (result.MessageType != WebSocketMessageType.Text) continue;

            builder.Write(buffer, 0, result.Count);
            if (builder.Length > MaxMessageBytes) return null;

            if (result.EndOfMessage)
                return Encoding.UTF8.GetString(builder.GetBuffer(), 0, (int)builder.Length);
        }
    }

    public static Envelope? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        try
        {
            return JsonSerializer.Deserialize<Envelope>(text, EnvelopeExtensions.Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

// ── /ws/client ────────────────────────────────────────────────────────────────
//
// 观众那条 socket：浏览器带着 ticket 连上来，信令按 viewerId 双向转给 Node。
// Node 那条连接是反方向的（它主动拨进来），在 /ws/node，见本文件末尾的 NodeSocket。

internal static class ClientSocket
{
    public static async Task HandleAsync(HttpContext http)
    {
        if (!http.WebSockets.IsWebSocketRequest)
        {
            http.Response.StatusCode = (int)HttpStatusCode.BadRequest;
            return;
        }

        var logger = http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("client-ws");
        var tickets = http.RequestServices.GetRequiredService<TicketHelper>();
        var sessions = http.RequestServices.GetRequiredService<SessionHelper>();
        var viewers = http.RequestServices.GetRequiredService<ViewerRegistryHelper>();
        var turn = http.RequestServices.GetRequiredService<TurnCredentialHelper>();

        var grant = tickets.Redeem(http.Request.Query["ticket"].ToString());
        if (grant is null)
        {
            http.Response.StatusCode = (int)HttpStatusCode.Unauthorized;
            return;
        }

        var session = sessions.Get(grant.SessionId);
        if (session is null)
        {
            http.Response.StatusCode = (int)HttpStatusCode.NotFound;
            return;
        }

        using var socket = await http.WebSockets.AcceptWebSocketAsync();

        // The viewer exists before the node is told about it, and its socket is
        // registered before the offer can come back — otherwise the first offer
        // arrives with nowhere to go and the connection never starts.
        var viewer = new Viewer
        {
            ViewerId = grant.ViewerId,
            SessionId = grant.SessionId,
            NodeId = session.NodeId,
            Role = grant.Role,
            UserId = grant.UserId,
        };

        var viewerSocket = new ViewerSocketHelper(socket, viewer);
        viewers.Add(viewerSocket);

        // 这台机器现在归这个观众：同一会话上其他设备的观众下线（分享的不动）。
        // 放在 `assigned` 之前、socket 已经登记之后——新的一路已经开始，旧的才让位。
        sessions.TakeOver(session.SessionId, viewer);

        // Gateway 不预知中继地址（中继是别人的进程，relay 端口只有分配那一刻才确定），
        // 所以 peerAddress 恒为空、双方走标准 ICE 交换 candidate（§6.1：空字符串是
        // 正常值，不是缺字段）。
        await viewerSocket.SendAsync("assigned", new AssignedData
        {
            SessionId = session.SessionId,
            NodeId = viewer.NodeId,
            TargetId = session.TargetId,
            ViewerId = viewer.ViewerId,
            Role = viewer.Role.ToString().ToLowerInvariant(),
            Turn = turn.MintTurn(viewer.ViewerId),
            Ice = turn.MintIce(viewer.ViewerId),
            PeerAddress = "",
            PeerPort = 0,
        }, http.RequestAborted);

        await sessions.NotifyViewerJoinedAsync(viewer, http.RequestAborted);

        logger.LogInformation("viewer {ViewerId} joined {SessionId} as {Role}", viewer.ViewerId,
                              session.SessionId, viewer.Role);

        try
        {
            while (socket.State == WebSocketState.Open && !http.RequestAborted.IsCancellationRequested)
            {
                var text = await WsUtil.ReceiveTextAsync(socket, http.RequestAborted);
                if (text is null) break;

                var envelope = WsUtil.Parse(text);
                if (envelope is null) continue;

                switch (envelope.Type)
                {
                    case "sdp":
                    {
                        var sdp = envelope.As<ClientSdpData>();
                        await sessions.RelayFromClientAsync(viewerSocket, "answer",
                            sdp?.Sdp, null, null, sdp?.Channel ?? "media", http.RequestAborted);
                        break;
                    }
                    case "ice":
                    {
                        var ice = envelope.As<ClientIceData>();
                        await sessions.RelayFromClientAsync(viewerSocket, "ice", null,
                            ice?.Candidate, ice?.Mid, ice?.Channel ?? "media", http.RequestAborted);
                        break;
                    }
                    case "ping":
                        await viewerSocket.SendAsync("pong", new { }, http.RequestAborted);
                        break;
                    case "keyframe":
                        await sessions.RequestKeyframeAsync(viewer, http.RequestAborted);
                        break;
                    case "path":
                        await sessions.SwitchPathAsync(viewer,
                            envelope.As<ClientPathData>()?.Relay ?? false,
                            http.RequestAborted);
                        break;
                    default:
                        logger.LogDebug("client {ViewerId}: unhandled {Type}", viewer.ViewerId, envelope.Type);
                        break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
        catch (WebSocketException ex)
        {
            logger.LogInformation("viewer {ViewerId} socket closed: {Reason}", viewer.ViewerId, ex.Message);
        }
        finally
        {
            viewers.Remove(viewer.ViewerId);

            var connection = http.RequestServices.GetRequiredService<NodeRegistryHelper>().Get(viewer.NodeId);
            if (connection is not null)
                await connection.SendAsync("viewer.closed", new ViewerClosedData
                {
                    SessionId = viewer.SessionId,
                    ViewerId = viewer.ViewerId,
                }, CancellationToken.None);

            logger.LogInformation("viewer {ViewerId} left {SessionId}", viewer.ViewerId, viewer.SessionId);

            // Nobody left to send to: the session winds down on its own.
            sessions.OnViewerLeft(viewer.SessionId);
        }
    }
}

// ── /ws/node ──────────────────────────────────────────────────────────────────
//
// Node 主动拨进来的那条控制连接。Node 零入站：没有监听端口，防火墙只需要放行
// 出站 TCP，所以这条 socket 就是 Gateway 对一台机器的全部通道。
//
// 认证在升级**之前**做：token 不对就直接 401。拒绝不要先 101 再关 —— 状态码对
// Node 来说比"升级成功后 close 1008"好诊断一个量级（§2）。

internal static class NodeSocket
{
    /// <summary>本协议版本说的子协议。可选：Node 不带也照样接。</summary>
    public const string SubProtocol = "yuyou.node.v1";

    /// <summary>反代吞掉 Authorization 时的退路：token 塞在子协议列表里，仍在 header 里，不进访问日志。</summary>
    private const string TokenProtocolPrefix = "token.";

    private static readonly string GatewayVersion =
        typeof(NodeSocket).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    public static async Task HandleAsync(HttpContext http)
    {
        if (!http.WebSockets.IsWebSocketRequest)
        {
            http.Response.StatusCode = (int)HttpStatusCode.BadRequest;
            return;
        }

        var logger = http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("node-ws");
        var registry = http.RequestServices.GetRequiredService<NodeRegistryHelper>();
        var sessions = http.RequestServices.GetRequiredService<SessionHelper>();

        var offered = http.WebSockets.WebSocketRequestedProtocols;
        var token = ReadToken(http, offered);

        // 所有节点共用一个准入 token，所以"哪台机器"靠它自己报的稳定 id（§1）。
        // 这个 id 是节点第一次启动时生成、写进自己的 node.json 的。
        var nodeKey = http.Request.Headers["X-Node-Id"].ToString().Trim();

        var node = await registry.AuthenticateAsync(token, nodeKey, http.RequestAborted);
        if (node is null)
        {
            logger.LogWarning("node ws rejected from {Remote}: {Reason}",
                              http.Connection.RemoteIpAddress,
                              string.IsNullOrEmpty(token) ? "no token"
                                  : string.IsNullOrEmpty(nodeKey) ? "no X-Node-Id header"
                                  : "token or node id rejected");

            http.Response.StatusCode = (int)HttpStatusCode.Unauthorized;
            http.Response.ContentType = "application/json";
            // 用和 WS 通道同一个信封生成器，别手拼 JSON：花括号在 C# 插值字符串里
            // 要写成 {{ }}，数错一个就是一个解析不了的响应体。
            await http.Response.WriteAsync(
                ((string?)null).Err(NodeErrorCodes.TokenInvalid, "token 不对"));
            return;
        }

        var accepted = offered.FirstOrDefault(protocol => protocol == SubProtocol);
        using var socket = accepted is null
            ? await http.WebSockets.AcceptWebSocketAsync()
            : await http.WebSockets.AcceptWebSocketAsync(accepted);

        var remoteIp = http.Connection.RemoteIpAddress?.MapToIPv4().ToString() ?? "";
        var connection = new NodeWsConnection(
            socket, node.Id, true,
            http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("node:" + node.Id),
            remoteIp)
        {
            GatewayVersion = GatewayVersion,
            // Gateway 自己重启过时，"我在串什么"只有数据库记得。
            ResumeProvider = (targets, ct) => sessions.BuildResumeAsync(node.Id, targets, ct),
        };

        // Attach 之后这条连接就是"该节点在线"的定义；同一节点已有连接会被顶掉。
        registry.Attach(connection);
        logger.LogInformation("node {NodeId} connected from {Remote}", node.Id, http.Connection.RemoteIpAddress);

        await connection.RunAsync(http.RequestAborted);
        logger.LogInformation("node {NodeId} socket finished", node.Id);
    }

    /// <summary>
    /// <c>Token</c> 请求头优先（老的 <c>Authorization: Bearer</c> 也认）；被反代吞掉时退回 Sec-WebSocket-Protocol 里的
    /// <c>token.&lt;base64url&gt;</c>；<c>?token=</c> 只允许本机调试。
    /// </summary>
    private static string ReadToken(HttpContext http, IList<string> offeredProtocols)
    {
        // Token 请求头是正式约定（和 SimApi 的 HTTP 接口同一个头）；Bearer 是老版本
        // 节点的写法，继续认。
        var header = http.Request.Headers["Token"].ToString();
        if (string.IsNullOrWhiteSpace(header))
        {
            var bearer = http.Request.Headers.Authorization.ToString();
            if (bearer.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                header = bearer["Bearer ".Length..];
        }

        header = header.Trim();
        if (header.Length > 0) return header;

        foreach (var protocol in offeredProtocols)
        {
            if (!protocol.StartsWith(TokenProtocolPrefix, StringComparison.Ordinal)) continue;

            var encoded = protocol[TokenProtocolPrefix.Length..];
            try
            {
                var padded = encoded.Replace('-', '+').Replace('_', '/');
                padded = padded.PadRight(padded.Length + (4 - padded.Length % 4) % 4, '=');
                return Encoding.UTF8.GetString(Convert.FromBase64String(padded));
            }
            catch (FormatException)
            {
                return "";
            }
        }

        var query = http.Request.Query["token"].ToString();
        if (query.Length > 0 && http.Connection.RemoteIpAddress is { } remote && IPAddress.IsLoopback(remote))
            return query;

        return "";
    }
}


