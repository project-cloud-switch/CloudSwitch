using System.Security.Claims;
using Microsoft.AspNetCore.Http.Features;
using CloudSwitch.Notifications.Authentication;
using CloudSwitch.Notifications.Subscriptions;
using Microsoft.AspNetCore.SignalR;
using Xunit;

namespace CloudSwitch.Notifications.Tests;

public sealed class HubSubscriptionTests
{
    [Fact]
    public async Task Connection_and_reconnect_subscribe_only_to_the_own_user_group()
    {
        var first = Hub("first");
        await first.Hub.OnConnectedAsync();
        Assert.Contains(first.Groups.Actions, item => item.ConnectionId == "first"
            && item.Group == UpdatesHub.UserGroup(NotificationsFactory.OwnerId));

        var second = Hub("second");
        await second.Hub.OnConnectedAsync();
        Assert.Contains(second.Groups.Actions, item => item.ConnectionId == "second"
            && item.Group == UpdatesHub.UserGroup(NotificationsFactory.OwnerId));
        await Assert.ThrowsAsync<HubException>(() => second.Hub.SubscribeUser(NotificationsFactory.OtherId));
    }

    [Fact]
    public async Task Owned_deployment_and_job_are_allowed_but_foreign_ids_are_rejected()
    {
        var context = Hub();
        await context.Hub.SubscribeDeployment(NotificationsFactory.OwnedResourceId);
        await context.Hub.SubscribeJob(NotificationsFactory.OwnedResourceId);
        Assert.Contains(context.Groups.Actions, item => item.Group == UpdatesHub.DeploymentGroup(NotificationsFactory.OwnedResourceId));
        Assert.Contains(context.Groups.Actions, item => item.Group == UpdatesHub.JobGroup(NotificationsFactory.OwnedResourceId));

        var foreign = Guid.NewGuid();
        await Assert.ThrowsAsync<HubException>(() => context.Hub.SubscribeDeployment(foreign));
        await Assert.ThrowsAsync<HubException>(() => context.Hub.SubscribeJob(foreign));
        await Assert.ThrowsAsync<HubException>(() => context.Hub.SubscribeUser(NotificationsFactory.OtherId));
    }

    private static (UpdatesHub Hub, TestHubCallerContext Context, RecordingGroups Groups) Hub(string connectionId = "test")
    {
        var account = new NotificationsFactory.TestCurrentAccount(new StaticCurrentUser("owner"));
        var hub = new UpdatesHub(account, new NotificationsFactory.TestSubscriptionAuthorizer());
        var context = new TestHubCallerContext(connectionId);
        var groups = new RecordingGroups();
        hub.Context = context;
        hub.Groups = groups;
        return (hub, context, groups);
    }

    private sealed class StaticCurrentUser(string subject) : ICurrentUser
    {
        public ExternalIdentity? Identity { get; } = new(NotificationsFactory.Issuer, subject, "test-user");
    }

    private sealed class TestHubCallerContext(string connectionId) : HubCallerContext
    {
        public override string ConnectionId { get; } = connectionId;
        public override ClaimsPrincipal? User { get; } = new ClaimsPrincipal(
            new ClaimsIdentity(new[] { new Claim("iss", NotificationsFactory.Issuer), new Claim("sub", "owner") }, "test"));
        public override IDictionary<object, object?> Items { get; } = new Dictionary<object, object?>();
        public override CancellationToken ConnectionAborted { get; } = CancellationToken.None;
        public override string? UserIdentifier => "owner";
        public override IFeatureCollection Features { get; } = new FeatureCollection();
        public override void Abort() { }
    }

    private sealed class RecordingGroups : IGroupManager
    {
        public List<(string ConnectionId, string Group)> Actions { get; } = [];
        public Task AddToGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
        {
            Actions.Add((connectionId, groupName));
            return Task.CompletedTask;
        }
        public Task RemoveFromGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
        {
            Actions.Add((connectionId, groupName));
            return Task.CompletedTask;
        }
    }
}
