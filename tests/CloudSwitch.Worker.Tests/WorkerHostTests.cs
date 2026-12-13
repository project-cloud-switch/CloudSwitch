using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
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
