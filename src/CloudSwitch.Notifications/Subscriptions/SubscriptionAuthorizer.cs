using CloudSwitch.Persistence.Repositories;

namespace CloudSwitch.Notifications.Subscriptions;

public interface ISubscriptionAuthorizer
{
    Task<bool> OwnsDeploymentAsync(Guid deploymentId, Guid userId, CancellationToken cancellationToken);
    Task<bool> OwnsJobAsync(Guid jobId, Guid userId, CancellationToken cancellationToken);
}

public sealed class SubscriptionAuthorizer(DeploymentRepository deployments, JobRepository jobs) : ISubscriptionAuthorizer
{
    public Task<bool> OwnsDeploymentAsync(Guid deploymentId, Guid userId, CancellationToken cancellationToken)
        => deployments.FindOwnedAsync(deploymentId, userId, cancellationToken).ContinueWith(
            task => task.Result is not null, cancellationToken);

    public Task<bool> OwnsJobAsync(Guid jobId, Guid userId, CancellationToken cancellationToken)
        => jobs.FindOwnedAsync(jobId, userId, cancellationToken).ContinueWith(
            task => task.Result is not null, cancellationToken);
}
