using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Npgsql;

namespace Sme.Identity.Tests;

/// <summary>
/// Hosts the Identity service against a database created for one test class and dropped afterwards.
/// Needs a reachable Postgres. The admin connection comes from <c>SME_TEST_ADMIN_CONNECTION</c>,
/// defaulting to the Compose placeholders in README.md.
/// </summary>
public sealed class IdentityApiFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    private static readonly string AdminConnection =
        Environment.GetEnvironmentVariable("SME_TEST_ADMIN_CONNECTION")
        ?? "Host=localhost;Port=5432;Database=postgres;Username=sme;Password=change-me";

    public string DatabaseName { get; } = "sme_test_" + Guid.NewGuid().ToString("N")[..12];

    public string ConnectionString =>
        new NpgsqlConnectionStringBuilder(AdminConnection) { Database = DatabaseName }.ConnectionString;

    // Test classes run in parallel, and Postgres can trip over two CREATE DATABASE calls that copy
    // the template at the same moment, so creation is serialized within the test process.
    private static readonly SemaphoreSlim CreateLock = new(1, 1);

    public async Task InitializeAsync()
    {
        await CreateLock.WaitAsync();
        try
        {
            await using var admin = new NpgsqlConnection(AdminConnection);
            await admin.OpenAsync();
            await using var cmd = new NpgsqlCommand($"CREATE DATABASE \"{DatabaseName}\"", admin);
            await cmd.ExecuteNonQueryAsync();
        }
        finally
        {
            CreateLock.Release();
        }
    }

    async Task IAsyncLifetime.DisposeAsync()
    {
        await base.DisposeAsync();
        NpgsqlConnection.ClearAllPools();
        await using var admin = new NpgsqlConnection(AdminConnection);
        await admin.OpenAsync();
        await using var cmd = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{DatabaseName}\" WITH (FORCE)", admin);
        await cmd.ExecuteNonQueryAsync();
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        // UseSetting lands in the host configuration before Program.cs runs, so the service reads
        // this database when it registers its data source. ConfigureAppConfiguration would apply
        // too late for settings read at registration time and the tests would hit the Compose database.
        builder.UseSetting("ConnectionStrings:Postgres", ConnectionString);
        // Every test request comes from the same address, so the per-client limit is out of the way.
        builder.UseSetting("RateLimit:PermitsPerMinute", "100000");
    }
}
