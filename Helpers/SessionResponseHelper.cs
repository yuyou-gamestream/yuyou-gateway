using YuYou.Gateway.Models;

namespace YuYou.Gateway.Helpers;

/// <summary>
/// The one place that turns a viewer into the JSON a browser needs to start a
/// stream: ticket, ICE servers, socket address and what the node actually
/// negotiated. The owner's start/join and a guest's share redemption all go
/// through here — the only difference is who the viewer is.
/// </summary>
public sealed class SessionResponseHelper(
    TicketHelper tickets,
    TurnCredentialHelper turn,
    SessionHelper sessions,
    IConfiguration configuration,
    IHttpContextAccessor http)
{
    public Task<StartSessionResponse> BuildAsync(Viewer viewer, CancellationToken ct)
    {
        var ticket = tickets.Issue(new TicketGrant(viewer.UserId, viewer.SessionId, viewer.Role,
                                                   viewer.ViewerId));
        var publicUrl = PublicBaseUrl();
        var session = sessions.Get(viewer.SessionId);

        return Task.FromResult(new StartSessionResponse
        {
            SessionId = viewer.SessionId,
            TargetId = session?.TargetId ?? "",
            ViewerId = viewer.ViewerId,
            Role = viewer.Role == ViewerRole.Viewer ? "viewer" : "full",
            // 两个形状同时给：Turn 是浏览器那条老契约（这次不动），Ice 是协议里的
            // 新形状，前端可以任选其一。
            Turn = turn.MintTurn(viewer.ViewerId),
            Ice = turn.MintIce(viewer.ViewerId),
            WsUrl = $"{publicUrl}/ws/client?ticket={ticket}",

            // 节点可能改了编码格式（GPU 没有 AV1 就退到 HEVC/H.264），页面
            // 必须按它真正用的那个建解码器，否则第一帧就解不出来。
            Codec = session?.Codec ?? "",
            Encoder = session?.Encoder ?? "",
            Width = session?.Width ?? 0,
            Height = session?.Height ?? 0,
            Fps = session?.Fps ?? 0,
        });
    }

    /// <summary>
    /// 下发 ws 地址时用的前缀。
    ///
    /// 配了 <c>Gateway:PublicUrl</c> 就用它（反代/跨机器部署，对外地址和监听地址不同）；
    /// 没配就从这次请求推断。**不能留空**：留空会变成相对路径 <c>/ws/client?...</c>，
    /// 而浏览器解析相对地址用的是页面地址——开发时页面在 5173、网关在 5141，
    /// 那条 socket 会连到 vite 上，永远连不上。
    /// </summary>
    private string PublicBaseUrl()
    {
        var configured = configuration["Gateway:PublicUrl"]?.TrimEnd('/');
        if (!string.IsNullOrWhiteSpace(configured)) return configured;

        var request = http.HttpContext?.Request;
        return request is null ? "" : $"{request.Scheme}://{request.Host}";
    }
}
