using Npgsql;
using Sme.Identity.Data;

namespace Sme.Identity.Auth;

/// <summary>One of a phone's memberships, with the tenant's name and module entitlements.</summary>
public sealed record SignInCandidate(Guid UserId, Guid TenantId, string TenantName, string Role, string[] Modules);

public sealed class SignInStore(NpgsqlDataSource dataSource)
{
    /// <summary>
    /// Every tenant membership for a phone. Row-level security stays on: with the phone in context the
    /// database shows that phone's user rows, and each tenant is then read in its own context.
    /// </summary>
    public async Task<IReadOnlyList<SignInCandidate>> FindByPhoneAsync(string phone, CancellationToken cancellationToken = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await TenantContext.ApplySignInPhoneAsync(connection, transaction, phone, cancellationToken);

        var users = new List<(Guid Id, Guid TenantId, string Role)>();
        await using (var select = new NpgsqlCommand(
            "SELECT id, tenant_id, role FROM identity.users WHERE phone = $1 ORDER BY created_at, id", connection, transaction))
        {
            select.Parameters.Add(new NpgsqlParameter { Value = phone });
            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                users.Add((reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2)));
            }
        }

        var candidates = new List<SignInCandidate>(users.Count);
        foreach (var user in users)
        {
            await TenantContext.ApplyAsync(connection, transaction, user.TenantId, cancellationToken);
            await using var tenant = new NpgsqlCommand("SELECT name, modules FROM identity.tenants WHERE id = $1", connection, transaction);
            tenant.Parameters.Add(new NpgsqlParameter { Value = user.TenantId });
            await using var reader = await tenant.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            candidates.Add(new SignInCandidate(user.Id, user.TenantId, reader.GetString(0), user.Role, reader.GetFieldValue<string[]>(1)));
        }

        await transaction.CommitAsync(cancellationToken);
        return candidates;
    }
}
