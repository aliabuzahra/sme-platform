using System.Text;
using Microsoft.IdentityModel.Tokens;

namespace Sme.Identity.Auth;

/// <summary>How access tokens are signed and checked. Bound from the <c>Jwt</c> section.</summary>
public sealed class JwtOptions
{
    public const string SectionName = "Jwt";
    public const int MinKeyBytes = 32;

    /// <summary>HMAC-SHA256 key. There is no default: every environment sets its own.</summary>
    public string SigningKey { get; set; } = "";

    public string Issuer { get; set; } = "sme-identity";

    public string Audience { get; set; } = "sme-platform";

    public int LifetimeMinutes { get; set; } = 12 * 60;

    public SymmetricSecurityKey Key() => new(Encoding.UTF8.GetBytes(SigningKey));

    /// <summary>Refuses to start with a missing or short key, or a placeholder outside Development.</summary>
    public void Validate(bool isDevelopment)
    {
        if (Encoding.UTF8.GetByteCount(SigningKey) < MinKeyBytes)
        {
            throw new InvalidOperationException($"Jwt:SigningKey must be configured with at least {MinKeyBytes} bytes.");
        }

        if (!isDevelopment && SigningKey.Contains("change-me", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Jwt:SigningKey is a placeholder. Set a real key outside Development.");
        }
    }
}
