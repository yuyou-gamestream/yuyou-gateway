using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SimApi.Attributes;
using SimApi.Communications;
using SimApi.Controllers;
using YuYou.Gateway.Models;

namespace YuYou.Gateway.Controllers;

/// <summary>
/// Share links: the owner mints one, a guest redeems it with a PIN and gets a
/// ticket — no account, no user row, one device per link.
///
/// The controller deliberately has no class-level [SimApiAuth]: creating,
/// listing and revoking are the owner's (each carries the attribute), while
/// redeeming is the one endpoint a guest must be able to call. Everything a
/// guest can do afterwards is decided by the role on the ticket: a "viewer"
/// share reaches the node as role viewer, and the node never opens the input
/// channel for it.
/// </summary>
[Route("api/shares")]
public class SharesController(
    YuyouDb db,
    PasswordHelper passwords,
    SessionHelper sessions,
    SessionResponseHelper responses,
    IConfiguration configuration,
    ILogger<SharesController> log) : GatewayControllerBase
{
    /// <summary>Wrong PINs before the link locks itself.</summary>
    private const int MaxPinFailures = 5;

    [HttpPost("create")]
    [SimApiAuth]
    [SimApiDoc("分享", "生成分享链接")]
    public async Task<ShareCreated> Create([FromBody] ShareRequest request)
    {
        var session = sessions.Get(request.SessionId);
        ErrorWhenNull(session, 404, "会话不存在或已结束");
        ErrorWhenFalse(Owns(session!), 403, "只有会话所有者可以分享");

        var role = string.Equals(request.Role, "full", StringComparison.OrdinalIgnoreCase)
            ? ViewerRole.Full
            : ViewerRole.Viewer;

        var ttl = Math.Clamp(request.TtlSeconds <= 0 ? 8 * 3600 : request.TtlSeconds, 300, 7 * 24 * 3600);
        var token = passwords.RandomToken(18);
        var pin = passwords.RandomPin();
        var expiresAt = DateTime.UtcNow.AddSeconds(ttl);

        var link = new ShareLinkEntity
        {
            SessionId = session!.SessionId,
            TokenHash = passwords.Sha256(token),
            PinHash = passwords.Sha256(pin),
            Role = role,
            ExpiresAt = expiresAt,
        };
        db.ShareLinks.Add(link);
        db.SaveChanges();

        // The node keeps encoding while the link lives: the owner closing the page
        // must not end what the guest is about to open.
        await sessions.KeepAliveAsync(session.SessionId, expiresAt, HttpContext.RequestAborted);

        // 分享链接落在**页面**上（/s/<token> 是前端路由），不是 API 端口：
        // 两者在部署里可以是两个地址，所以各配各的，没配就退回网关地址。
        var publicUrl = (configuration["Web:PublicUrl"] ?? configuration["Gateway:PublicUrl"])?.TrimEnd('/') ?? "";
        log.LogInformation("share {ShareId} created for session {SessionId} as {Role}, until {Until:u}",
                           link.Id, session.SessionId, role, expiresAt);

        return new ShareCreated
        {
            Id = link.Id,
            Url = $"{publicUrl}/s/{token}",
            Pin = pin,
            Role = role == ViewerRole.Viewer ? "viewer" : "full",
            ExpiresAt = expiresAt,
        };
    }

    [HttpPost("list")]
    [SimApiAuth]
    [SimApiDoc("分享", "某个会话的分享")]
    public ShareItem[] List([FromBody] SimApiStringIdOnlyRequest request)
    {
        var session = sessions.Get(request.Id);
        ErrorWhenNull(session, 404, "会话不存在");
        ErrorWhenFalse(Owns(session!), 403, "只有会话所有者可以查看");

        return db.ShareLinks
            .Where(link => link.SessionId == session!.SessionId)
            .OrderByDescending(link => link.CreatedAt)
            .ToArray()
            .Select(link => new ShareItem
            {
                Id = link.Id,
                Role = link.Role == ViewerRole.Viewer ? "viewer" : "full",
                CreatedAt = link.CreatedAt,
                ExpiresAt = link.ExpiresAt,
                Bound = !string.IsNullOrEmpty(link.BoundCookieHash),
                Revoked = link.Revoked || link.ExpiresAt <= DateTime.UtcNow,
            })
            .ToArray();
    }

    [HttpPost("revoke")]
    [SimApiAuth]
    [SimApiDoc("分享", "吊销分享")]
    public async Task<bool> Revoke([FromBody] SimApiStringIdOnlyRequest request)
    {
        var link = db.ShareLinks.FirstOrDefault(l => l.Id == request.Id);
        ErrorWhenNull(link, 404, "分享不存在");

        var session = sessions.Get(link!.SessionId);
        if (session is not null)
            ErrorWhenFalse(Owns(session), 403, "只有会话所有者可以吊销");

        link.Revoked = true;
        db.SaveChanges();

        // 还有别的有效链接就把会话继续顶住，最后一个没了就恢复正常的回收规则。
        await KeepAliveFromLiveSharesAsync(link.SessionId);
        return true;
    }

    /// <summary>
    /// A guest's way in: token + PIN, no account. First redemption binds the link
    /// to this browser; every later one must come from the same cookie.
    /// </summary>
    [HttpPost("redeem")]
    [SimApiDoc("分享", "用链接和 PIN 进入")]
    public async Task<StartSessionResponse> Redeem([FromBody] ShareRedeemRequest request)
    {
        var hash = passwords.Sha256((request.Token ?? "").Trim());
        var link = db.ShareLinks.FirstOrDefault(l => l.TokenHash == hash);
        ErrorWhenNull(link, 404, "链接无效");

        var now = DateTime.UtcNow;
        ErrorWhen(link!.Revoked, 410, "这个分享已经失效");
        ErrorWhen(link.ExpiresAt <= now, 410, "这个分享已经过期");
        ErrorWhen(link.PinFailures >= MaxPinFailures, 429, "PIN 错误次数过多，这个分享已锁");

        var session = sessions.Get(link.SessionId);
        ErrorWhenNull(session, 404, "会话不存在或已结束（分享会因为会话结束而失效）");

        // 先验 PIN 再绑设备：先绑的话，打错一次就把这唯一的一次绑定机会用掉了。
        if (passwords.Sha256((request.Pin ?? "").Trim()) != link.PinHash)
        {
            link.PinFailures++;
            db.SaveChanges();
            var left = Math.Max(0, MaxPinFailures - link.PinFailures);
            Error(403, left > 0 ? $"PIN 不对（还能试 {left} 次）" : "PIN 错误次数过多，这个分享已锁");
        }

        // 设备绑定：第一次谁先来谁绑，之后只认这台设备。
        // 设备标识由页面自己在 localStorage 里生成后带上来 —— cookie 在这里不
        // 可靠：页面和 API 常常不同源，SameSite=Lax 的 cookie 根本发不出去。
        var deviceId = (request.DeviceId ?? "").Trim();
        var deviceHash = deviceId.Length == 0 ? "" : passwords.Sha256(deviceId);

        if (string.IsNullOrEmpty(link.BoundCookieHash))
        {
            if (deviceHash.Length > 0) link.BoundCookieHash = deviceHash;
        }
        else if (deviceHash.Length > 0)
        {
            ErrorWhen(deviceHash != link.BoundCookieHash, 403, "这个分享已经绑定到另一台设备");
        }

        link.PinFailures = 0;
        db.SaveChanges();

        // 观众身份：UserId 用 share:<id>，节点按 role 决定给不给输入通道。
        var viewer = sessions.NewViewer(session!.SessionId, link.Role, "share:" + link.Id);
        log.LogInformation("share {ShareId} redeemed for session {SessionId} as {Role}",
                           link.Id, session.SessionId, link.Role);

        return await responses.BuildAsync(viewer, HttpContext.RequestAborted);
    }

    // ── Plumbing ──────────────────────────────────────────────────────────────

    private bool Owns(Session session)
    {
        if (IsAdmin) return true;
        return session.OwnerUserId == LoginInfo.Id;
    }

    /// <summary>会话的保活一直跟着"最后一个还有效的分享"走。</summary>
    private async Task KeepAliveFromLiveSharesAsync(string sessionId)
    {
        var now = DateTime.UtcNow;
        var live = await db.ShareLinks
            .Where(l => l.SessionId == sessionId && !l.Revoked && l.ExpiresAt > now)
            .ToArrayAsync();

        var until = live.Length == 0 ? DateTime.MinValue : live.Max(l => l.ExpiresAt);
        await sessions.KeepAliveAsync(sessionId, until, CancellationToken.None);
    }
}

public class ShareCreated
{
    public string Id { get; set; } = "";
    public string Url { get; set; } = "";
    public string Pin { get; set; } = "";
    public string Role { get; set; } = "viewer";
    public DateTime ExpiresAt { get; set; }
}

public class ShareItem
{
    public string Id { get; set; } = "";
    public string Role { get; set; } = "viewer";
    public DateTime CreatedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
    public bool Bound { get; set; }
    public bool Revoked { get; set; }
}

public class ShareRedeemRequest
{
    public string? Token { get; set; }
    public string? Pin { get; set; }

    /// <summary>A page-generated id kept in localStorage: what "one device" means
    /// here. Empty means the caller does not bind — the PIN still has to match.</summary>
    public string? DeviceId { get; set; }
}
