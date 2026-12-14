using CloudSwitch.Notifications.Delivery;

namespace CloudSwitch.Notifications.Tests;

internal sealed class RecordingSender : INotificationSender
{
    public List<NotificationUpdate> Updates { get; } = [];
    public Exception? Exception { get; init; }
    public int FailuresRemaining { get; init; } = 1;

    public Task SendAsync(NotificationUpdate update, CancellationToken cancellationToken)
    {
        Updates.Add(update);
        return Exception is not null && Updates.Count <= FailuresRemaining
            ? Task.FromException(Exception)
            : Task.CompletedTask;
    }
}
