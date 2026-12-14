using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using CloudSwitch.Notifications.Authentication;
using CloudSwitch.Notifications.Subscriptions;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace CloudSwitch.Notifications.Tests;

public sealed class NotificationsFactory : WebApplicationFactory<Program>
{
    public const string Issuer = "https://identity.example.test/realms/cloudswitch";
    public const string Audience = "cloudswitch-api";
    public static readonly Guid OwnerId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    public static readonly Guid OtherId = Guid.Parse("22222222-2222-2222-2222-222222222222");
    public static readonly Guid OwnedResourceId = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private readonly RSA signingKey = RSA.Create(2048);

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.UseSetting("ConnectionStrings:Postgres", "Host=localhost;Port=65530;Database=unused;Username=unused;Password=unused;Timeout=1;Command Timeout=1");
        builder.UseSetting("Authentication:Authority", Issuer);
        builder.UseSetting("Authentication:RequireHttpsMetadata", "true");
        builder.UseSetting("Logging:LogLevel:Default", "Critical");
        builder.UseSetting("RabbitMq:Host", "localhost");
        builder.UseSetting("RabbitMq:Port", "65530");
        builder.UseSetting("RabbitMq:Username", "unused");
        builder.UseSetting("RabbitMq:Password", "unused");
        builder.UseSetting("RabbitMq:VirtualHost", "/");
        builder.UseSetting("RabbitMq:WaitUntilStarted", "false");
        builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["Authentication:Authority"] = Issuer,
                ["Authentication:RequireHttpsMetadata"] = "true",
                ["ConnectionStrings:Postgres"] = "Host=localhost;Port=65530;Database=unused;Username=unused;Password=unused;Timeout=1;Command Timeout=1",
                ["Logging:LogLevel:Default"] = "Critical"
            }));
        builder.ConfigureTestServices(services =>
        {
            services.AddScoped<ICurrentAccount, TestCurrentAccount>();
            services.AddSingleton<ISubscriptionAuthorizer, TestSubscriptionAuthorizer>();
            services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
            {
                var configuration = new OpenIdConnectConfiguration { Issuer = Issuer };
                configuration.SigningKeys.Add(new RsaSecurityKey(signingKey) { KeyId = "test-key" });
                options.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(configuration);
            });
        });
    }

    public string CreateToken(string? issuer = null, string? audience = null, string? subject = "owner",
        DateTime? expires = null, bool includeExpiry = true, bool signed = true, bool wrongKey = false)
    {
        var claims = new List<Claim> { new("preferred_username", "test-user") };
        if (subject is not null)
            claims.Add(new Claim("sub", subject));
        using var otherKey = wrongKey ? RSA.Create(2048) : null;
        var token = new JwtSecurityToken(
            issuer: issuer ?? Issuer,
            audience: audience ?? Audience,
            claims: claims,
            notBefore: DateTime.UtcNow.AddHours(-1),
            expires: includeExpiry ? expires ?? DateTime.UtcNow.AddMinutes(5) : null,
            signingCredentials: signed
                ? new SigningCredentials(new RsaSecurityKey(otherKey ?? signingKey) { KeyId = "test-key" }, SecurityAlgorithms.RsaSha256)
                : null);
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing)
            signingKey.Dispose();
    }

    public sealed class TestCurrentAccount(ICurrentUser currentUser) : ICurrentAccount
    {
        public Task<NotificationAccount> GetAsync(CancellationToken cancellationToken, System.Security.Claims.ClaimsPrincipal? principal = null)
        {
            var identity = (principal is null ? currentUser.Identity : HttpCurrentUser.FromPrincipal(principal)) ?? throw new InvalidOperationException("An authenticated identity is required.");
            var id = identity.Subject == "other" ? OtherId : OwnerId;
            return Task.FromResult(new NotificationAccount(id, identity.Issuer, identity.Subject, identity.Username));
        }
    }

    public sealed class TestSubscriptionAuthorizer : ISubscriptionAuthorizer
    {
        public Task<bool> OwnsDeploymentAsync(Guid deploymentId, Guid userId, CancellationToken cancellationToken)
            => Task.FromResult(deploymentId == OwnedResourceId && userId == OwnerId);
        public Task<bool> OwnsJobAsync(Guid jobId, Guid userId, CancellationToken cancellationToken)
            => Task.FromResult(jobId == OwnedResourceId && userId == OwnerId);
    }
}
