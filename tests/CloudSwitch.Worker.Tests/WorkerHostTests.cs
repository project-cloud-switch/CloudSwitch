using System.Net;
using CloudSwitch.Worker.Orchestration;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CloudSwitch.Worker.Tests;

public sealed class WorkerHostTests
{
    [Fact]
    public async Task Worker_exposes_liveness_readiness_and_prometheus_metrics()
    {
        await using var factory = new WorkerFactory();
        using var client = factory.CreateClient();
        using var live = await client.GetAsync("/health/live");
        Assert.Equal(HttpStatusCode.OK, live.StatusCode);
        using var ready = await client.GetAsync("/health/ready");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, ready.StatusCode);
        using var metrics = await client.GetAsync("/metrics");
        Assert.Equal(HttpStatusCode.OK, metrics.StatusCode);
        Assert.Equal("text/plain", metrics.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public void Real_mode_requires_explicit_cloudflare_vault_and_terraform_configuration()
    {
        using var factory = new RealWorkerFactory(enableCloudflare: false);
        Assert.ThrowsAny<InvalidOperationException>(() => factory.CreateClient());
    }

    [Fact]
    public async Task Fully_configured_real_mode_uses_cloudflare_without_calling_the_provider_at_startup()
    {
        await using var factory = new RealWorkerFactory(enableCloudflare: true);
        using var client = factory.CreateClient();
        using var ready = await client.GetAsync("/health/ready");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, ready.StatusCode);
        Assert.IsType<CloudflareTrafficRoutingService>(factory.Services.GetRequiredService<ITrafficRoutingService>());
    }

    private sealed class RealWorkerFactory(bool enableCloudflare) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("ConnectionStrings:Postgres", "Host=localhost;Port=65530;Database=unused;Username=unused;Password=unused;Timeout=1;Command Timeout=1");
            builder.UseSetting("RabbitMq:Host", "localhost");
            builder.UseSetting("RabbitMq:Port", "65530");
            builder.UseSetting("RabbitMq:Username", "unused");
            builder.UseSetting("RabbitMq:Password", "unused");
            builder.UseSetting("RabbitMq:VirtualHost", "/");
            builder.UseSetting("RabbitMq:WaitUntilStarted", "false");
            builder.UseSetting("Worker:Simulation", "false");
            builder.UseSetting("Terraform:BackendConnection", "Host=localhost;Database=terraform;Username=unused;Password=unused");
            builder.UseSetting("Vault:Address", "https://vault.example.test");
            builder.UseSetting("Vault:Token", "synthetic-startup-token");
            builder.UseSetting("Cloudflare:Enabled", enableCloudflare ? "true" : "false");
            builder.UseSetting("Logging:LogLevel:Default", "Critical");
        }
    }

    private sealed class WorkerFactory : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("ConnectionStrings:Postgres", "Host=localhost;Port=65530;Database=unused;Username=unused;Password=unused;Timeout=1;Command Timeout=1");
            builder.UseSetting("RabbitMq:Host", "localhost");
            builder.UseSetting("RabbitMq:Port", "65530");
            builder.UseSetting("RabbitMq:Username", "unused");
            builder.UseSetting("RabbitMq:Password", "unused");
            builder.UseSetting("RabbitMq:VirtualHost", "/");
            builder.UseSetting("RabbitMq:WaitUntilStarted", "false");
            builder.UseSetting("Worker:Simulation", "true");
            builder.UseSetting("Logging:LogLevel:Default", "Critical");
        }
    }
}
