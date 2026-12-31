using Npgsql;
using Sme.Identity;
using Sme.Identity.Auth;
using Sme.Identity.Branches;
using Sme.Identity.Data;
using Sme.Identity.Tenants;

var builder = WebApplication.CreateBuilder(args);
var serviceName = builder.Configuration["Service:Name"]
    ?? throw new InvalidOperationException("Service:Name is not configured.");

// The connection is opened on first use, so /health answers even when Postgres is not configured.
builder.Services.AddSingleton<NpgsqlDataSource>(_ => NpgsqlDataSource.Create(
    builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("ConnectionStrings:Postgres is not configured.")));
builder.Services.AddSingleton<TenantStore>();
builder.Services.AddSingleton<BranchStore>();
builder.AddSignIn();

var allowTenantHeader = builder.Configuration.GetValue<bool>(TenantHeaderStandIn.Setting);
if (allowTenantHeader && !builder.Environment.IsDevelopment())
{
    throw new InvalidOperationException($"{TenantHeaderStandIn.Setting} is only allowed in Development.");
}

builder.Services.AddSingleton(new TenantHeaderStandIn(allowTenantHeader));

var app = builder.Build();

// Local development and tests create the identity schema themselves. Deployed environments run
// migrations as a separate step with an admin connection (UC-013), so this stays off there.
if (app.Configuration.GetValue<bool>("Database:MigrateOnStartup"))
{
    await IdentityDatabase.MigrateAsync(app.Services.GetRequiredService<NpgsqlDataSource>());
}

app.UseAuthentication();
app.UseRateLimiter();
app.UseAuthorization();

app.MapGet("/health", () => Results.Ok(new
{
    status = "Healthy",
    service = serviceName,
}));

app.MapTenantEndpoints();
app.MapBranchEndpoints();
app.MapAuthEndpoints();

app.Run();

// Lets the test project start the service in memory.
public partial class Program
{
}
