using Npgsql;

namespace Sme.Identity.Data;

/// <summary>
/// Creates the Identity service's own schema (ADR-0005: one schema per service) and the
/// row-level security that isolates tenants. Every statement can run again safely.
/// </summary>
public static class IdentityDatabase
{
    /// <summary>The role every request runs as. It owns nothing, so row-level security applies to it.</summary>
    public const string AppRole = "identity_app";

    private const long MigrationLockKey = 7360001;

    private static readonly string[] Statements =
    [
        "CREATE SCHEMA IF NOT EXISTS identity",

        """
        CREATE TABLE IF NOT EXISTS identity.tenants (
            id         uuid PRIMARY KEY,
            name       text NOT NULL CHECK (char_length(name) BETWEEN 2 AND 120),
            created_at timestamptz NOT NULL DEFAULT now()
        )
        """,

        // FORCE makes the policy apply to the table owner too, not only to other roles.
        "ALTER TABLE identity.tenants ENABLE ROW LEVEL SECURITY",
        "ALTER TABLE identity.tenants FORCE ROW LEVEL SECURITY",

        // A tenant row is visible, and can be inserted, only when it is the current tenant.
        // With no tenant set the comparison is NULL, so nothing is visible.
        "DROP POLICY IF EXISTS tenant_isolation ON identity.tenants",
        """
        CREATE POLICY tenant_isolation ON identity.tenants
            USING (id = NULLIF(current_setting('app.tenant_id', true), '')::uuid)
            WITH CHECK (id = NULLIF(current_setting('app.tenant_id', true), '')::uuid)
        """,

        $"GRANT USAGE ON SCHEMA identity TO {AppRole}",
        $"GRANT SELECT, INSERT ON identity.tenants TO {AppRole}",

        // UC-008: branches. {"mon":[{"open":"09:00","close":"18:00"}]}; a missing day means closed.
        // The unique index leads with tenant_id, so it also serves the per-tenant list.
        """
        CREATE TABLE IF NOT EXISTS identity.branches (
            id         uuid PRIMARY KEY,
            tenant_id  uuid NOT NULL REFERENCES identity.tenants (id),
            name       text NOT NULL CHECK (char_length(name) BETWEEN 1 AND 120),
            hours      jsonb NOT NULL DEFAULT '{}'::jsonb CHECK (jsonb_typeof(hours) = 'object'),
            created_at timestamptz NOT NULL DEFAULT now(),
            UNIQUE (tenant_id, name)
        )
        """,
        "ALTER TABLE identity.branches ENABLE ROW LEVEL SECURITY",
        "ALTER TABLE identity.branches FORCE ROW LEVEL SECURITY",
        "DROP POLICY IF EXISTS tenant_isolation ON identity.branches",
        """
        CREATE POLICY tenant_isolation ON identity.branches
            USING (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid)
            WITH CHECK (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid)
        """,
        $"GRANT SELECT, INSERT ON identity.branches TO {AppRole}",

        // UC-007: module entitlements go into the sign-in token. Billing owns them later.
        "ALTER TABLE identity.tenants ADD COLUMN IF NOT EXISTS modules text[] NOT NULL DEFAULT ARRAY['core']",

        """
        CREATE TABLE IF NOT EXISTS identity.users (
            id         uuid PRIMARY KEY,
            tenant_id  uuid NOT NULL REFERENCES identity.tenants (id),
            phone      text NOT NULL CHECK (phone ~ '^\+[1-9][0-9]{7,14}$'),
            role       text NOT NULL CHECK (role IN ('owner', 'staff')),
            created_at timestamptz NOT NULL DEFAULT now(),
            UNIQUE (tenant_id, phone)
        )
        """,
        "CREATE INDEX IF NOT EXISTS users_phone_idx ON identity.users (phone)",
        "ALTER TABLE identity.users ENABLE ROW LEVEL SECURITY",
        "ALTER TABLE identity.users FORCE ROW LEVEL SECURITY",
        "DROP POLICY IF EXISTS tenant_isolation ON identity.users",
        """
        CREATE POLICY tenant_isolation ON identity.users
            USING (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid)
            WITH CHECK (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid)
        """,
        // Sign-in has a phone but no tenant yet: it may read, not write, that phone's memberships.
        "DROP POLICY IF EXISTS sign_in_lookup ON identity.users",
        """
        CREATE POLICY sign_in_lookup ON identity.users FOR SELECT
            USING (phone = NULLIF(current_setting('app.sign_in_phone', true), ''))
        """,
        $"GRANT SELECT, INSERT ON identity.users TO {AppRole}",

        // One-time codes belong to a phone, not to a tenant, so the policy is on the phone.
        """
        CREATE TABLE IF NOT EXISTS identity.otp_codes (
            id          uuid PRIMARY KEY,
            phone       text NOT NULL,
            code_hash   text NOT NULL,
            expires_at  timestamptz NOT NULL,
            attempts    int NOT NULL DEFAULT 0,
            consumed_at timestamptz,
            created_at  timestamptz NOT NULL DEFAULT now()
        )
        """,
        "CREATE INDEX IF NOT EXISTS otp_codes_phone_idx ON identity.otp_codes (phone, created_at DESC)",
        "ALTER TABLE identity.otp_codes ENABLE ROW LEVEL SECURITY",
        "ALTER TABLE identity.otp_codes FORCE ROW LEVEL SECURITY",
        "DROP POLICY IF EXISTS sign_in_phone ON identity.otp_codes",
        """
        CREATE POLICY sign_in_phone ON identity.otp_codes
            USING (phone = NULLIF(current_setting('app.sign_in_phone', true), ''))
            WITH CHECK (phone = NULLIF(current_setting('app.sign_in_phone', true), ''))
        """,
        $"GRANT SELECT, INSERT, UPDATE, DELETE ON identity.otp_codes TO {AppRole}",
    ];

    public static async Task MigrateAsync(NpgsqlDataSource dataSource, CancellationToken cancellationToken = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        // Two instances starting together must not both create the same objects.
        await ExecuteAsync(connection, transaction, $"SELECT pg_advisory_xact_lock({MigrationLockKey})", cancellationToken);

        // Roles belong to the whole cluster but the lock above to one database, so another database
        // migrating at the same moment (the tests do) may create the role first.
        await ExecuteAsync(connection, transaction, $"""
            DO $$
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = '{AppRole}') THEN
                    CREATE ROLE {AppRole} NOLOGIN;
                END IF;
            EXCEPTION WHEN duplicate_object OR unique_violation THEN
                NULL;
            END
            $$
            """, cancellationToken);

        foreach (var statement in Statements)
        {
            await ExecuteAsync(connection, transaction, statement, cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
