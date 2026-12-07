using System.Security.Cryptography;
using System.Text;

namespace YuYou.Gateway.Helpers;

/// <summary>
/// Every secret the gateway keeps. Passwords are PBKDF2-SHA256; node tokens,
/// share tokens, share PINs and device cookies are stored as SHA-256 digests and
/// compared in constant time. Nothing here is ever persisted in the clear.
/// </summary>
public sealed class PasswordHelper
{
    private const int Iterations = 100_000;
    private const int SaltBytes = 16;
    private const int KeyBytes = 32;

    public string Hash(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var key = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt,
                                            Iterations, HashAlgorithmName.SHA256, KeyBytes);
        return $"pbkdf2${Iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(key)}";
    }

    public bool Verify(string password, string stored)
    {
        var parts = stored.Split('$');
        if (parts.Length != 4 || parts[0] != "pbkdf2") return false;
        if (!int.TryParse(parts[1], out var iterations)) return false;

        try
        {
            var salt = Convert.FromBase64String(parts[2]);
            var expected = Convert.FromBase64String(parts[3]);
            var actual = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt,
                                                   iterations, HashAlgorithmName.SHA256,
                                                   expected.Length);
            return CryptographicOperations.FixedTimeEquals(expected, actual);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    public string Sha256(string value)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    public string RandomToken(int bytes = 32)
        => Convert.ToBase64String(RandomNumberGenerator.GetBytes(bytes))
                  .Replace('+', '-').Replace('/', '_').TrimEnd('=');

    public string RandomPin()
        => RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");
}
