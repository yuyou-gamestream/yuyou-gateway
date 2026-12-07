using System.Security.Cryptography;
using System.Text;

namespace YuYou.Gateway.Helpers;

/// <summary>
/// 配置里那一个管理员：认出它、认证它。
///
/// 只有 <see cref="Controllers.AuthController"/> 用它。别处的鉴权仍然走 SimApi 的
/// <c>[SimApiAuth("admin")]</c> —— token 里带的角色是唯一判据，这里只负责
/// "谁是管理员、密码对不对"。
///
/// 直接读 <see cref="IConfiguration"/>（`Admin:Username` / `Admin:Password` /
/// `Admin:PasswordHash` / `Admin:Id`）：四个字符串，不值得为它们建一个 Options 类。
/// </summary>
public sealed class AdminHelper(IConfiguration configuration, PasswordHelper passwords,
                                 ILogger<AdminHelper> log)
{
    private string Username => configuration["Admin:Username"] ?? "admin";
    private string Password => configuration["Admin:Password"] ?? "";
    private string PasswordHash => configuration["Admin:PasswordHash"] ?? "";

    /// <summary>配置里的管理员用户名，登录页要显示它。</summary>
    public string DisplayName => Username;

    /// <summary>
    /// 管理员在 token 里的身份。`Session.OwnerUserId` 会存这个值，所以改了它，
    /// 之前由管理员发起的会话就不再被认作他的。默认是稳定的字面量而不是 GUID。
    /// </summary>
    public string Id => configuration["Admin:Id"] is { Length: > 0 } id ? id : "admin";

    /// <summary>
    /// 这个用户名是不是管理员。区分大小写——用户名本来就该是，
    /// 而且大小写不敏感会让 "Admin" 也能登进管理员，配置文件就白写了。
    /// </summary>
    public bool IsAdmin(string username)
        => !string.IsNullOrWhiteSpace(Username)
           && string.Equals(Username, username, StringComparison.Ordinal);

    /// <summary>
    /// 校验管理员密码。`Admin:PasswordHash` 优先（配置里可以不放明文）；
    /// 只有明文时做常数时间比较 —— 逐字符短路会泄露前缀对不对。
    /// </summary>
    public bool Verify(string password)
    {
        var hash = PasswordHash;
        if (!string.IsNullOrWhiteSpace(hash)) return passwords.Verify(password, hash);

        return FixedTimeEquals(password, Password);
    }

    /// <summary>
    /// 启动时把配置问题说在明处，而不是等第一次登录失败。
    /// 不抛异常：一个密码没配的网关仍然能管节点，只是没人能登进来改它。
    /// </summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Username))
            throw new InvalidOperationException("Admin:Username 不能为空 —— 没有它就没有人能登录管理");

        if (!string.IsNullOrWhiteSpace(PasswordHash)) return;

        if (string.IsNullOrWhiteSpace(Password))
        {
            log.LogWarning("Admin:Password 没有配置，管理员将无法登录；请在 appsettings.json 的 Admin 段填一个");
            return;
        }

        if (Password.Length < 8)
            log.LogWarning("Admin:Password 只有 {Length} 位，建议至少 8 位", Password.Length);
    }

    private static bool FixedTimeEquals(string a, string b)
    {
        var left = Encoding.UTF8.GetBytes(a ?? "");
        var right = Encoding.UTF8.GetBytes(b ?? "");

        // 长度不同也要走一次比较，别让时间差透露"差几个字符"。
        return left.Length == right.Length && CryptographicOperations.FixedTimeEquals(left, right);
    }
}
