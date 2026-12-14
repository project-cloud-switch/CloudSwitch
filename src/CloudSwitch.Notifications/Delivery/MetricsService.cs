using CloudSwitch.Notifications.Infrastructure;
using CloudSwitch.Persistence;
using CloudSwitch.Persistence.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Domain = CloudSwitch.Persistence.Domain;

namespace CloudSwitch.Notifications.Delivery;

public sealed class MetricsService(
    IServiceScopeFactory scopes,
    CloudSwitchMetrics metrics,
    IOptions<RabbitMqOptions> rabbit,
    IConfiguration configuration,
    ILogger<MetricsService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<CloudSwitchDbContext>();
                var pending = await db.Jobs.CountAsync(job =>
                    job.Status == Domain.JobStatus.Pending || job.Status == Domain.JobStatus.Running, stoppingToken);
                metrics.SetTasksPending(pending);
                var queues = await RabbitMqMetrics.ReadQueueLengthsAsync(
                    new Uri(configuration.GetValue("RabbitMq:ManagementUrl", "http://localhost:15672")!),
                    rabbit.Value.VirtualHost, rabbit.Value.Username, rabbit.Value.Password, stoppingToken);
                foreach (var (queue, length) in queues)
                    metrics.SetQueueLength(queue, length);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception error)
            {
                logger.LogWarning("Notification metrics collection failed: category={Category}.", SafeDiagnostics.Categorize(error));
            }
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
        }
    }
}
