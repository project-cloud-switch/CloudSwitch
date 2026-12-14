using CloudSwitch.Notifications.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace CloudSwitch.Notifications.Subscriptions;

[Authorize]
public sealed class UpdatesHub(ICurrentAccount accounts, ISubscriptionAuthorizer authorizer) : Hub
{
    // Long polling can dispatch hub callbacks outside the original HTTP request.
    private System.Security.Claims.ClaimsPrincipal Caller =>
        Context.User ?? throw new HubException("An authenticated caller is required.");

    public override async Task OnConnectedAsync()
    {
        var account = await accounts.GetAsync(Context.ConnectionAborted, Caller);
        await Groups.AddToGroupAsync(Context.ConnectionId, UserGroup(account.Id), Context.ConnectionAborted);
        await base.OnConnectedAsync();
    }

    public async Task SubscribeUser(Guid userId)
    {
        var ownedUserId = await RequireUserAsync(userId, Context.ConnectionAborted);
        await Groups.AddToGroupAsync(Context.ConnectionId, UserGroup(ownedUserId), Context.ConnectionAborted);
    }

    public async Task UnsubscribeUser(Guid userId)
    {
        var ownedUserId = await RequireUserAsync(userId, Context.ConnectionAborted);
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, UserGroup(ownedUserId), Context.ConnectionAborted);
    }

    public async Task SubscribeDeployment(Guid deploymentId)
    {
        var account = await accounts.GetAsync(Context.ConnectionAborted, Caller);
        if (!await authorizer.OwnsDeploymentAsync(deploymentId, account.Id, Context.ConnectionAborted))
            throw new HubException("Deployment subscription is not permitted.");
        await Groups.AddToGroupAsync(Context.ConnectionId, DeploymentGroup(deploymentId), Context.ConnectionAborted);
    }

    public async Task UnsubscribeDeployment(Guid deploymentId)
        => await Groups.RemoveFromGroupAsync(Context.ConnectionId, DeploymentGroup(deploymentId), Context.ConnectionAborted);

    public async Task SubscribeJob(Guid jobId)
    {
        var account = await accounts.GetAsync(Context.ConnectionAborted, Caller);
        if (!await authorizer.OwnsJobAsync(jobId, account.Id, Context.ConnectionAborted))
            throw new HubException("Job subscription is not permitted.");
        await Groups.AddToGroupAsync(Context.ConnectionId, JobGroup(jobId), Context.ConnectionAborted);
    }

    public async Task UnsubscribeJob(Guid jobId)
        => await Groups.RemoveFromGroupAsync(Context.ConnectionId, JobGroup(jobId), Context.ConnectionAborted);

    private async Task<Guid> RequireUserAsync(Guid userId, CancellationToken cancellationToken)
    {
        var account = await accounts.GetAsync(cancellationToken, Caller);
        return userId == account.Id ? userId : throw new HubException("User subscription is not permitted.");
    }

    public static string UserGroup(Guid userId) => $"user:{userId:D}";
    public static string DeploymentGroup(Guid deploymentId) => $"deployment:{deploymentId:D}";
    public static string JobGroup(Guid jobId) => $"job:{jobId:D}";
}
