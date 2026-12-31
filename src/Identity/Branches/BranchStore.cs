using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Sme.Identity.Data;

namespace Sme.Identity.Branches;

/// <summary>Reads and writes branches. Every query runs inside a tenant context, so row-level security always applies.</summary>
public sealed class BranchStore(NpgsqlDataSource dataSource)
{
    private const string Columns = "id, tenant_id, name, hours, created_at";

    public async Task<Branch> CreateAsync(Guid tenantId, string name, Dictionary<string, List<OpenInterval>> hours, CancellationToken cancellationToken = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await TenantContext.ApplyAsync(connection, transaction, tenantId, cancellationToken);

        Branch branch;
        await using (var insert = new NpgsqlCommand(
            $"INSERT INTO identity.branches (id, tenant_id, name, hours) VALUES ($1, $2, $3, $4) RETURNING {Columns}", connection, transaction))
        {
            insert.Parameters.Add(new NpgsqlParameter { Value = Guid.CreateVersion7() });
            insert.Parameters.Add(new NpgsqlParameter { Value = tenantId });
            insert.Parameters.Add(new NpgsqlParameter { Value = name });
            insert.Parameters.Add(new NpgsqlParameter { Value = JsonSerializer.Serialize(hours, OpeningHours.Json), NpgsqlDbType = NpgsqlDbType.Jsonb });
            await using var reader = await insert.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            branch = Read(reader);
        }

        await transaction.CommitAsync(cancellationToken);
        return branch;
    }

    public async Task<IReadOnlyList<Branch>> ListAsync(Guid tenantId, CancellationToken cancellationToken = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await TenantContext.ApplyAsync(connection, transaction, tenantId, cancellationToken);

        var branches = new List<Branch>();
        await using (var select = new NpgsqlCommand($"SELECT {Columns} FROM identity.branches ORDER BY created_at, name", connection, transaction))
        await using (var reader = await select.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                branches.Add(Read(reader));
            }
        }

        await transaction.CommitAsync(cancellationToken);
        return branches;
    }

    /// <summary>Returns the branch only if it belongs to the caller's tenant; another tenant's row is invisible.</summary>
    public async Task<Branch?> FindAsync(Guid tenantId, Guid branchId, CancellationToken cancellationToken = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await TenantContext.ApplyAsync(connection, transaction, tenantId, cancellationToken);

        Branch? branch = null;
        await using (var select = new NpgsqlCommand($"SELECT {Columns} FROM identity.branches WHERE id = $1", connection, transaction))
        {
            select.Parameters.Add(new NpgsqlParameter { Value = branchId });
            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                branch = Read(reader);
            }
        }

        await transaction.CommitAsync(cancellationToken);
        return branch;
    }

    private static Branch Read(NpgsqlDataReader reader) => new(
        reader.GetGuid(0),
        reader.GetGuid(1),
        reader.GetString(2),
        // jsonb stores keys in its own order; Normalize puts the days back in week order.
        OpeningHours.Normalize(JsonSerializer.Deserialize<Dictionary<string, List<OpenInterval>>>(reader.GetString(3), OpeningHours.Json)),
        reader.GetFieldValue<DateTimeOffset>(4));
}
