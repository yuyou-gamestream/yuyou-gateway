using SimApi.Controllers;

namespace YuYou.Gateway;

/// <summary>
/// 所有控制器的共同基类：把"当前登录者是谁、是不是管理员"收在一处。
///
/// SimApi 的 <c>[SimApiAuth("admin")]</c> 已经在进入 Action 之前挡住了非管理员，
/// 所以只有那些**管理员和普通用户都能进**的 Action（会话、分享）才需要在这里问一句
/// —— 而不是在每个 Action 里手写 <c>LoginInfo.Type.Contains("admin")</c>。
/// </summary>
public abstract class GatewayControllerBase : SimApiBaseController
{
    /// <summary>当前登录者是否带 admin 角色。</summary>
    protected bool IsAdmin => LoginInfo.Type.Contains("admin");
}
