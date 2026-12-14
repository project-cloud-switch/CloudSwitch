using CloudSwitch.Contracts.Events;
using CloudSwitch.Persistence.Diagnostics;
using MassTransit;

namespace CloudSwitch.Notifications.Delivery;

public sealed class JobStatusChangedConsumer(INotificationDeliveryService delivery, CloudSwitchMetrics? metrics = null) : IConsumer<JobStatusChanged>
{
    public async Task Consume(ConsumeContext<JobStatusChanged> context)
    {
        using var activity = CloudSwitchTelemetry.ActivitySource.StartActivity("Notifications.JobStatus");
        activity?.SetTag("cloudswitch.event_id", context.Message.EventId);
        activity?.SetTag("cloudswitch.correlation_id", context.Message.CorrelationId);
        activity?.SetTag("cloudswitch.sequence", context.Message.Sequence);
        metrics?.ObserveOutboxLag(DateTimeOffset.UtcNow - context.Message.OccurredAt);
        await delivery.AcceptAsync(context.Message, context.CancellationToken);
    }
}

public sealed class DeploymentHealthChangedConsumer(INotificationDeliveryService delivery, CloudSwitchMetrics? metrics = null) : IConsumer<DeploymentHealthChanged>
{
    public async Task Consume(ConsumeContext<DeploymentHealthChanged> context)
    {
        using var activity = CloudSwitchTelemetry.ActivitySource.StartActivity("Notifications.DeploymentHealth");
        activity?.SetTag("cloudswitch.event_id", context.Message.EventId);
        activity?.SetTag("cloudswitch.correlation_id", context.Message.CorrelationId);
        activity?.SetTag("cloudswitch.sequence", context.Message.Sequence);
        metrics?.ObserveOutboxLag(DateTimeOffset.UtcNow - context.Message.OccurredAt);
        await delivery.AcceptAsync(context.Message, context.CancellationToken);
    }
}
