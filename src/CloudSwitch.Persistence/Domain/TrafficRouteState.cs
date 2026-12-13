namespace CloudSwitch.Persistence.Domain;

public sealed class TrafficRouteState
{
    public Guid Id { get; private set; }
    public Guid JobId { get; private set; }
    public Guid DeploymentId { get; private set; }
    public string Provider { get; private set; } = "";
    public string ZoneReference { get; private set; } = "";
    public string RecordName { get; private set; } = "";
    public string RecordType { get; private set; } = "";
    public string TargetEndpoint { get; private set; } = "";
    public int TtlSeconds { get; private set; }
    public string TlsMode { get; private set; } = "";
    public string? PriorState { get; private set; }
    public string DesiredState { get; private set; } = "";
    public string? ObservedState { get; private set; }
    public long FencingToken { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    private TrafficRouteState() { }

    public static TrafficRouteState Create(Guid jobId, Guid deploymentId, string provider, string zoneReference,
        string recordName, string recordType, string targetEndpoint, int ttlSeconds, string tlsMode,
        string? priorState, string desiredState, long fencingToken, DateTimeOffset now)
    {
        DomainGuard.Identity(jobId, nameof(JobId));
        DomainGuard.Identity(deploymentId, nameof(DeploymentId));
        DomainGuard.Require(!string.IsNullOrWhiteSpace(provider) && !string.IsNullOrWhiteSpace(recordName)
            && !string.IsNullOrWhiteSpace(recordType) && !string.IsNullOrWhiteSpace(targetEndpoint)
            && !string.IsNullOrWhiteSpace(desiredState) && ttlSeconds is >= 1 and <= 300
            && tlsMode is "full_strict" or "full" or "flexible" or "off", "Traffic route state is invalid.");
        return new TrafficRouteState
        {
            Id = Guid.NewGuid(), JobId = jobId, DeploymentId = deploymentId,
            Provider = provider, ZoneReference = zoneReference, RecordName = recordName,
            RecordType = recordType, TargetEndpoint = targetEndpoint, TtlSeconds = ttlSeconds,
            TlsMode = tlsMode, PriorState = priorState, DesiredState = desiredState,
            FencingToken = fencingToken, CreatedAt = now, UpdatedAt = now
        };
    }

    public void Observe(string observedState, long fencingToken, DateTimeOffset now)
    {
        DomainGuard.Require(!string.IsNullOrWhiteSpace(observedState), "Observed routing state is required.");
        DomainGuard.Require(fencingToken >= FencingToken, "The routing fencing token is stale.");
        ObservedState = observedState;
        FencingToken = fencingToken;
        UpdatedAt = now;
    }
}
