using Npgsql;

namespace Sme.Identity.Branches;

public static class BranchEndpoints
{
    public const int NameMaxLength = 120;

    public static IEndpointRouteBuilder MapBranchEndpoints(this IEndpointRouteBuilder app)
    {
        // Owner adds a location with its own hours (UC-008).
        app.MapPost("/branches", async (CreateBranchRequest request, HttpContext context, BranchStore store, CancellationToken cancellationToken) =>
        {
            if (!CallerTenant.TryResolve(context, out var tenantId, out var problem))
            {
                return problem!;
            }

            var errors = OpeningHours.Validate(request.Hours);
            var name = request.Name?.Trim() ?? string.Empty;
            // Counted the way Postgres char_length counts, so the API and the table agree.
            var length = name.EnumerateRunes().Count();
            if (length < 1 || length > NameMaxLength)
            {
                errors["name"] = [$"Name must be 1 to {NameMaxLength} characters."];
            }

            if (errors.Count > 0)
            {
                return Results.ValidationProblem(errors);
            }

            try
            {
                var branch = await store.CreateAsync(tenantId, name, OpeningHours.Normalize(request.Hours), cancellationToken);
                return Results.Created($"/branches/{branch.Id}", branch);
            }
            catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation)
            {
                return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: $"A branch named '{name}' already exists.");
            }
            catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.ForeignKeyViolation)
            {
                return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "The tenant does not exist.");
            }
        });

        app.MapGet("/branches", async (HttpContext context, BranchStore store, CancellationToken cancellationToken) =>
            CallerTenant.TryResolve(context, out var tenantId, out var problem)
                ? Results.Ok(await store.ListAsync(tenantId, cancellationToken))
                : problem!);

        app.MapGet("/branches/{id:guid}", async (Guid id, HttpContext context, BranchStore store, CancellationToken cancellationToken) =>
        {
            if (!CallerTenant.TryResolve(context, out var tenantId, out var problem))
            {
                return problem!;
            }

            var branch = await store.FindAsync(tenantId, id, cancellationToken);
            return branch is null ? Results.NotFound() : Results.Ok(branch);
        });

        return app;
    }
}
