using CloudSwitch.Contracts.Events;
using MassTransit;

namespace CloudSwitch.Notifications.Delivery;

public sealed class JobStatusChangedConsumer(INotificationDeliveryService delivery) : IConsumer<JobStatusChanged>
{
    public Task Consume(ConsumeContext<JobStatusChanged> context)
        => delivery.AcceptAsync(context.Message, context.CancellationToken);
}

public sealed class DeploymentHealthChangedConsumer(INotificationDeliveryService delivery) : IConsumer<DeploymentHealthChanged>
{
    public Task Consume(ConsumeContext<DeploymentHealthChanged> context)
        => delivery.AcceptAsync(context.Message, context.CancellationToken);
}
