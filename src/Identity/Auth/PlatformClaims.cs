namespace Sme.Identity.Auth;

/// <summary>
/// Claim names in a platform access token (ADR-0010, proposed). They move to BuildingBlocks when a
/// second service, the Gateway first (UC-011), has to read them.
/// </summary>
public static class PlatformClaims
{
    /// <summary>The tenant the token acts for.</summary>
    public const string TenantId = "tenant_id";

    /// <summary>The signed-in phone number in E.164 form.</summary>
    public const string Phone = "phone";

    /// <summary>The user's role inside the tenant: <c>owner</c> or <c>staff</c>.</summary>
    public const string Role = "role";

    /// <summary>A module the tenant is entitled to. One claim value per module.</summary>
    public const string Modules = "modules";
}
