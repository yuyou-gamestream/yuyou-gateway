using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SimApi.Attributes;
using SimApi.Controllers;
using static SimApi.Helpers.SimApiError;

namespace YuYou.Gateway.Controllers;

/// <summary>
/// 账号与授权。整个控制器只有管理员进得来：谁能用哪台机器是这里定的事。
///
/// 两个角色就够：admin 能管节点和所有人；user 只能看见被授权过的节点。
/// 授权是"某人对某节点最高能拿到什么角色"，不是布尔——一个人可以是某台
/// 机器上的完全控制，同时在另一台上只能看。
/// </summary>
[Route("api/users")]
[SimApiAuth("admin")]
public class UsersController(YuyouDb db, PasswordHelper passwords) : GatewayControllerBase
{
    [HttpPost("list")]
    [SimApiDoc("用户", "用户列表")]
    public async Task<UserItem[]> List()
    {
        var users = await db.Users.OrderBy(u => u.Username).ToArrayAsync();
        var grants = await db.Permissions.ToArrayAsync();
        var nodeNames = await db.Nodes.ToDictionaryAsync(n => n.Id, n => n.Hostname);

        return users.Select(user => new UserItem
        {
            Id = user.Id,
            Username = user.Username,
            Enabled = user.Enabled,
            CreatedAt = user.CreatedAt,
            Grants = grants.Where(g => g.UserId == user.Id)
                           .Select(g => new GrantItem
                           {
                               NodeId = g.NodeId,
                               NodeName = nodeNames.TryGetValue(g.NodeId, out var name) ? name : g.NodeId,
                               // 空 = 迁移前的节点级授权，覆盖该节点所有资源
                               TargetId = g.TargetId,
                               MaxRole = g.MaxRole,
                           })
                           .OrderBy(g => g.NodeName)
                           .ThenBy(g => g.TargetId)
                           .ToArray(),
        }).ToArray();
    }

    [HttpPost("create")]
    [SimApiDoc("用户", "新建用户")]
    public async Task<UserItem> Create([FromBody] CreateUserRequest request)
    {
        var username = (request.Username ?? "").Trim();
        ErrorWhen(username.Length < 2, 400, "用户名至少 2 个字符");
        ErrorWhen(string.IsNullOrEmpty(request.Password) || request.Password.Length < 6, 400, "密码至少 6 位");
        ErrorWhen(await db.Users.AnyAsync(u => u.Username == username), 409, "用户名已存在");

        var user = new UserEntity
        {
            Username = username,
            PasswordHash = passwords.Hash(request.Password!),
            Enabled = true,
        };

        db.Users.Add(user);
        await db.SaveChangesAsync();

        return new UserItem { Id = user.Id, Username = user.Username, Enabled = true };
    }

    /// <summary>
    /// 停用/启用、重置密码——两件事一次请求，只改传了的那些。
    ///
    /// 没有"改角色"：数据库里只有普通用户，管理员在配置文件的 Admin 段里。
    /// 想让某人成为管理员，改配置文件然后重启，而不是在这里点一下。
    /// </summary>
    [HttpPost("update")]
    [SimApiDoc("用户", "修改用户")]
    public async Task<UserItem> Update([FromBody] UpdateUserRequest request)
    {
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == request.Id);
        ErrorWhenNull(user, 404, "用户不存在");

        var self = user!.Id == LoginInfo.Id;

        if (request.Enabled is { } enabled)
        {
            ErrorWhen(self && !enabled, 400, "不能停用自己");
            user.Enabled = enabled;
        }

        if (!string.IsNullOrEmpty(request.Password))
        {
            ErrorWhen(request.Password!.Length < 6, 400, "密码至少 6 位");
            user.PasswordHash = passwords.Hash(request.Password!);
        }

        await db.SaveChangesAsync();
        return new UserItem { Id = user.Id, Username = user.Username, Enabled = user.Enabled };
    }

    [HttpPost("grant")]
    [SimApiDoc("用户", "授权资源")]
    public async Task<bool> Grant([FromBody] GrantRequest request)
    {
        ErrorWhen(string.IsNullOrWhiteSpace(request.UserId), 400, "缺少用户");
        ErrorWhen(string.IsNullOrWhiteSpace(request.NodeId), 400, "缺少节点");
        // 授权到这个资源为止：没有"整个节点"这条路，所以 TargetId 必填。
        ErrorWhen(string.IsNullOrWhiteSpace(request.TargetId), 400, "缺少资源");
        ErrorWhenFalse(await db.Users.AnyAsync(u => u.Id == request.UserId), 404, "用户不存在");
        ErrorWhenFalse(await db.Nodes.AnyAsync(n => n.Id == request.NodeId), 404, "节点不存在");

        var targetId = request.TargetId!.Trim();

        var grant = await db.Permissions.FirstOrDefaultAsync(
            p => p.UserId == request.UserId && p.NodeId == request.NodeId && p.TargetId == targetId);

        if (grant is null)
        {
            grant = new PermissionEntity
            {
                UserId = request.UserId,
                NodeId = request.NodeId,
                TargetId = targetId,
            };
            db.Permissions.Add(grant);
        }

        // 只有两档：查看（0）和其余一律按控制（3）。旧数据里的 1/2 也在这里被归一到 3。
        grant.MaxRole = request.MaxRole == ViewerRole.Viewer ? ViewerRole.Viewer : ViewerRole.Full;
        await db.SaveChangesAsync();
        return true;
    }

    [HttpPost("revoke")]
    [SimApiDoc("用户", "取消授权")]
    public async Task<bool> Revoke([FromBody] GrantRequest request)
    {
        var targetId = (request.TargetId ?? "").Trim();

        var grant = await db.Permissions.FirstOrDefaultAsync(
            p => p.UserId == request.UserId && p.NodeId == request.NodeId && p.TargetId == targetId);
        if (grant is null) return true;

        db.Permissions.Remove(grant);
        await db.SaveChangesAsync();
        return true;
    }
}

public class UserItem
{
    public string Id { get; set; } = "";
    public string Username { get; set; } = "";
    public bool Enabled { get; set; }
    public DateTime CreatedAt { get; set; }
    public GrantItem[] Grants { get; set; } = [];
}

public class GrantItem
{
    public string NodeId { get; set; } = "";
    public string NodeName { get; set; } = "";
    /// <summary>空 = 迁移前的节点级授权，覆盖该节点的所有资源。</summary>
    public string TargetId { get; set; } = "";
    public ViewerRole MaxRole { get; set; }
}

public class CreateUserRequest
{
    public string? Username { get; set; }
    public string? Password { get; set; }
}

public class UpdateUserRequest
{
    public string Id { get; set; } = "";
    public bool? Enabled { get; set; }
    public string? Password { get; set; }
}

public class GrantRequest
{
    public string UserId { get; set; } = "";
    public string NodeId { get; set; } = "";
    /// <summary>授权的那个资源。grant 必填；revoke 留空则删掉该节点上那条老的节点级授权。</summary>
    public string? TargetId { get; set; }
    public ViewerRole MaxRole { get; set; } = ViewerRole.Full;
}


