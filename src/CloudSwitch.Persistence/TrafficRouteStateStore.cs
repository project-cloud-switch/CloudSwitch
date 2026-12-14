using CloudSwitch.Persistence.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace CloudSwitch.Persistence;

public interface ITrafficRouteStateStore
{
    Task<TrafficRouteState?> FindAsync(Guid jobId, CancellationToken cancellationToken);
    Task<TrafficRouteState> RecordDesiredAsync(
        Guid jobId, Guid deploymentId, string workerId, long fencingToken,
        string provider, string zoneReference, string recordName, string recordType,
        string targetEndpoint, int ttlSeconds, string tlsMode, string? priorState,
        string desiredState, CancellationToken cancellationToken);
    Task<TrafficRouteState> RecordObservedAsync(
        Guid jobId, string workerId, long fencingToken, string observedState,
        CancellationToken cancellationToken);
}

public sealed class TrafficRouteStateStore(IServiceScopeFactory scopes) : ITrafficRouteStateStore
{
    public async Task<TrafficRouteState?> FindAsync(Guid jobId, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CloudSwitchDbContext>();
        return await db.TrafficRouteStates.AsNoTracking().SingleOrDefaultAsync(item => item.JobId == jobId, cancellationToken);
    }

    public async Task<TrafficRouteState> RecordDesiredAsync(
        Guid jobId, Guid deploymentId, string workerId, long fencingToken,
        string provider, string zoneReference, string recordName, string recordType,
        string targetEndpoint, int ttlSeconds, string tlsMode, string? priorState,
        string desiredState, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CloudSwitchDbContext>();
        await RequireFencingAsync(db, jobId, workerId, fencingToken, cancellationToken);
        var existing = await db.TrafficRouteStates.SingleOrDefaultAsync(item => item.JobId == jobId, cancellationToken);
        if (existing is not null)
        {
            if (existing.DeploymentId != deploymentId || existing.Provider != provider
                || existing.ZoneReference != zoneReference || existing.RecordName != recordName
                || existing.RecordType != recordType || existing.TargetEndpoint != targetEndpoint
                || existing.TtlSeconds != ttlSeconds || existing.TlsMode != tlsMode
                || existing.PriorState != priorState || existing.DesiredState != desiredState)
                throw new InvalidOperationException("The persisted routing intent does not match the frozen execution input.");
            return existing;
        }
        var state = TrafficRouteState.Create(jobId, deploymentId, provider, zoneReference,
            recordName, recordType, targetEndpoint, ttlSeconds, tlsMode, priorState, desiredState, fencingToken,
            DateTimeOffset.UtcNow);
        db.TrafficRouteStates.Add(state);
        await db.SaveChangesAsync(cancellationToken);
        return state;
    }

    public async Task<TrafficRouteState> RecordObservedAsync(
        Guid jobId, string workerId, long fencingToken, string observedState,
        CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CloudSwitchDbContext>();
        await RequireFencingAsync(db, jobId, workerId, fencingToken, cancellationToken);
        var state = await db.TrafficRouteStates.SingleOrDefaultAsync(item => item.JobId == jobId, cancellationToken)
            ?? throw new InvalidOperationException("The desired routing state must be persisted before observing it.");
        state.Observe(observedState, fencingToken, DateTimeOffset.UtcNow);
        await db.SaveChangesAsync(cancellationToken);
        return state;
    }

    private static async Task RequireFencingAsync(CloudSwitchDbContext db, Guid jobId, string workerId,
        long fencingToken, CancellationToken cancellationToken)
    {
        var now = await db.Database.SqlQuery<DateTimeOffset>($"SELECT clock_timestamp() AS \"Value\"").SingleAsync(cancellationToken);
        var owns = await db.Jobs.AnyAsync(job => job.Id == jobId && job.LeaseOwner == workerId
            && job.FencingToken == fencingToken && job.LeaseExpiresAt > now, cancellationToken);
        if (!owns)
            throw new InvalidOperationException("The routing mutation is not owned by the current worker lease.");
    }
}
