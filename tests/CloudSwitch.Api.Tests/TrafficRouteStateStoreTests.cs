using System.Net.Http.Headers;
using System.Net.Http.Json;
using CloudSwitch.Api.Contracts;
using CloudSwitch.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CloudSwitch.Api.Tests;

[Collection("PostgreSQL")]
[Trait("Category", "ExternalIntegration")]
public sealed class TrafficRouteStateStoreTests(DatabaseFixture fixture)
{
    [DatabaseFact]
    public async Task Desired_observed_restart_duplicate_and_stale_fencing_rules_are_durable()
    {
        using var client = fixture.Factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            fixture.Factory.CreateToken(subject: "route-store-" + Guid.NewGuid()));
        var deployment = await PersistenceTests.CreateDeploymentAsync(client);
        var target = await PersistenceTests.CreateTargetAsync(client, deployment.Id);
        using var submitted = await PersistenceTests.SubmitAsync(client, deployment.Id, target.Id, Guid.NewGuid().ToString());
        var created = (await submitted.Content.ReadFromJsonAsync<JobResponse>())!;

        await using (var db = fixture.CreateDb())
        {
            var job = await db.Jobs.SingleAsync(item => item.Id == created.Id);
            job.AcquireLease("worker-a", TimeSpan.FromMinutes(10), DateTimeOffset.UtcNow);
            await db.SaveChangesAsync();
        }

        var services = new ServiceCollection();
        services.AddDbContext<CloudSwitchDbContext>(options => options.UseNpgsql(fixture.ConnectionString));
        await using var provider = services.BuildServiceProvider();
        var store = new TrafficRouteStateStore(provider.GetRequiredService<IServiceScopeFactory>());
        var prior = "{\"records\":[{\"content\":\"192.0.2.10\"}]}";
        var desired = "{\"records\":[{\"content\":\"192.0.2.20\"}]}";

        var inserted = await store.RecordDesiredAsync(created.Id, deployment.Id, "worker-a", 1,
            "cloudflare-dns", "example.test", "app.example.test", "A", "http://192.0.2.20:8080",
            60, "full_strict", prior, desired, default);
        var duplicate = await store.RecordDesiredAsync(created.Id, deployment.Id, "worker-a", 1,
            "cloudflare-dns", "example.test", "app.example.test", "A", "http://192.0.2.20:8080",
            60, "full_strict", prior, desired, default);
        Assert.Equal(inserted.Id, duplicate.Id);
        await store.RecordObservedAsync(created.Id, "worker-a", 1, desired, default);

        var restartedStore = new TrafficRouteStateStore(provider.GetRequiredService<IServiceScopeFactory>());
        var afterRestart = await restartedStore.FindAsync(created.Id, default);
        Assert.NotNull(afterRestart);
        Assert.Equal(prior, afterRestart.PriorState);
        Assert.Equal(desired, afterRestart.DesiredState);
        Assert.Equal(desired, afterRestart.ObservedState);

        await using (var db = fixture.CreateDb())
        {
            await db.Jobs.Where(item => item.Id == created.Id)
                .ExecuteUpdateAsync(update => update.SetProperty(item => item.LeaseExpiresAt,
                    DateTimeOffset.UtcNow.AddMinutes(-1)));
            var job = await db.Jobs.SingleAsync(item => item.Id == created.Id);
            job.AcquireLease("worker-b", TimeSpan.FromMinutes(10), DateTimeOffset.UtcNow);
            await db.SaveChangesAsync();
            Assert.Equal(2, job.FencingToken);
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            restartedStore.RecordObservedAsync(created.Id, "worker-a", 1, "stale-write", default));
        var resumed = await restartedStore.RecordDesiredAsync(created.Id, deployment.Id, "worker-b", 2,
            "cloudflare-dns", "example.test", "app.example.test", "A", "http://192.0.2.20:8080",
            60, "full_strict", prior, desired, default);
        Assert.Equal(inserted.Id, resumed.Id);
        await restartedStore.RecordObservedAsync(created.Id, "worker-b", 2, "observed-by-new-owner", default);

        var final = await restartedStore.FindAsync(created.Id, default);
        Assert.Equal("observed-by-new-owner", final!.ObservedState);
        Assert.Equal(2, final.FencingToken);
        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<CloudSwitchDbContext>();
            Assert.Equal(1, await db.TrafficRouteStates.CountAsync(item => item.JobId == created.Id));
        }
    }
}
