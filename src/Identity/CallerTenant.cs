using Sme.Identity.Tenants;

namespace Sme.Identity;

/// <summary>Which tenant the current request acts for.</summary>
public static class CallerTenant
{
    /// <summary>
    /// Reads the <c>X-Tenant-Id</c> stand-in header. When there is no usable tenant,
    /// <paramref name="problem"/> is the response to return.
    /// </summary>
    public static bool TryResolve(HttpContext context, out Guid tenantId, out IResult? problem)
    {
        problem = null;
        if (Guid.TryParse(context.Request.Headers[TenantEndpoints.TenantHeader].ToString(), out tenantId))
        {
            return true;
        }

        problem = Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: $"The {TenantEndpoints.TenantHeader} header is required.");
        return false;
    }
}
