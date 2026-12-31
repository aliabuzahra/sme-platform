using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Sme.Identity.Auth;
using Sme.Identity.Branches;
using Sme.Identity.Data;
using Sme.Identity.Tenants;

namespace Sme.Identity.Tests;

public sealed class AuthTests(IdentityApiFactory factory) : IClassFixture<IdentityApiFactory>
{
    private static int _phoneSeed = 100;
    private static string NextPhone() => $"+9627900{Interlocked.Increment(ref _phoneSeed):D5}";

    private FakeOtpSender Sender => factory.Services.GetRequiredService<FakeOtpSender>();

    private async Task<Tenant> Register(string name, string ownerPhone)
    {
        var response = await factory.CreateClient().PostAsJsonAsync("/tenants", new RegisterTenantRequest(name, ownerPhone));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<Tenant>())!;
    }

    private async Task<string> RequestCode(string phone)
    {
        var response = await factory.CreateClient().PostAsJsonAsync("/auth/otp/request", new OtpRequest(phone));
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        return Sender.LastCodeFor(phone) ?? throw new Xunit.Sdk.XunitException($"No code was sent to {phone}.");
    }

    private Task<HttpResponseMessage> Verify(string phone, string code, Guid? tenantId = null) =>
        factory.CreateClient().PostAsJsonAsync("/auth/otp/verify", new OtpVerifyRequest(phone, code, tenantId));

    [Fact]
    public async Task Sign_in_works_end_to_end_with_the_fake_sender()
    {
        var phone = NextPhone();
        var tenant = await Register("Owner's shop", phone);
        var code = await RequestCode(phone);

        var response = await Verify(phone, code);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var signIn = (await response.Content.ReadFromJsonAsync<SignInResponse>())!;
        Assert.Equal(tenant.Id, signIn.Tenant.Id);
        Assert.Equal("owner", signIn.Role);
        Assert.Equal(["core"], signIn.Modules);
        Assert.True(signIn.ExpiresAt > DateTimeOffset.UtcNow.AddHours(11));

        // The token carries tenant and module claims, and services read the tenant from it.
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", signIn.AccessToken);
        var me = await client.GetFromJsonAsync<MeResponse>("/auth/me");
        Assert.Equal(tenant.Id.ToString(), me!.TenantId);
        Assert.Equal(phone, me.Phone);
        Assert.Equal(["core"], me.Modules);

        var created = await client.PostAsJsonAsync("/branches", new CreateBranchRequest("Main", null));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal(tenant.Id, (await created.Content.ReadFromJsonAsync<Branch>())!.TenantId);

        var mine = await client.GetFromJsonAsync<Tenant>($"/tenants/{tenant.Id}");
        Assert.Equal(tenant.Id, mine!.Id);
    }

    [Fact]
    public async Task Wrong_codes_are_rejected_and_burn_the_code_after_too_many_attempts()
    {
        var phone = NextPhone();
        await Register("Strict shop", phone);
        var code = await RequestCode(phone);
        var wrong = code == "000000" ? "111111" : "000000";

        for (var i = 0; i < 5; i++)
        {
            var attempt = await Verify(phone, wrong);
            Assert.Equal(HttpStatusCode.Unauthorized, attempt.StatusCode);
        }
        // Even the right code is refused now.
        var burnt = await Verify(phone, code);
        Assert.Equal(HttpStatusCode.Unauthorized, burnt.StatusCode);
        Assert.Contains("Too many", await burnt.Content.ReadAsStringAsync());

        // A fresh code works again.
        var fresh = await RequestCode(phone);
        Assert.Equal(HttpStatusCode.OK, (await Verify(phone, fresh)).StatusCode);
    }

    [Fact]
    public async Task Expired_codes_are_rejected()
    {
        var phone = NextPhone();
        await Register("Slow shop", phone);
        var code = await RequestCode(phone);

        // Age the code in the database instead of waiting five minutes.
        await Sql("UPDATE identity.otp_codes SET expires_at = now() - interval '1 second' WHERE phone = $1", phone);

        var response = await Verify(phone, code);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Contains("expired", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_code_can_be_used_once_and_a_new_request_retires_the_old_code()
    {
        var phone = NextPhone();
        await Register("Once shop", phone);
        var first = await RequestCode(phone);
        var second = await RequestCode(phone);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Verify(phone, first)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Verify(phone, second)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Verify(phone, second)).StatusCode);
    }

    [Fact]
    public async Task Unknown_phones_get_the_same_answer_but_no_code()
    {
        var phone = NextPhone();
        var response = await factory.CreateClient().PostAsJsonAsync("/auth/otp/request", new OtpRequest(phone));
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Null(Sender.LastCodeFor(phone));
        Assert.Equal(HttpStatusCode.Unauthorized, (await Verify(phone, "123456")).StatusCode);
    }

    [Fact]
    public async Task A_phone_on_two_businesses_must_choose_one()
    {
        var phone = NextPhone();
        var first = await Register("First business", phone);
        var second = await Register("Second business", phone);

        var ambiguous = await Verify(phone, await RequestCode(phone));
        Assert.Equal(HttpStatusCode.Conflict, ambiguous.StatusCode);
        Assert.Contains(second.Name, await ambiguous.Content.ReadAsStringAsync());

        var chosen = await Verify(phone, await RequestCode(phone), second.Id);
        Assert.Equal(HttpStatusCode.OK, chosen.StatusCode);
        var signIn = (await chosen.Content.ReadFromJsonAsync<SignInResponse>())!;
        Assert.Equal(second.Id, signIn.Tenant.Id);
        Assert.NotEqual(first.Id, signIn.Tenant.Id);
    }

    [Fact]
    public async Task Requests_are_throttled_per_phone()
    {
        var phone = NextPhone();
        await Register("Busy shop", phone);
        var codes = new List<string>();
        for (var i = 0; i < 4; i++)
        {
            await factory.CreateClient().PostAsJsonAsync("/auth/otp/request", new OtpRequest(phone));
            codes.Add(Sender.LastCodeFor(phone)!);
        }
        // The fourth request inside the window sent nothing new.
        Assert.Equal(codes[2], codes[3]);
    }

    [Fact]
    public async Task Tampered_and_missing_tokens_are_unauthorized()
    {
        var phone = NextPhone();
        await Register("Token shop", phone);
        var signIn = (await (await Verify(phone, await RequestCode(phone))).Content.ReadFromJsonAsync<SignInResponse>())!;

        var client = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/auth/me")).StatusCode);

        var tampered = signIn.AccessToken[..^4] + "AAAA";
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tampered);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/auth/me")).StatusCode);
    }

    /// <summary>Runs as the database owner, to arrange and inspect what the API cannot.</summary>
    private async Task<object?> Sql(string sql, params object[] values)
    {
        await using var command = factory.Services.GetRequiredService<NpgsqlDataSource>().CreateCommand(sql);
        foreach (var value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }

        return await command.ExecuteScalarAsync();
    }

    [Fact]
    public void Tests_run_against_their_own_database()
    {
        var connectionString = factory.Services.GetRequiredService<IConfiguration>().GetConnectionString("Postgres");
        Assert.Contains(factory.DatabaseName, connectionString);
    }

    [Fact]
    public async Task Codes_are_stored_hashed()
    {
        var phone = NextPhone();
        await Register("Hash shop", phone);
        var code = await RequestCode(phone);

        var stored = (string)(await Sql("SELECT code_hash FROM identity.otp_codes WHERE phone = $1", phone))!;

        Assert.Equal(64, stored.Length);
        Assert.DoesNotContain(code, stored);
    }

    [Fact]
    public async Task Parallel_guesses_cannot_exceed_the_attempt_limit()
    {
        var phone = NextPhone();
        await Register("Raced shop", phone);
        var code = await RequestCode(phone);
        var wrong = code == "000000" ? "111111" : "000000";

        var responses = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Verify(phone, wrong)));

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode));
        Assert.Equal(5, await Sql("SELECT attempts FROM identity.otp_codes WHERE phone = $1", phone));
        Assert.Equal(HttpStatusCode.Unauthorized, (await Verify(phone, code)).StatusCode);
    }

    [Fact]
    public async Task A_code_works_only_once_even_in_parallel()
    {
        var phone = NextPhone();
        await Register("Replay shop", phone);
        var code = await RequestCode(phone);

        var responses = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Verify(phone, code)));

        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.OK);
    }

    [Fact]
    public async Task Parallel_requests_cannot_exceed_the_request_limit()
    {
        var phone = NextPhone();
        await Register("Flooded shop", phone);

        var responses = await Task.WhenAll(Enumerable.Range(0, 20)
            .Select(_ => factory.CreateClient().PostAsJsonAsync("/auth/otp/request", new OtpRequest(phone))));

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.Accepted, r.StatusCode));
        Assert.Equal(3L, await Sql("SELECT count(*) FROM identity.otp_codes WHERE phone = $1", phone));
    }

    [Fact]
    public async Task A_phone_gets_a_limited_number_of_codes_per_day()
    {
        var phone = NextPhone();
        await Register("Daily shop", phone);
        for (var i = 0; i < 12; i++)
        {
            await RequestCodeResponse(phone);
            // Move everything outside the ten-minute window, so only the daily limit applies.
            await Sql("UPDATE identity.otp_codes SET created_at = created_at - interval '11 minutes' WHERE phone = $1", phone);
        }

        Assert.Equal(10L, await Sql("SELECT count(*) FROM identity.otp_codes WHERE phone = $1", phone));
    }

    private Task<HttpResponseMessage> RequestCodeResponse(string phone) =>
        factory.CreateClient().PostAsJsonAsync("/auth/otp/request", new OtpRequest(phone));

    [Fact]
    public async Task A_registered_phone_cannot_be_told_from_an_unknown_one()
    {
        var known = NextPhone();
        var unknown = NextPhone();
        await Register("Private shop", known);

        async Task<List<string>> Probe(string phone)
        {
            var seen = new List<string>();
            var requested = await RequestCodeResponse(phone);
            seen.Add($"{requested.StatusCode}");
            var real = Sender.LastCodeFor(phone);
            var wrong = real == "000000" ? "111111" : "000000";
            for (var i = 0; i < 6; i++)
            {
                seen.Add(await Describe(await Verify(phone, wrong)));
            }

            await Sql("UPDATE identity.otp_codes SET expires_at = now() - interval '1 second' WHERE phone = $1", phone);
            seen.Add(await Describe(await Verify(phone, wrong)));
            return seen;
        }

        static async Task<string> Describe(HttpResponseMessage response)
        {
            var body = await response.Content.ReadFromJsonAsync<JsonElement>();
            return $"{response.StatusCode} {body.GetProperty("title").GetString()}";
        }

        Assert.Equal(await Probe(known), await Probe(unknown));
        Assert.Null(Sender.LastCodeFor(unknown));
    }

    [Fact]
    public async Task Public_endpoints_are_rate_limited_per_client()
    {
        using var limited = factory.WithWebHostBuilder(b => b.UseSetting("RateLimit:PermitsPerMinute", "2"));
        var client = limited.CreateClient();
        var request = new OtpRequest(NextPhone());
        await client.PostAsJsonAsync("/auth/otp/request", request);
        await client.PostAsJsonAsync("/auth/otp/request", request);

        var third = await client.PostAsJsonAsync("/auth/otp/request", request);

        Assert.Equal(HttpStatusCode.TooManyRequests, third.StatusCode);
        Assert.True(third.Headers.RetryAfter?.Delta > TimeSpan.Zero);
    }

    [Fact]
    public async Task A_token_decides_the_tenant_and_a_bad_token_does_not_fall_back_to_the_header()
    {
        var phone = NextPhone();
        var mine = await Register("Token tenant", phone);
        var other = await Register("Other tenant", NextPhone());
        var signIn = (await (await Verify(phone, await RequestCode(phone))).Content.ReadFromJsonAsync<SignInResponse>())!;

        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(TenantEndpoints.TenantHeader, other.Id.ToString());
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", signIn.AccessToken);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/tenants/{other.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"/tenants/{mine.Id}")).StatusCode);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "not-a-token");
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync($"/tenants/{other.Id}")).StatusCode);
    }

    [Theory]
    [InlineData("change-me-some-other-signing-key-of-enough-bytes", 0)]
    [InlineData(null, -24)]
    public async Task A_forged_or_expired_token_is_unauthorized(string? otherKey, int issuedHoursAgo)
    {
        var real = factory.Services.GetRequiredService<JwtOptions>();
        var issuer = new TokenIssuer(
            new JwtOptions { SigningKey = otherKey ?? real.SigningKey },
            new FixedClock(DateTimeOffset.UtcNow.AddHours(issuedHoursAgo)));
        var token = issuer.Issue(Guid.NewGuid(), Guid.NewGuid(), NextPhone(), "owner", ["core"]);

        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.AccessToken);

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/auth/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/branches")).StatusCode);
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    /// <summary>The database itself hides users from other tenants and other phones.</summary>
    [Fact]
    public async Task Row_level_security_protects_users()
    {
        var minePhone = NextPhone();
        var theirPhone = NextPhone();
        var mine = await Register("RLS mine", minePhone);
        var theirs = await Register("RLS theirs", theirPhone);
        await using var connection = await factory.Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync();

        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await TenantContext.ApplyAsync(connection, transaction, mine.Id);
            Assert.Equal(minePhone, await Scalar("SELECT string_agg(phone, ',') FROM identity.users", transaction));
            await Refused($"INSERT INTO identity.users (id, tenant_id, phone, role) VALUES (gen_random_uuid(), '{theirs.Id}', '{minePhone}', 'owner')", transaction);
        }

        // Sign-in context reads that phone's rows only, and cannot add itself to a business.
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await TenantContext.ApplySignInPhoneAsync(connection, transaction, minePhone);
            Assert.Equal(minePhone, await Scalar("SELECT string_agg(phone, ',') FROM identity.users", transaction));
            Assert.Equal(0L, await Scalar("SELECT count(*) FROM identity.tenants", transaction));
            await Refused($"INSERT INTO identity.users (id, tenant_id, phone, role) VALUES (gen_random_uuid(), '{theirs.Id}', '{minePhone}', 'owner')", transaction);
        }

        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await Scalar($"SET LOCAL ROLE {IdentityDatabase.AppRole}", transaction);
            Assert.Equal(0L, await Scalar("SELECT count(*) FROM identity.users", transaction));
        }

        Assert.Equal(true, await Sql("SELECT relrowsecurity AND relforcerowsecurity FROM pg_class WHERE oid = 'identity.users'::regclass"));
    }

    /// <summary>One-time codes are visible only to the transaction signing in with that phone.</summary>
    [Fact]
    public async Task Row_level_security_protects_one_time_codes()
    {
        var mine = NextPhone();
        var theirs = NextPhone();
        var tenant = await Register("RLS codes", mine);
        await RequestCodeResponse(mine);
        await RequestCodeResponse(theirs);
        await using var connection = await factory.Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync();

        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await TenantContext.ApplySignInPhoneAsync(connection, transaction, mine);
            Assert.Equal(mine, await Scalar("SELECT string_agg(DISTINCT phone, ',') FROM identity.otp_codes", transaction));
            await Refused($"INSERT INTO identity.otp_codes (id, phone, code_hash, expires_at) VALUES (gen_random_uuid(), '{theirs}', 'x', now())", transaction);
        }

        // A tenant request has no business with codes at all.
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await TenantContext.ApplyAsync(connection, transaction, tenant.Id);
            Assert.Equal(0L, await Scalar("SELECT count(*) FROM identity.otp_codes", transaction));
        }

        Assert.Equal(true, await Sql("SELECT relrowsecurity AND relforcerowsecurity FROM pg_class WHERE oid = 'identity.otp_codes'::regclass"));
    }

    private static async Task<object?> Scalar(string sql, NpgsqlTransaction transaction)
    {
        await using var command = new NpgsqlCommand(sql, transaction.Connection, transaction);
        return await command.ExecuteScalarAsync();
    }

    private static async Task Refused(string sql, NpgsqlTransaction transaction)
    {
        var error = await Assert.ThrowsAsync<PostgresException>(() => Scalar(sql, transaction));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
    }

    private sealed record MeResponse(string UserId, string TenantId, string Phone, string Role, string[] Modules);
}
