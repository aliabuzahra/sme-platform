using Npgsql;
using Sme.Identity.Data;

namespace Sme.Identity.Auth;

public enum OtpVerifyOutcome { Ok, Invalid, Expired, TooManyAttempts }

/// <summary>
/// Issues and checks one-time codes. There is no tenant yet, so every transaction runs as the
/// application role with the phone in context: row-level security shows that phone's codes only.
/// The limits hold under parallel requests because the database enforces them, not this process.
/// </summary>
public sealed class OtpStore(NpgsqlDataSource dataSource, OtpOptions options, JwtOptions jwt, TimeProvider clock)
{
    private static readonly TimeSpan Day = TimeSpan.FromDays(1);

    public int LifetimeSeconds => options.LifetimeSeconds;

    /// <summary>
    /// Stores a new code and returns it, or null when the phone has asked too often. A code is stored
    /// for unknown phones too, so that their requests and failed checks look like everyone else's.
    /// </summary>
    public async Task<string?> IssueAsync(string phone, CancellationToken cancellationToken = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await TenantContext.ApplySignInPhoneAsync(connection, transaction, phone, cancellationToken);

        // One request at a time per phone, or parallel requests would all pass the count below.
        await using (var serialize = Command("SELECT pg_advisory_xact_lock(hashtextextended($1, 0))", phone))
        {
            await serialize.ExecuteNonQueryAsync(cancellationToken);
        }

        var now = clock.GetUtcNow();
        var window = TimeSpan.FromSeconds(options.RequestWindowSeconds);

        await using (var prune = Command("DELETE FROM identity.otp_codes WHERE phone = $1 AND created_at <= $2",
            phone, now - (window > Day ? window : Day)))
        {
            await prune.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var recent = Command(
            "SELECT count(*) FILTER (WHERE created_at > $2), count(*) FILTER (WHERE created_at > $3) FROM identity.otp_codes WHERE phone = $1",
            phone, now - window, now - Day))
        {
            await using var reader = await recent.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            if (reader.GetInt64(0) >= options.MaxRequestsPerWindow || reader.GetInt64(1) >= options.MaxRequestsPerDay)
            {
                return null;
            }
        }

        // A new code retires the earlier ones for the phone.
        await using (var retire = Command("UPDATE identity.otp_codes SET consumed_at = $2 WHERE phone = $1 AND consumed_at IS NULL", phone, now))
        {
            await retire.ExecuteNonQueryAsync(cancellationToken);
        }

        var id = Guid.CreateVersion7();
        var code = OtpCodes.Generate(options.Digits);
        await using (var insert = Command(
            "INSERT INTO identity.otp_codes (id, phone, code_hash, expires_at, created_at) VALUES ($1, $2, $3, $4, $5)",
            id, phone, OtpCodes.Hash(id, code, jwt.SigningKey), now.AddSeconds(options.LifetimeSeconds), now))
        {
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return code;

        NpgsqlCommand Command(string sql, params object[] values) => NewCommand(connection, transaction, sql, values);
    }

    /// <summary>Checks the latest live code for the phone. A correct code is consumed.</summary>
    public async Task<OtpVerifyOutcome> VerifyAsync(string phone, string code, CancellationToken cancellationToken = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await TenantContext.ApplySignInPhoneAsync(connection, transaction, phone, cancellationToken);

        var now = clock.GetUtcNow();

        // The attempt is counted before the code is compared, in one statement. It locks the row, so
        // parallel guesses queue here and each one sees the count left by the one before.
        Guid? id = null;
        var hash = string.Empty;
        var attempts = 0;
        await using (var claim = Command(
            """
            UPDATE identity.otp_codes SET attempts = attempts + 1
            WHERE id = (SELECT id FROM identity.otp_codes WHERE phone = $1 AND consumed_at IS NULL ORDER BY created_at DESC, id DESC LIMIT 1)
              AND consumed_at IS NULL AND expires_at > $2 AND attempts < $3
            RETURNING id, code_hash, attempts
            """,
            phone, now, options.MaxAttempts))
        {
            await using var reader = await claim.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                id = reader.GetGuid(0);
                hash = reader.GetString(1);
                attempts = reader.GetInt32(2);
            }
        }

        OtpVerifyOutcome outcome;
        if (id is null)
        {
            await using var why = Command(
                "SELECT expires_at <= $2 FROM identity.otp_codes WHERE phone = $1 AND consumed_at IS NULL ORDER BY created_at DESC, id DESC LIMIT 1",
                phone, now);
            outcome = await why.ExecuteScalarAsync(cancellationToken) switch
            {
                true => OtpVerifyOutcome.Expired,
                false => OtpVerifyOutcome.TooManyAttempts,
                _ => OtpVerifyOutcome.Invalid,
            };
        }
        else if (!OtpCodes.Matches(id.Value, code, jwt.SigningKey, hash))
        {
            outcome = attempts >= options.MaxAttempts ? OtpVerifyOutcome.TooManyAttempts : OtpVerifyOutcome.Invalid;
        }
        else
        {
            await using var consume = Command("UPDATE identity.otp_codes SET consumed_at = $2 WHERE id = $1", id.Value, now);
            await consume.ExecuteNonQueryAsync(cancellationToken);
            outcome = OtpVerifyOutcome.Ok;
        }

        await transaction.CommitAsync(cancellationToken);
        return outcome;

        NpgsqlCommand Command(string sql, params object[] values) => NewCommand(connection, transaction, sql, values);
    }

    private static NpgsqlCommand NewCommand(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, object[] values)
    {
        var command = new NpgsqlCommand(sql, connection, transaction);
        foreach (var value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }

        return command;
    }
}
