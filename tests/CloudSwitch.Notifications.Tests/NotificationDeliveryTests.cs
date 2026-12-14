using CloudSwitch.Contracts;
using CloudSwitch.Contracts.Events;
using CloudSwitch.Notifications.Delivery;
using CloudSwitch.Persistence;
using Microsoft.EntityFrameworkCore;
using Domain = CloudSwitch.Persistence.Domain;
using Xunit;

namespace CloudSwitch.Notifications.Tests;

[Trait("Category", "ExternalIntegration")]
public sealed class NotificationDeliveryTests
{
    [Fact]
    public async Task Broker_redelivery_resumes_pending_send_without_restart()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CLOUDSWITCH_TEST_POSTGRES")))
            return;
        await using var fixture = new NotificationsPostgresFixture();
        await fixture.InitializeAsync();
        var sender = new RecordingSender { Exception = new InvalidOperationException("Transient send failure") };
        var first = Job(1);
        await using (var db = fixture.CreateDb())
        {
            var service = new NotificationDeliveryService(db, sender);
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.AcceptAsync(first, CancellationToken.None));
        }

        await using var retryDb = fixture.CreateDb();
        var retry = new NotificationDeliveryService(retryDb, sender);
        await retry.AcceptAsync(first, CancellationToken.None);
        await retry.AcceptAsync(first, CancellationToken.None);

        Assert.Equal(2, sender.Updates.Count);
        Assert.Equal(Domain.NotificationDeliveryState.Sent, (await retryDb.NotificationDeliveries.SingleAsync()).State);
        Assert.Equal(1, (await retryDb.NotificationCursors.SingleAsync()).LastSequence);
    }

    [Fact]
    public async Task Out_of_order_duplicates_and_restart_preserve_per_job_sequence()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CLOUDSWITCH_TEST_POSTGRES")))
            return;
        await using var fixture = new NotificationsPostgresFixture();
        await fixture.InitializeAsync();
        var sender = new RecordingSender();
        await using var db = fixture.CreateDb();
        var service = new NotificationDeliveryService(db, sender);
        var second = Job(2);
        await service.AcceptAsync(second, CancellationToken.None);
        Assert.Empty(sender.Updates);

        var first = Job(1);
        await service.AcceptAsync(first, CancellationToken.None);
        Assert.Equal(new long[] { 1, 2 }, sender.Updates.Select(update => update.Sequence).ToArray());
        await service.AcceptAsync(first, CancellationToken.None);
        Assert.Equal(2, sender.Updates.Count);

        await using var restartedDb = fixture.CreateDb();
        var restarted = new NotificationDeliveryService(restartedDb, sender);
        await restarted.ReplayPendingAsync(CancellationToken.None);
        Assert.Equal(2, sender.Updates.Count);
        Assert.Equal(2, (await db.NotificationCursors.SingleAsync()).LastSequence);
    }

    [Fact]
    public async Task Crash_after_send_before_cursor_commit_is_replayed_at_least_once()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CLOUDSWITCH_TEST_POSTGRES")))
            return;
        await using var fixture = new NotificationsPostgresFixture();
        await fixture.InitializeAsync();
        var failing = new RecordingSender { Exception = new InvalidOperationException("Synthetic send crash.") };
        await using var db = fixture.CreateDb();
        var service = new NotificationDeliveryService(db, failing);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.AcceptAsync(Job(1), CancellationToken.None));
        Assert.Equal(Domain.NotificationDeliveryState.Received, (await db.NotificationDeliveries.SingleAsync()).State);
        Assert.Equal(0, await db.NotificationCursors.CountAsync());

        await using var replayDb = fixture.CreateDb();
        var replay = new NotificationDeliveryService(replayDb, failing);
        await replay.ReplayPendingAsync(CancellationToken.None);
        Assert.Equal(2, failing.Updates.Count);
        Assert.Equal(Domain.NotificationDeliveryState.Sent, (await replayDb.NotificationDeliveries.SingleAsync()).State);
        Assert.Equal(1, (await replayDb.NotificationCursors.SingleAsync()).LastSequence);
    }

    [Fact]
    public async Task NotifyOnly_health_event_is_delivered_without_a_migration_job()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CLOUDSWITCH_TEST_POSTGRES")))
            return;
        await using var fixture = new NotificationsPostgresFixture();
        await fixture.InitializeAsync();
        var sender = new RecordingSender();
        await using var db = fixture.CreateDb();
        var service = new NotificationDeliveryService(db, sender);
        var health = Health();
        await service.AcceptAsync(health, CancellationToken.None);

        var update = Assert.Single(sender.Updates);
        Assert.Equal("deployment_health", update.Kind);
        Assert.Equal(health.IncidentId, update.IncidentId);
        Assert.Equal(health.CorrelationId, update.CorrelationId);
        Assert.Equal("Unhealthy", update.Status);
        Assert.Equal("ConnectionFailure", update.ReasonCode);
        Assert.Null(update.JobId);
        Assert.Null(update.Phase);
    }

    private static JobStatusChanged Job(long sequence) => new()
    {
        EventId = sequence == 1 ? Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa") : Guid.NewGuid(),
        CorrelationId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"),
        OccurredAt = DateTimeOffset.UtcNow,
        JobId = Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc"),
        DeploymentId = Guid.Parse("dddddddd-dddd-dddd-dddd-dddddddddddd"),
        UserId = Guid.Parse("eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee"),
        PreviousStatus = JobStatus.Pending,
        Status = JobStatus.Running,
        Attempt = 1,
        Sequence = sequence,
        Phase = MigrationPhase.TargetValidation,
        Cutover = CutoverOutcome.NotStarted,
        ErrorCode = "SAFE_ERROR",
        ErrorMessage = "Safe summary."
    };

    private static DeploymentHealthChanged Health() => new()
    {
        EventId = Guid.NewGuid(),
        CorrelationId = Guid.NewGuid(),
        OccurredAt = DateTimeOffset.UtcNow,
        DeploymentId = Guid.Parse("dddddddd-dddd-dddd-dddd-dddddddddddd"),
        UserId = Guid.Parse("eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee"),
        Provider = "yandex",
        PreviousStatus = DeploymentHealthStatus.Healthy,
        Status = DeploymentHealthStatus.Unhealthy,
        IncidentId = Guid.NewGuid(),
        Sequence = 1,
        ConsecutiveFailures = 3,
        ReasonCode = "ConnectionFailure"
    };
}
