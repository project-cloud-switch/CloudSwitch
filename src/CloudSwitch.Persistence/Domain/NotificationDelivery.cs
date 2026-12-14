namespace CloudSwitch.Persistence.Domain;

public enum NotificationKind { JobStatus = 1, DeploymentHealth = 2 }
public enum NotificationDeliveryState { Received = 1, Sent = 2, Skipped = 3 }

public sealed class NotificationDelivery
{
    public Guid EventId { get; private set; }
    public NotificationKind Kind { get; private set; }
    public Guid AggregateId { get; private set; }
    public long Sequence { get; private set; }
    public Guid UserId { get; private set; }
    public Guid DeploymentId { get; private set; }
    public string Payload { get; private set; } = "";
    public NotificationDeliveryState State { get; private set; }
    public DateTimeOffset OccurredAt { get; private set; }
    public DateTimeOffset ReceivedAt { get; private set; }
    public DateTimeOffset? CompletedAt { get; private set; }

    private NotificationDelivery() { }

    public static NotificationDelivery Receive(Guid eventId, NotificationKind kind, Guid aggregateId, long sequence,
        Guid userId, Guid deploymentId, string payload, DateTimeOffset occurredAt, DateTimeOffset receivedAt)
    {
        DomainGuard.Identity(eventId, nameof(EventId));
        DomainGuard.Identity(aggregateId, nameof(AggregateId));
        DomainGuard.Identity(userId, nameof(UserId));
        DomainGuard.Identity(deploymentId, nameof(DeploymentId));
        DomainGuard.Require(Enum.IsDefined(kind) && sequence > 0 && !string.IsNullOrWhiteSpace(payload),
            "Notification delivery identity or sequence is invalid.");
        return new NotificationDelivery
        {
            EventId = eventId, Kind = kind, AggregateId = aggregateId, Sequence = sequence,
            UserId = userId, DeploymentId = deploymentId, Payload = payload,
            State = NotificationDeliveryState.Received, OccurredAt = occurredAt, ReceivedAt = receivedAt
        };
    }

    public void MarkSent(DateTimeOffset now)
    {
        DomainGuard.Require(State == NotificationDeliveryState.Received, "Only a received notification can be sent.");
        State = NotificationDeliveryState.Sent;
        CompletedAt = now;
    }

    public void MarkSkipped(DateTimeOffset now)
    {
        DomainGuard.Require(State == NotificationDeliveryState.Received, "Only a received notification can be skipped.");
        State = NotificationDeliveryState.Skipped;
        CompletedAt = now;
    }
}

public sealed class NotificationCursor
{
    public NotificationKind Kind { get; private set; }
    public Guid AggregateId { get; private set; }
    public long LastSequence { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    private NotificationCursor() { }

    public static NotificationCursor Create(NotificationKind kind, Guid aggregateId, DateTimeOffset now)
        => new() { Kind = kind, AggregateId = aggregateId, LastSequence = 0, UpdatedAt = now };

    public void Advance(long sequence, DateTimeOffset now)
    {
        DomainGuard.Require(sequence == LastSequence + 1, "Notification sequence must advance by one.");
        LastSequence = sequence;
        UpdatedAt = now;
    }
}
