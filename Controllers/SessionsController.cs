using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SimApi.Attributes;
using SimApi.Communications;
using SimApi.Controllers;

namespace YuYou.Gateway.Controllers;

[Route("api/sessions")]
[SimApiAuth]
public class SessionsController(
    YuyouDb db,
    SessionHelper sessions,
    SessionResponseHelper responses) : GatewayControllerBase
{
    /// <summary>Which Targets are streaming right now, so a page can show it and end one.</summary>
    [HttpPost("active")]
    [SimApiDoc("会话", "正在串流的机器")]
    public ActiveSessionItem[] Active()
    {
        var names = db.Nodes.ToDictionary(n => n.Id, n => n.Hostname);

        return sessions.All
            .Where(s => s.State is not (SessionState.Stopped or SessionState.Failed))
            .Select(s => new ActiveSessionItem
            {
                SessionId = s.SessionId,
                NodeId = s.NodeId,
                NodeName = names.GetValueOrDefault(s.NodeId, ""),
                TargetId = s.TargetId,
                State = s.State.ToString().ToLowerInvariant(),
                StartedAt = s.CreatedAt,
            })
            .ToArray();
    }

    /// <summary>Starts a session on one Target and returns the ticket the socket needs.</summary>
    [HttpPost("start")]
    [SimApiDoc("会话", "开始串流")]
    public async Task<StartSessionResponse> Start([FromBody] StartSessionRequest request)
    {
        var userId = LoginInfo.Id;

        ErrorWhen(string.IsNullOrWhiteSpace(request.TargetId), 400, "缺少 Target");

        // 卡片上只有 targetId（每台机器都有 pc/fake，同一个 id 会在多台机器上重名），
        // 所以节点由 Targets 表反查，前端不必携带。
        if (string.IsNullOrWhiteSpace(request.NodeId))
        {
            var row = db.Targets.FirstOrDefault(t => t.Id == request.TargetId);
            ErrorWhenNull(row, 404, $"没有资源 {request.TargetId}");
            request.NodeId = row!.NodeId;
            request.TargetId = row.Target;   // 下发给节点的是它自己的 target id
        }

        var node = db.Nodes.Find(request.NodeId);
        ErrorWhenNull(node, 404, "节点不存在");

        var role = ViewerRole.Full;
        if (!IsAdmin)
        {
            // 授权是按资源给的：光有节点不够，还得有这一张 Target。
            // 空 TargetId 是迁移前的节点级授权，覆盖该节点的所有资源。
            var permission = db.Permissions.FirstOrDefault(p => p.UserId == userId
                                                                && p.NodeId == node.Id
                                                                && (p.TargetId == "" ||
                                                                    p.TargetId == request.TargetId));
            ErrorWhenNull(permission, 403, "无权使用该资源");
            // 只有两档；旧数据里的 1/2 一律按控制算。
            role = permission!.MaxRole == ViewerRole.Viewer ? ViewerRole.Viewer : ViewerRole.Full;
        }

        var profile = new ProfileDto
        {
            Codec = request.Codec ?? "hevc",
            Fps = request.Fps ?? 0,
            MaxBitrateKbps = request.BitrateKbps ?? 20000,
            Hdr = request.Hdr ?? false,
            Width = request.Width ?? 0,
            Height = request.Height ?? 0,
        };

        // 这张 Target 上已经有一路是我开的：参数一样就挂上去，而不是让节点再开
        // 一路 —— 独占的 Target（PS5/Xbox）只会回 target.busy。分享链接保活的那
        // 一路也走这里。
        //
        // 参数不一样就**不能**沿用：用户在面板上改了编码或分辨率再点一次，想看的
        // 是新参数下的画面。静默复用旧会话的表现是"改了设置毫无反应"，比多等几秒
        // 重新协商糟糕得多。
        var mine = sessions.All.FirstOrDefault(s => s.NodeId == node.Id
                                                    && s.TargetId == request.TargetId
                                                    && s.OwnerUserId == userId
                                                    && s.State is not (SessionState.Stopped or SessionState.Failed));
        if (mine is not null)
        {
            if (SameShape(mine, profile))
                return await responses.BuildAsync(sessions.NewViewer(mine.SessionId, role, userId),
                                                  HttpContext.RequestAborted);

            await sessions.EndAsync(mine.SessionId, "replaced_by_new_profile", HttpContext.RequestAborted);
        }

        var session = await sessions.CreateAsync(userId, node.Id, request.TargetId, profile,
                                                new SessionCommands
                                                {
                                                    Start = request.StartCommand ?? "",
                                                    Stop = request.StopCommand ?? "",
                                                },
                                                request.VirtualDisplay ?? "off",
                                                HttpContext.RequestAborted);

        return await responses.BuildAsync(sessions.NewViewer(session.SessionId, role, userId),
                                          HttpContext.RequestAborted);
    }

    /// <summary>Joins an existing session (the owner coming back, or an admin).</summary>
    [HttpPost("join")]
    [SimApiDoc("会话", "加入会话")]
    public async Task<StartSessionResponse> Join([FromBody] SimApiStringIdOnlyRequest request)
    {
        // 卡片只带网关 Id：先当成会话 id 试，不是就按 targetId 找这个资源上
        // 正在跑的那一路。这样三个动作（图 / 发起 / 加入）都只依赖一个 id。
        var session = sessions.Get(request.Id);

        if (session is null)
        {
            var row = await db.Targets.FirstOrDefaultAsync(t => t.Id == request.Id);
            ErrorWhenNull(row, 404, "资源不存在");
            session = sessions.FindByTarget(row!.NodeId, row.Target);
        }

        ErrorWhenNull(session, 404, "会话不存在");

        var userId = LoginInfo.Id;
        var role = session!.OwnerUserId == userId || IsAdmin
            ? ViewerRole.Full
            : ViewerRole.Viewer;

        return await responses.BuildAsync(sessions.NewViewer(session.SessionId, role, userId),
                                          HttpContext.RequestAborted);
    }

    /// <summary>
    /// 会话现在跑的是不是这次请求要的。
    ///
    /// 比的是**发起时的请求值**，不是协商结果：请求 720p 而引擎按原生 1440p
    /// 编码是常态，拿协商值比会让每次请求都像"参数变了"，于是每次重建。
    /// `0` / 空在请求里表示"随便"，那种情况不参与比较。
    /// </summary>
    private static bool SameShape(Session session, ProfileDto profile)
        => (string.IsNullOrEmpty(profile.Codec)
            || string.Equals(session.RequestedCodec, profile.Codec, StringComparison.OrdinalIgnoreCase))
           && profile.Width == session.RequestedWidth
           && profile.Height == session.RequestedHeight
           && profile.Fps == session.RequestedFps;

    [HttpPost("stop")]
    [SimApiDoc("会话", "结束会话")]
    public async Task Stop([FromBody] SimApiStringIdOnlyRequest request)
    {
        var session = sessions.Get(request.Id);
        ErrorWhenNull(session, 404, "会话不存在");

        var userId = LoginInfo.Id;
        ErrorWhenFalse(session!.OwnerUserId == userId || IsAdmin, 403,
                       "只有会话所有者可以结束");

        await sessions.EndAsync(request.Id, "stopped_by_gateway", HttpContext.RequestAborted);
    }
}






