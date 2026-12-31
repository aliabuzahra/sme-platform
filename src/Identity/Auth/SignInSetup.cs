using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;

namespace Sme.Identity.Auth;

public static class SignInSetup
{
    /// <summary>Registers phone and one-time code sign-in (UC-007) and bearer token validation.</summary>
    public static WebApplicationBuilder AddSignIn(this WebApplicationBuilder builder)
    {
        var isDevelopment = builder.Environment.IsDevelopment();
        var services = builder.Services;

        var jwt = builder.Configuration.GetSection(JwtOptions.SectionName).Get<JwtOptions>() ?? new JwtOptions();
        jwt.Validate(isDevelopment);

        var otp = builder.Configuration.GetSection(OtpOptions.SectionName).Get<OtpOptions>() ?? new OtpOptions();
        switch (otp.Sender)
        {
            case OtpOptions.FakeSender when isDevelopment:
                services.AddSingleton<FakeOtpSender>();
                services.AddSingleton<IOtpSender>(sp => sp.GetRequiredService<FakeOtpSender>());
                break;
            case OtpOptions.NoSender:
                services.AddSingleton<IOtpSender, NoOtpSender>();
                break;
            case OtpOptions.FakeSender:
                // It logs phone numbers and codes.
                throw new InvalidOperationException("Otp:Sender 'fake' is only allowed in Development.");
            default:
                throw new InvalidOperationException($"Otp:Sender '{otp.Sender}' is not available.");
        }

        services.AddSingleton(jwt);
        services.AddSingleton(otp);
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<OtpStore>();
        services.AddSingleton<SignInStore>();
        services.AddSingleton<TokenIssuer>();
        services.AddPerClientRateLimit(builder.Configuration);

        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(bearer =>
            {
                bearer.MapInboundClaims = false;
                bearer.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidIssuer = jwt.Issuer,
                    ValidAudience = jwt.Audience,
                    IssuerSigningKey = jwt.Key(),
                    ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
                    ClockSkew = TimeSpan.FromSeconds(30),
                    NameClaimType = "sub",
                    RoleClaimType = PlatformClaims.Role,
                };
            });
        services.AddAuthorization();
        return builder;
    }
}
