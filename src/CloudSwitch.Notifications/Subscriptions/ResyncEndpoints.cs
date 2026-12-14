using CloudSwitch.Contracts;
using CloudSwitch.Contracts.Events;
using CloudSwitch.Notifications.Authentication;
using CloudSwitch.Persistence;
using CloudSwitch.Persistence.Repositories;
using Microsoft.Extensions.Options;

namespace CloudSwitch.Notifications.Subscriptions;

public sealed record IncidentSnapshot(Guid Id, DateTimeOffset StartedAt, DateTimeOffset? ResolvedAt);
public sealed record DeploymentResyncResponse(
    Guid DeploymentId,
    string Provider,
    Uri Endpoint,
    DeploymentHealthStatus Status,
    long Sequence,
    Guid? IncidentId,
    DateTimeOffset? ObservedAt,
    IReadOnlyList<IncidentSnapshot> Incidents);

public static class ResyncEndpoints
{
    public static void MapNotificationsResyncEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v1/resync/jobs/{jobId:guid}", async (
            Guid jobId, ICurrentAccount accounts, JobRepository jobs, long? afterSequence, int? limit,
            CancellationToken cancellationToken) =>
        {
            if (afterSequence < 0 || limit is < 1 or > 100)
                return Results.BadRequest();
            var account = await accounts.GetAsync(cancellationToken);
            if (await jobs.FindOwnedAsync(jobId, account.Id, cancellationToken) is null)
                return Results.NotFound();
            var events = await jobs.ListEventsAsync(jobId, afterSequence ?? 0, limit ?? 100, cancellationToken);
            return Results.Ok(events.Select(item => item.Event.ToContract()).ToList());
        });

        app.MapGet("/api/v1/resync/deployments/{deploymentId:guid}", async (
            Guid deploymentId, ICurrentAccount accounts, DeploymentRepository deployments,
            IOptions<HealthObservationOptions> healthOptions, CancellationToken cancellationToken) =>
        {
            var account = await accounts.GetAsync(cancellationToken);
            var deployment = await deployments.FindOwnedAsync(deploymentId, account.Id, cancellationToken);
            if (deployment is null)
                return Results.NotFound();
            var runtime = await deployments.FindRuntimeAsync(deploymentId, cancellationToken);
            var observation = await deployments.FindHealthAsync(deploymentId, cancellationToken);
            var maximumAge = TimeSpan.FromSeconds(deployment.Definition.HealthCheck.IntervalSeconds
                * (double)healthOptions.Value.FreshnessMultiplier);
            var current = observation is not null
                && observation.ConfigurationRevision == deployment.ObservationRevision
                && observation.RuntimeRevision == (runtime?.Revision ?? 0)
                && DateTimeOffset.UtcNow - observation.ObservedAt <= maximumAge
                ? observation : null;
            var incidents = await deployments.ListIncidentsAsync(deploymentId, 0, 100, cancellationToken);
            return Results.Ok(new DeploymentResyncResponse(
                deploymentId,
                runtime?.Provider ?? deployment.Definition.SourceProvider,
                runtime?.Endpoint ?? deployment.Definition.SourceEndpoint,
                current?.Status is { } status
                    ? ContractMapping.ConvertEnum<DeploymentHealthStatus>(status)
                    : DeploymentHealthStatus.Unknown,
                observation?.Sequence ?? 0,
                current?.IncidentId,
                current?.ObservedAt,
                incidents.Select(item => new IncidentSnapshot(item.Id, item.StartedAt, item.ResolvedAt)).ToList()));
        });
    }
}
