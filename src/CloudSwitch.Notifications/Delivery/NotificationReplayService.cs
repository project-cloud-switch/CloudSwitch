using CloudSwitch.Persistence.Diagnostics;

namespace CloudSwitch.Notifications.Delivery;

public sealed class NotificationReplayService(
    IServiceScopeFactory scopes,
    ILogger<NotificationReplayService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<INotificationDeliveryService>()
                .ReplayPendingAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        catch (Exception error)
        {
            logger.LogWarning("Notification replay could not start: category={Category}.", SafeDiagnostics.Categorize(error));
        }
    }
}
