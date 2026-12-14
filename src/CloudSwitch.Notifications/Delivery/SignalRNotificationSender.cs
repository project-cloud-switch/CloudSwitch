using CloudSwitch.Notifications.Subscriptions;
using Microsoft.AspNetCore.SignalR;

namespace CloudSwitch.Notifications.Delivery;

public interface INotificationSender
{
    Task SendAsync(NotificationUpdate update, CancellationToken cancellationToken);
}

public sealed class SignalRNotificationSender(IHubContext<UpdatesHub> hub) : INotificationSender
{
    public async Task SendAsync(NotificationUpdate update, CancellationToken cancellationToken)
    {
        using var activity = CloudSwitch.Persistence.Diagnostics.CloudSwitchTelemetry.ActivitySource
            .StartActivity("SignalR.notification", System.Diagnostics.ActivityKind.Producer);
        activity?.SetTag("cloudswitch.correlation_id", update.CorrelationId);
        activity?.SetTag("cloudswitch.event_id", update.EventId);
        var groups = new List<string>
        {
            UpdatesHub.UserGroup(update.UserId),
            UpdatesHub.DeploymentGroup(update.DeploymentId)
        };
        if (update.JobId is { } jobId)
            groups.Add(UpdatesHub.JobGroup(jobId));
        await hub.Clients.Groups(groups).SendAsync("notification", update, cancellationToken);
    }
}
