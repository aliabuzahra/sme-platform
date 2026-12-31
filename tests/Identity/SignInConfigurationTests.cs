using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Sme.Identity.Auth;
using Sme.Identity.Tenants;

namespace Sme.Identity.Tests;

/// <summary>What the service allows outside Development.</summary>
public sealed class SignInConfigurationTests(IdentityApiFactory factory) : IClassFixture<IdentityApiFactory>
{
    private const string Key = "test-only-key-that-is-long-enough-to-sign-with";

    private WebApplicationFactory<Program> Production(ILoggerProvider? logs = null, params (string Name, string Value)[] settings) =>
        factory.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("Jwt:SigningKey", Key);
            foreach (var (name, value) in settings)
            {
                builder.UseSetting(name, value);
            }

            if (logs is not null)
            {
                builder.ConfigureLogging(logging => logging.AddProvider(logs));
            }
        });

    [Theory]
    [InlineData("Jwt:SigningKey", "", "at least 32 bytes")]
    [InlineData("Jwt:SigningKey", "too-short", "at least 32 bytes")]
    [InlineData("Jwt:SigningKey", "change-me-local-development-signing-key-only", "placeholder")]
    [InlineData("Otp:Sender", "fake", "only allowed in Development")]
    [InlineData("Otp:Sender", "sms", "not available")]
    [InlineData("Tenancy:AllowHeader", "true", "only allowed in Development")]
    public void Unsafe_settings_stop_the_service(string name, string value, string message)
    {
        using var app = Production(settings: (name, value));

        var error = Assert.ThrowsAny<Exception>(() => app.CreateClient());

        Assert.Contains(message, error.ToString());
    }

    [Fact]
    public async Task The_tenant_header_is_not_accepted_outside_development()
    {
        // Create the schema, which Production does not do for itself.
        factory.CreateClient().Dispose();
        using var app = Production();
        var client = app.CreateClient();
        client.DefaultRequestHeaders.Add(TenantEndpoints.TenantHeader, Guid.NewGuid().ToString());

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/branches")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync($"/tenants/{Guid.NewGuid()}")).StatusCode);
    }

    [Fact]
    public async Task No_phone_number_or_code_is_logged_outside_development()
    {
        factory.CreateClient().Dispose();
        var logs = new CapturedLogs();
        using var app = Production(logs, ("Logging:LogLevel:Default", "Trace"), ("Logging:LogLevel:Microsoft.AspNetCore", "Trace"));
        var client = app.CreateClient();
        const string phone = "+962781112223";

        await client.PostAsJsonAsync("/tenants", new RegisterTenantRequest("Quiet shop", phone));
        var requested = await client.PostAsJsonAsync("/auth/otp/request", new OtpRequest(phone));
        await client.PostAsJsonAsync("/auth/otp/verify", new OtpVerifyRequest(phone, "000000", null));

        Assert.Equal(HttpStatusCode.Accepted, requested.StatusCode);
        Assert.IsType<NoOtpSender>(app.Services.GetRequiredService<IOtpSender>());
        Assert.Contains(logs.Messages, m => m.Contains("No OTP sender is configured"));
        Assert.DoesNotContain(logs.Messages, m => m.Contains("962781112223"));
        Assert.DoesNotContain(logs.Messages, m => m.Contains("OTP for"));
    }

    private sealed class CapturedLogs : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Messages { get; } = new();

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Enqueue(formatter(state, exception) + exception);

        public void Dispose()
        {
        }
    }
}
