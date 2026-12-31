using Sme.Identity.Auth;
using Sme.Identity.Tenants;

namespace Sme.Identity;

/// <summary>
/// Whether the <c>X-Tenant-Id</c> header may stand in for a token. Only Development may turn it on
/// (<c>Tenancy:AllowHeader</c>), because the header proves nothing.
/// </summary>
public sealed record TenantHeaderStandIn(bool Allowed)
{
    public const string Setting = "Tenancy:AllowHeader";
}

/// <summary>Which tenant the current request acts for.</summary>
public static class CallerTenant
{
    /// <summary>
    /// The verified token's <c>tenant_id</c>. A request with no credentials at all may use the
    /// stand-in header where that is allowed. When there is no usable tenant,
    /// <paramref name="problem"/> is the response to return.
    /// </summary>
    public static bool TryResolve(HttpContext context, out Guid tenantId, out IResult? problem)
    {
        problem = null;
        tenantId = Guid.Empty;

        if (context.User.Identity?.IsAuthenticated == true)
        {
            if (Guid.TryParse(context.User.FindFirst(PlatformClaims.TenantId)?.Value, out tenantId))
            {
                return true;
            }
        }
        else if (context.RequestServices.GetRequiredService<TenantHeaderStandIn>().Allowed
            && context.Request.Headers.Authorization.Count == 0)
        {
            if (Guid.TryParse(context.Request.Headers[TenantEndpoints.TenantHeader].ToString(), out tenantId))
            {
                return true;
            }

            problem = Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: $"The {TenantEndpoints.TenantHeader} header is required.");
            return false;
        }

        problem = Results.Problem(statusCode: StatusCodes.Status401Unauthorized, title: "A valid bearer token is required.");
        return false;
    }
}
