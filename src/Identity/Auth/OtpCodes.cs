using System.Security.Cryptography;
using System.Text;

namespace Sme.Identity.Auth;

/// <summary>Pure helpers for one-time codes: generation and hashing. The flow lives in <see cref="OtpStore"/>.</summary>
public static class OtpCodes
{
    public static string Generate(int digits)
    {
        if (digits is < 4 or > 9)
        {
            throw new ArgumentOutOfRangeException(nameof(digits));
        }

        var max = (int)Math.Pow(10, digits);
        return RandomNumberGenerator.GetInt32(0, max).ToString().PadLeft(digits, '0');
    }

    /// <summary>
    /// A short code is easy to brute-force from a bare hash, so it is an HMAC under a server secret
    /// that is not in the database, over the row id and the code.
    /// </summary>
    public static string Hash(Guid id, string code, string key) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes($"otp:{id:N}:{code}")));

    public static bool Matches(Guid id, string code, string key, string hash) =>
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Hash(id, code, key)), Encoding.ASCII.GetBytes(hash));
}
