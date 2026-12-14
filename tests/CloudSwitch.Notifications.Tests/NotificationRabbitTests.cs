using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using CloudSwitch.Contracts;
using CloudSwitch.Contracts.Events;
using CloudSwitch.Notifications.Delivery;
using MassTransit;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace CloudSwitch.Notifications.Tests;

[Trait("Category", "ExternalIntegration")]
public sealed class NotificationRabbitTests
{
    [Fact]
    public async Task Real_rabbit_consumers_preserve_order_dedup_and_health_events()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CLOUDSWITCH_TEST_POSTGRES"))
            || string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CLOUDSWITCH_TEST_RABBITMQ")))
            return;
        await using var database = new NotificationsPostgresFixture();
        await database.InitializeAsync();
        var broker = new Uri(Environment.GetEnvironmentVariable("CLOUDSWITCH_TEST_RABBITMQ")!);
        var credentials = broker.UserInfo.Split(':', 2).Select(Uri.UnescapeDataString).ToArray();
        var virtualHost = "cloudswitch_notifications_test_" + Guid.NewGuid().ToString("N");
        using var management = new HttpClient
        {
            BaseAddress = new Uri(Environment.GetEnvironmentVariable("CLOUDSWITCH_TEST_RABBITMQ_MANAGEMENT") ?? "http://localhost:15672")
        };
        management.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{credentials[0]}:{credentials[1]}")));
        using var created = await management.PutAsJsonAsync($"/api/vhosts/{virtualHost}", new { });
        created.EnsureSuccessStatusCode();
        try
        {
            using var permission = await management.PutAsJsonAsync($"/api/permissions/{virtualHost}/{Uri.EscapeDataString(credentials[0])}",
                new { configure = ".*", write = ".*", read = ".*" });
            permission.EnsureSuccessStatusCode();
            var sender = new RecordingSender();
            using (var app = CreateHost(sender, database.ConnectionString, broker, virtualHost, credentials))
            {
                await app.StartAsync();
                try
                {
                    using var scope = app.Services.CreateScope();
                    var publisher = scope.ServiceProvider.GetRequiredService<IPublishEndpoint>();
                    await publisher.Publish(Job(2));
                    await publisher.Publish(Job(1));
                    await publisher.Publish(Health());
                    await WaitUntilAsync(() => sender.Updates.Count >= 3);
                    Assert.Equal(new long[] { 1, 2 }, sender.Updates
                        .Where(update => update.Kind == "job_status")
                        .Select(update => update.Sequence).ToArray());
                    Assert.Single(sender.Updates, update => update.Kind == "deployment_health");
                    await publisher.Publish(Job(1));
                    await Task.Delay(TimeSpan.FromSeconds(1));
                    Assert.Equal(3, sender.Updates.Count);

                    // An invalid sequence must exhaust retries and leave the queue usable.
                    await publisher.Publish(Job(0));
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                    var errorQueue = $"/api/queues/{virtualHost}/cloudswitch-notifications-job-status-changed_error";
                    while (true)
                    {
                        using var response = await management.GetAsync(errorQueue, timeout.Token);
                        if (response.IsSuccessStatusCode)
                        {
                            var queue = await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(
                                cancellationToken: timeout.Token);
                            if (queue.TryGetProperty("messages_ready", out var count) && count.GetInt32() == 1)
                                break;
                        }
                        await Task.Delay(500, timeout.Token);
                    }
                    await publisher.Publish(Job(3));
                    await WaitUntilAsync(() => sender.Updates.Count >= 4);
                    Assert.Equal(3, sender.Updates.Last().Sequence);
                }
                finally
                {
                    await app.StopAsync();
                }
            }

        }
        finally
        {
            using var deleted = await management.DeleteAsync($"/api/vhosts/{virtualHost}");
            deleted.EnsureSuccessStatusCode();
        }
    }

    private static IHost CreateHost(RecordingSender sender, string connection, Uri broker, string virtualHost, string[] credentials)
    {
        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder(
            new HostApplicationBuilderSettings { EnvironmentName = Environments.Development });
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Postgres"] = connection,
            ["RabbitMq:Host"] = broker.Host,
            ["RabbitMq:Port"] = broker.Port.ToString(),
            ["RabbitMq:VirtualHost"] = virtualHost,
            ["RabbitMq:Username"] = credentials[0],
            ["RabbitMq:Password"] = credentials[1],
            ["RabbitMq:WaitUntilStarted"] = "true",
            ["Authentication:Authority"] = NotificationsFactory.Issuer,
            ["Authentication:Audience"] = NotificationsFactory.Audience,
            ["Logging:LogLevel:Default"] = "Critical"
        });
        builder.Services.AddCloudSwitchNotifications(builder.Configuration, builder.Environment);
        builder.Services.RemoveAll<INotificationSender>();
        builder.Services.AddSingleton<INotificationSender>(sender);
        return builder.Build();
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        while (!condition())
            await Task.Delay(100, timeout.Token);
    }

    private static JobStatusChanged Job(long sequence) => new()
    {
        EventId = sequence == 1 ? Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa") : Guid.NewGuid(),
        CorrelationId = Guid.NewGuid(),
        OccurredAt = DateTimeOffset.UtcNow,
        JobId = Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc"),
        DeploymentId = Guid.Parse("dddddddd-dddd-dddd-dddd-dddddddddddd"),
        UserId = Guid.Parse("eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee"),
        PreviousStatus = JobStatus.Pending,
        Status = JobStatus.Running,
        Attempt = 1,
        Sequence = sequence,
        Phase = MigrationPhase.TargetValidation,
        Cutover = CutoverOutcome.NotStarted
    };

    private static DeploymentHealthChanged Health() => new()
    {
        EventId = Guid.NewGuid(),
        CorrelationId = Guid.NewGuid(),
        OccurredAt = DateTimeOffset.UtcNow,
        DeploymentId = Guid.Parse("dddddddd-dddd-dddd-dddd-dddddddddddd"),
        UserId = Guid.Parse("eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee"),
        Provider = "yandex",
        PreviousStatus = DeploymentHealthStatus.Healthy,
        Status = DeploymentHealthStatus.Unhealthy,
        IncidentId = Guid.NewGuid(),
        Sequence = 1,
        ConsecutiveFailures = 3,
        ReasonCode = "ConnectionFailure"
    };
}
