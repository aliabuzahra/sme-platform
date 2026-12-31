using System.Security.Claims;

namespace Sme.Identity.Auth;

public sealed record OtpRequest(string? Phone);
public sealed record OtpVerifyRequest(string? Phone, string? Code, Guid? TenantId);
public sealed record TenantChoice(Guid Id, string Name);
public sealed record SignInResponse(string AccessToken, DateTimeOffset ExpiresAt, TenantChoice Tenant, Guid UserId, string Role, string[] Modules);

public static class AuthEndpoints
{
    public static IEndpointRouteBuilder MapAuthEndpoints(this IEndpointRouteBuilder app)
    {
        // Step 1: a code goes to the phone. The answer and the database work are the same whether or
        // not the phone is known, so this endpoint cannot be used to list customers' numbers.
        app.MapPost("/auth/otp/request", async (OtpRequest request, SignInStore signIns, OtpStore codes, IOtpSender sender, CancellationToken cancellationToken) =>
        {
            if (!PhoneNumber.TryNormalize(request.Phone, out var phone))
            {
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["phone"] = ["Enter a phone number in international form, e.g. +962791234567."] });
            }

            var known = (await signIns.FindByPhoneAsync(phone, cancellationToken)).Count > 0;
            var code = await codes.IssueAsync(phone, cancellationToken);
            if (known && code is not null)
            {
                await sender.SendAsync(phone, code, cancellationToken);
            }

            return Results.Accepted(value: new { phone, expiresInSeconds = codes.LifetimeSeconds });
        }).RequireRateLimiting(RateLimits.PerClient);

        // Step 2: the code comes back and a token goes out. A phone on several tenants must say which one.
        app.MapPost("/auth/otp/verify", async (OtpVerifyRequest request, SignInStore signIns, OtpStore codes, TokenIssuer tokens, CancellationToken cancellationToken) =>
        {
            if (!PhoneNumber.TryNormalize(request.Phone, out var phone) || string.IsNullOrWhiteSpace(request.Code))
            {
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["phone"] = ["Phone and code are required."] });
            }

            var memberships = await signIns.FindByPhoneAsync(phone, cancellationToken);
            var outcome = await codes.VerifyAsync(phone, request.Code.Trim(), cancellationToken);
            if (outcome != OtpVerifyOutcome.Ok || memberships.Count == 0)
            {
                return Results.Problem(statusCode: StatusCodes.Status401Unauthorized, title: outcome switch
                {
                    OtpVerifyOutcome.Expired => "The code has expired. Request a new one.",
                    OtpVerifyOutcome.TooManyAttempts => "Too many wrong codes. Request a new one.",
                    _ => "Wrong phone number or code.",
                });
            }

            var chosen = request.TenantId is { } tenantId
                ? memberships.FirstOrDefault(m => m.TenantId == tenantId)
                : memberships.Count == 1 ? memberships[0] : null;
            if (chosen is null)
            {
                // The code is spent, which is deliberate: choosing a tenant means requesting a fresh code.
                return Results.Conflict(new
                {
                    error = "Choose a business: request a new code and pass its tenantId.",
                    tenants = memberships.Select(m => new TenantChoice(m.TenantId, m.TenantName)),
                });
            }

            var token = tokens.Issue(chosen.UserId, chosen.TenantId, phone, chosen.Role, chosen.Modules);
            return Results.Ok(new SignInResponse(token.AccessToken, token.ExpiresAt, new TenantChoice(chosen.TenantId, chosen.TenantName), chosen.UserId, chosen.Role, chosen.Modules));
        }).RequireRateLimiting(RateLimits.PerClient);

        // What the token says, for clients and for checking the Gateway later (UC-011).
        app.MapGet("/auth/me", (ClaimsPrincipal user) => Results.Ok(new
        {
            userId = user.FindFirstValue("sub"),
            tenantId = user.FindFirstValue(PlatformClaims.TenantId),
            phone = user.FindFirstValue(PlatformClaims.Phone),
            role = user.FindFirstValue(PlatformClaims.Role),
            modules = user.FindAll(PlatformClaims.Modules).Select(c => c.Value).ToArray(),
        })).RequireAuthorization();

        return app;
    }
}
