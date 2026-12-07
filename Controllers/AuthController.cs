using Microsoft.AspNetCore.Mvc;
using SimApi.Attributes;
using SimApi.Communications;
using SimApi.Controllers;

namespace YuYou.Gateway.Controllers;

[Route("auth")]
public class AuthController(YuyouDb db, SimApi.Helpers.SimApiAuth auth, PasswordHelper passwords, AdminHelper admin)
    : GatewayControllerBase
{
    [HttpPost("login")]
    [SimApiDoc("认证", "登录")]
    public string Login([FromBody] LoginRequest request)
    {
        if (admin.IsAdmin(request.Username))
        {
            ErrorWhenFalse(admin.Verify(request.Password), 401, "用户名或密码错误");
            // 名字放 Meta：SimApiLoginItem 只有 Id/Type/Meta/Extra，没有 Name。
            // /user/info 会把它原样带回去，前端从那儿读显示名。
            return auth.Login(new SimApiLoginItem
            {
                Id = admin.Id,
                Type = ["admin"],
                Meta = new Dictionary<string, string> { ["name"] = admin.DisplayName },
            });
        }

        var user = db.Users.FirstOrDefault(u => u.Username == request.Username);
        ErrorWhenNull(user, 401, "用户名或密码错误");
        ErrorWhenFalse(user!.Enabled, 403, "账号已停用");
        ErrorWhenFalse(passwords.Verify(request.Password, user.PasswordHash), 401, "用户名或密码错误");

        // 数据库里只有普通用户：角色写死成 "user"，不读实体上的 Role —— 老库里
        // 万一残留一条 role=admin 的记录，也不能凭它拿到管理员权限。
        return auth.Login(new SimApiLoginItem
        {
            Id = user.Id,
            Type = ["user"],
            Meta = new Dictionary<string, string> { ["name"] = user.Username },
        });
    }
}
