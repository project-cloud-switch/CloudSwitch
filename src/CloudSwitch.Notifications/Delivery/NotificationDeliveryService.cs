using System.Text.Json;
using CloudSwitch.Contracts.Events;
using CloudSwitch.Persistence;
using CloudSwitch.Persistence.Domain;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace CloudSwitch.Notifications.Delivery;

public interface INotificationDeliveryService
{
    Task AcceptAsync(JobStatusChanged value, CancellationToken cancellationToken);
    Task AcceptAsync(DeploymentHealthChanged value, CancellationToken cancellationToken);
    Task ReplayPendingAsync(CancellationToken cancellationToken);
}

public sealed class NotificationDeliveryService(CloudSwitchDbContext db, INotificationSender sender) : INotificationDeliveryService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public Task AcceptAsync(JobStatusChanged value, CancellationToken cancellationToken)
        => ReceiveAsync(NotificationKind.JobStatus, value.JobId, value.EventId, value.Sequence,
            NotificationUpdate.From(value), cancellationToken);

    public Task AcceptAsync(DeploymentHealthChanged value, CancellationToken cancellationToken)
        => ReceiveAsync(NotificationKind.DeploymentHealth, value.DeploymentId, value.EventId, value.Sequence,
            NotificationUpdate.From(value), cancellationToken);

    public async Task ReplayPendingAsync(CancellationToken cancellationToken)
    {
        var aggregates = await db.NotificationDeliveries
            .Where(delivery => delivery.State == NotificationDeliveryState.Received)
            .Select(delivery => new { delivery.Kind, delivery.AggregateId })
            .Distinct()
            .ToListAsync(cancellationToken);
        foreach (var aggregate in aggregates)
            await DispatchAsync(aggregate.Kind, aggregate.AggregateId, cancellationToken);
    }

    private async Task ReceiveAsync(NotificationKind kind, Guid aggregateId, Guid eventId, long sequence,
        NotificationUpdate update, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        if (await db.NotificationDeliveries.AsNoTracking().AnyAsync(item => item.EventId == eventId, cancellationToken))
        {
            // A prior attempt may have committed the receipt but failed during dispatch.
            await DispatchAsync(kind, aggregateId, cancellationToken);
            return;
        }
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            db.NotificationDeliveries.Add(NotificationDelivery.Receive(eventId, kind, aggregateId, sequence,
                update.UserId, update.DeploymentId, JsonSerializer.Serialize(update, JsonOptions), update.OccurredAt, now));
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (DbUpdateException error) when (error.InnerException is PostgresException { SqlState: "23505" })
        {
            await transaction.RollbackAsync(cancellationToken);
            db.ChangeTracker.Clear();
        }
        await DispatchAsync(kind, aggregateId, cancellationToken);
    }

    private async Task DispatchAsync(NotificationKind kind, Guid aggregateId, CancellationToken cancellationToken)
    {
        while (await DispatchNextAsync(kind, aggregateId, cancellationToken)) { }
    }

    private async Task<bool> DispatchNextAsync(NotificationKind kind, Guid aggregateId, CancellationToken cancellationToken)
    {
        try
        {
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            var lockKey = $"{kind}:{aggregateId:D}";
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT pg_advisory_xact_lock(hashtextextended({lockKey}, 0))", cancellationToken);
            var cursor = await db.NotificationCursors.SingleOrDefaultAsync(
                item => item.Kind == kind && item.AggregateId == aggregateId, cancellationToken);
            if (cursor is null)
            {
                cursor = NotificationCursor.Create(kind, aggregateId, DateTimeOffset.UtcNow);
                db.NotificationCursors.Add(cursor);
            }

            var next = await db.NotificationDeliveries
                .Where(item => item.Kind == kind && item.AggregateId == aggregateId
                    && item.State == NotificationDeliveryState.Received)
                .OrderBy(item => item.Sequence)
                .FirstOrDefaultAsync(cancellationToken);
            if (next is null)
            {
                await transaction.CommitAsync(cancellationToken);
                return false;
            }
            if (next.Sequence <= cursor.LastSequence)
            {
                next.MarkSkipped(DateTimeOffset.UtcNow);
                await db.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return true;
            }
            if (next.Sequence != cursor.LastSequence + 1)
            {
                await transaction.CommitAsync(cancellationToken);
                return false;
            }

            var update = JsonSerializer.Deserialize<NotificationUpdate>(next.Payload, JsonOptions)
                ?? throw new InvalidDataException("Stored notification payload is invalid.");
            await sender.SendAsync(update, cancellationToken);
            next.MarkSent(DateTimeOffset.UtcNow);
            cursor.Advance(next.Sequence, DateTimeOffset.UtcNow);
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return true;
        }
        catch
        {
            db.ChangeTracker.Clear();
            throw;
        }
    }
}
