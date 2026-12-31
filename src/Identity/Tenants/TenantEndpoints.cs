using Sme.Identity.Auth;

namespace Sme.Identity.Tenants;

/// <summary>With an owner phone, that phone becomes the tenant's first user and can sign in (UC-007).</summary>
public sealed record RegisterTenantRequest(string? Name, string? OwnerPhone = null);

public static class TenantEndpoints
{
    /// <summary>
    /// Development stand-in for the tenant claim of a token (see <see cref="CallerTenant"/>).
    /// It is not authentication.
    /// </summary>
    public const string TenantHeader = "X-Tenant-Id";

    public const int NameMinLength = 2;
    public const int NameMaxLength = 120;

    public static IEndpointRouteBuilder MapTenantEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/tenants", async (RegisterTenantRequest request, TenantStore store, CancellationToken cancellationToken) =>
        {
            var name = request.Name?.Trim() ?? string.Empty;
            // Counted the way Postgres char_length counts, so the API and the table agree.
            var length = name.EnumerateRunes().Count();
            if (length < NameMinLength || length > NameMaxLength)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["name"] = [$"Name must be {NameMinLength} to {NameMaxLength} characters."],
                });
            }

            string? ownerPhone = null;
            if (request.OwnerPhone is not null && !PhoneNumber.TryNormalize(request.OwnerPhone, out ownerPhone))
            {
                return Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["ownerPhone"] = ["Enter the owner's phone in international form, e.g. +962791234567."],
                });
            }

            var tenant = await store.CreateAsync(name, ownerPhone, cancellationToken);
            return Results.Created($"/tenants/{tenant.Id}", tenant);
        }).RequireRateLimiting(RateLimits.PerClient);

        app.MapGet("/tenants/{id:guid}", async (Guid id, HttpContext context, TenantStore store, CancellationToken cancellationToken) =>
        {
            if (!CallerTenant.TryResolve(context, out var callerTenantId, out var problem))
            {
                return problem!;
            }

            var tenant = await store.FindAsync(callerTenantId, id, cancellationToken);
            return tenant is null ? Results.NotFound() : Results.Ok(tenant);
        });

        return app;
    }
}
