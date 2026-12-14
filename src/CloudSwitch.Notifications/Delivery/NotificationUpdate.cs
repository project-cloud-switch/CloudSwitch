using CloudSwitch.Contracts.Events;

namespace CloudSwitch.Notifications.Delivery;

public sealed record NotificationUpdate
{
    public string? TraceParent { get; init; } = System.Diagnostics.Activity.Current?.Id;
    public required string Kind { get; init; }
    public required Guid EventId { get; init; }
    public required Guid CorrelationId { get; init; }
    public required DateTimeOffset OccurredAt { get; init; }
    public required Guid DeploymentId { get; init; }
    public required Guid UserId { get; init; }
    public required long Sequence { get; init; }
    public Guid? JobId { get; init; }
    public Guid? IncidentId { get; init; }
    public string? PreviousStatus { get; init; }
    public required string Status { get; init; }
    public string? Provider { get; init; }
    public string? Phase { get; init; }
    public int? Attempt { get; init; }
    public string? Cutover { get; init; }
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
    public string? ReasonCode { get; init; }
    public int? ConsecutiveFailures { get; init; }
    public string? TargetEndpoint { get; init; }

    public static NotificationUpdate From(JobStatusChanged value) => new()
    {
        Kind = "job_status",
        EventId = value.EventId,
        CorrelationId = value.CorrelationId,
        OccurredAt = value.OccurredAt,
        DeploymentId = value.DeploymentId,
        UserId = value.UserId,
        Sequence = value.Sequence,
        JobId = value.JobId,
        PreviousStatus = value.PreviousStatus.ToString(),
        Status = value.Status.ToString(),
        Phase = value.Phase.ToString(),
        Attempt = value.Attempt,
        Cutover = value.Cutover?.ToString(),
        ErrorCode = value.ErrorCode,
        ErrorMessage = value.ErrorMessage,
        TargetEndpoint = value.TargetEndpoint
    };

    public static NotificationUpdate From(DeploymentHealthChanged value) => new()
    {
        Kind = "deployment_health",
        EventId = value.EventId,
        CorrelationId = value.CorrelationId,
        OccurredAt = value.OccurredAt,
        DeploymentId = value.DeploymentId,
        UserId = value.UserId,
        Sequence = value.Sequence,
        IncidentId = value.IncidentId,
        PreviousStatus = value.PreviousStatus.ToString(),
        Status = value.Status.ToString(),
        Provider = value.Provider,
        ReasonCode = value.ReasonCode,
        ConsecutiveFailures = value.ConsecutiveFailures
    };
}
