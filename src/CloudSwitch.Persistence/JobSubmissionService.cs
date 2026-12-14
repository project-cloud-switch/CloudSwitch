using CloudSwitch.Persistence.Domain;
using MassTransit;
using CloudSwitch.Persistence.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace CloudSwitch.Persistence;

public enum RejectionKind { NotFound, Invalid, Conflict }
public sealed class OperationRejectedException(RejectionKind kind, string code, string message) : Exception(message)
{
    public RejectionKind Kind { get; } = kind;
    public string Code { get; } = code;
}

public sealed record SubmitJob(Guid DeploymentId, Guid UserId, Guid TargetConfigurationId,
    JobTrigger Trigger, string? IdempotencyKey, Guid? IncidentId, Guid CorrelationId, long? HealthSequence = null);
public sealed record SubmissionResult(Job Job, bool Created);

/// <summary>Shared by API and Doctor. All creation and outbox writes use this DbContext transaction.</summary>
public sealed class JobSubmissionService(
    DeploymentRepository deployments,
    TargetRepository targets,
    JobRepository jobs,
    UnitOfWork unitOfWork,
    IPublishEndpoint publisher,
    ApprovedModules modules,
    IOptions<AccessOptions> access,
    IOptions<SourceOptions> sources,
    CloudSwitchDbContext? db = null)
{
    private readonly CloudSwitchDbContext database = db ?? unitOfWork.Db;
    public async Task<SubmissionResult> SubmitAsync(SubmitJob command, CancellationToken ct)
    {
        if (command.DeploymentId == Guid.Empty || command.UserId == Guid.Empty || command.TargetConfigurationId == Guid.Empty
            || command.CorrelationId == Guid.Empty || !Enum.IsDefined(command.Trigger))
            throw Reject(RejectionKind.Invalid, "invalid_job", "Job identities and trigger must be valid.");
        if (command.Trigger == JobTrigger.Manual && (string.IsNullOrWhiteSpace(command.IdempotencyKey)
            || command.IdempotencyKey.Length > 128 || command.IncidentId is not null))
            throw Reject(RejectionKind.Invalid, "invalid_idempotency_key", "Manual jobs require an Idempotency-Key of at most 128 characters and no incident.");
        if (command.Trigger == JobTrigger.Automatic && (command.IncidentId is null || command.IncidentId == Guid.Empty
            || command.IdempotencyKey is not null || command.HealthSequence is null or <= 0))
            throw Reject(RejectionKind.Invalid, "invalid_incident", "Automatic jobs require an incident and observed health sequence.");

        await using var transaction = await unitOfWork.BeginDeploymentTransactionAsync(command.DeploymentId, ct);
        var deployment = await deployments.FindOwnedAsync(command.DeploymentId, command.UserId, ct, includeDeleted: true)
            ?? throw Reject(RejectionKind.NotFound, "deployment_not_found", "Deployment was not found.");

        var previous = await jobs.FindPreviousSubmissionAsync(
            command.DeploymentId, command.Trigger, command.IdempotencyKey, command.IncidentId, ct);
        if (previous is not null)
        {
            if (previous.TargetConfigurationId != command.TargetConfigurationId)
                throw Reject(RejectionKind.Conflict, "idempotency_conflict", "This submission key was already used with a different target.");
            return new SubmissionResult(previous, false);
        }

        if (deployment.IsDeleted)
            throw Reject(RejectionKind.NotFound, "deployment_not_found", "Deployment was not found.");
        if (await jobs.HasActiveAsync(deployment.Id, ct))
            throw Reject(RejectionKind.Conflict, "active_job_exists", "A migration is already active for this deployment.");

        var traffic = deployment.Definition.Traffic;
        var recordName = traffic.RecordName;
        var normalizedEntrypoint = TrafficGuard.NormalizeEntrypoint(traffic.Driver, traffic.ZoneReference, recordName);

        if (database.Database.IsNpgsql())
        {
            await database.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT pg_advisory_xact_lock(hashtextextended({normalizedEntrypoint}, 0))", ct);
        }

        var target = await targets.FindAsync(deployment.Id, command.TargetConfigurationId, ct)
            ?? throw Reject(RejectionKind.NotFound, "target_not_found", "Target configuration was not found.");
        var approved = modules.Find(target.Configuration.ModuleId, target.Configuration.Provider);
        if (approved is null || approved.Source != target.Configuration.ModuleSource || approved.Revision != target.Configuration.ModuleRevision
            || target.Configuration.Inputs.Keys.Except(approved.AllowedInputs).Any()
            || approved.ValidateInputs(target.Configuration.Inputs) is not null)
            throw Reject(RejectionKind.Conflict, "target_not_approved", "The target module is no longer approved. Update the target before submitting.");

        var credentials = deployment.Definition.Application.SecretReferences.Values
            .Concat(target.Configuration.SecretReferences.Values)
            .Concat(new[] { deployment.Definition.Application.ImagePullSecretReference, deployment.Definition.Traffic.CredentialReference });
        if (credentials.Any(reference => reference is not null && !reference.StartsWith("vault://", StringComparison.Ordinal)))
            throw Reject(RejectionKind.Conflict, "vault_reference_required", "Update legacy credential references to vault://path#key before submitting a new job.");

        if (ReferenceAccess.FindDenied(deployment.UserId,
            ReferenceAccess.Collect(deployment.Definition).Concat(ReferenceAccess.Collect(target.Configuration)),
            deployment.Definition.Traffic, access.Value, "traffic") is not null)
            {
                throw Reject(RejectionKind.Conflict, "reference_access_denied",
                    "A credential or DNS zone reference is not permitted for this account. Update the configuration before submitting.");
            }

        var trafficGuard = await database.TrafficGuards
            .Where(g => (g.NormalizedEntrypoint == normalizedEntrypoint || g.DeploymentId == deployment.Id)
                && (g.State == TrafficGuardState.Active || g.State == TrafficGuardState.Uncertain))
            .FirstOrDefaultAsync(ct);
        if (trafficGuard is not null)
        {
            throw Reject(RejectionKind.Conflict,
                trafficGuard.State == TrafficGuardState.Uncertain ? "traffic_state_uncertain" : "traffic_entrypoint_busy",
                trafficGuard.State == TrafficGuardState.Uncertain
                    ? $"Traffic routing for '{trafficGuard.RecordName}' is uncertain and requires authorized reconciliation."
                    : $"Traffic routing for '{trafficGuard.RecordName}' is already owned by an active migration.");
        }

        var runtime = await deployments.FindRuntimeAsync(deployment.Id, ct);
        var source = new SourceDeploymentSnapshot(
            runtime?.Provider ?? deployment.Definition.SourceProvider,
            runtime?.Endpoint ?? deployment.Definition.SourceEndpoint,
            runtime?.Revision ?? 0);
        if (source.Provider == target.Configuration.Provider)
            throw Reject(RejectionKind.Conflict, "target_is_active", "Choose a target provider different from the currently active provider.");

        var sourceRule = sources.Value.Find(source.Provider);
        if (sourceRule is null)
            throw Reject(RejectionKind.Conflict, "unsupported_provider_combination",
                "Migration from the active provider is not supported.");
        if (!sourceRule.AllowsTarget(target.Configuration.Provider))
            throw Reject(RejectionKind.Conflict, "unsupported_provider_combination",
                "Migration between the active source provider and the selected target provider is not supported.");

        var activeIsOriginalSource = source.Provider == deployment.Definition.SourceProvider;
        if (activeIsOriginalSource && deployment.Definition.SourceResource is null)
            throw Reject(RejectionKind.Conflict, "source_identity_required",
                "Update the deployment with its source resource before submitting a migration.");

        source = source with { Resource = activeIsOriginalSource ? deployment.Definition.SourceResource : null };
        if (command.Trigger == JobTrigger.Automatic)
        {
            var health = await deployments.FindHealthAsync(deployment.Id, ct);
            var incident = await deployments.FindIncidentAsync(deployment.Id, command.IncidentId, ct);
            if (!deployment.Definition.MonitoringEnabled || deployment.Definition.Recovery.Mode != RecoveryMode.Automatic
                || deployment.Definition.Recovery.TargetConfigurationId != target.Id || incident is null || incident.ResolvedAt is not null
                || health is null || health.Status != DeploymentHealthStatus.Unhealthy || health.IncidentId != command.IncidentId
                || health.Sequence != command.HealthSequence || health.ConfigurationRevision != deployment.ObservationRevision
                || health.RuntimeRevision != source.RuntimeRevision)
                throw Reject(RejectionKind.Conflict, "stale_recovery", "The recovery policy or current health no longer permits this automatic job.");
        }

        var now = DateTimeOffset.UtcNow;
        var specification = new DeploymentSpecification(
            deployment.Name, deployment.Definition.Application.Image, deployment.Definition.Environment,
            target.Configuration.Provider, new MigrationSpecification(deployment.Revision, source, target.Configuration,
                deployment.Definition.Application, deployment.Definition.HealthCheck, deployment.Definition.Traffic));
        var job = Job.Create(deployment.Id, deployment.UserId, specification, command.Trigger,
            command.IdempotencyKey, command.IncidentId, command.CorrelationId, now);
        var request = job.Request.ToContract();
        jobs.Add(job);
        database.TrafficGuards.Add(TrafficGuard.Create(deployment.Id, deployment.Definition.Traffic.Driver,
            deployment.Definition.Traffic.ZoneReference, recordName, job.Id, now));
        using var activity = CloudSwitch.Persistence.Diagnostics.CloudSwitchTelemetry.ActivitySource.StartActivity("DeploymentRequested.Publish");
        activity?.SetTag("cloudswitch.job_id", job.Id);
        activity?.SetTag("cloudswitch.correlation_id", request.CorrelationId);
        await publisher.Publish(request, publish =>
        {
            publish.MessageId = request.EventId;
            publish.CorrelationId = request.CorrelationId;
        }, ct);
        await unitOfWork.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return new SubmissionResult(job, true);
    }

    private static OperationRejectedException Reject(RejectionKind kind, string code, string message) => new(kind, code, message);
}
