using SimApi.Models;

namespace YuYou.Gateway.Models;

public class UserEntity : SimApiBaseModel
{
    public string Username { get; set; } = "";
    public string PasswordHash { get; set; } = "";

    // 这里没有 Role：数据库只存普通用户。管理员是唯一一个、在配置文件的 Admin 段里，
    // 不进这张表 —— 也就没有"某个账号被提权成管理员"这种状态可言。

    public bool Enabled { get; set; } = true;
}
