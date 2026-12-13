using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using CloudSwitch.Contracts.Events;
using CloudSwitch.Notifications.Authentication;
using CloudSwitch.Notifications.Subscriptions;
using CloudSwitch.Persistence;
using CloudSwitch.Persistence.Domain;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace CloudSwitch.Notifications.Tests;

[Trait("Category", "ExternalIntegration")]
public sealed class NotificationResyncTests(NotificationsFactory factory) : IClassFixture<NotificationsFactory>
{
    [Fact]
    public async Task Resync_uses_authoritative_owned_reads_and_production_identity_mapping()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CLOUDSWITCH_TEST_POSTGRES")))
            return;
        await using var database = new NotificationsPostgresFixture();
        await database.InitializeAsync();
        var seed = await SeedAsync(database);
        using var app = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ConnectionStrings:Postgres", database.ConnectionString);
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<ICurrentAccount>();
                services.AddScoped<ICurrentAccount, CurrentAccount>();
                services.RemoveAll<ISubscriptionAuthorizer>();
                services.AddScoped<ISubscriptionAuthorizer, SubscriptionAuthorizer>();
            });
        });
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", factory.CreateToken());

        var account = await client.GetFromJsonAsync<NotificationAccount>("/api/v1/account");
        Assert.Equal(seed.UserId, account!.Id);
        var events = await client.GetFromJsonAsync<List<JobStatusChanged>>($"/api/v1/resync/jobs/{seed.JobId}?afterSequence=0");
        var status = Assert.Single(events!);
        Assert.Equal(1, status.Sequence);
        Assert.Equal(seed.JobId, status.JobId);
        Assert.Equal(HttpStatusCode.NotFound,
            (await client.GetAsync($"/api/v1/resync/jobs/{Guid.NewGuid()}")).StatusCode);

        var health = await client.GetFromJsonAsync<DeploymentResyncResponse>($"/api/v1/resync/deployments/{seed.DeploymentId}");
        Assert.Equal("yandex", health!.Provider);
        Assert.Equal(CloudSwitch.Contracts.DeploymentHealthStatus.Healthy, health.Status);
        Assert.Empty(health.Incidents);
        Assert.Equal(1, await database.CreateDb().Jobs.CountAsync());
        Assert.Equal(1, await database.CreateDb().Deployments.CountAsync());
    }

    private static async Task<(Guid UserId, Guid DeploymentId, Guid JobId)> SeedAsync(NotificationsPostgresFixture fixture)
    {
        await using var db = fixture.CreateDb();
        var now = DateTimeOffset.UtcNow;
        var user = User.Register(NotificationsFactory.Issuer, "owner", "test-user", now);
        var application = new ApplicationConfiguration("nginx@sha256:" + new string('a', 64), 80, 500, 256);
        var health = new HealthCheckPolicy("/health", 10, 3, 3, 2);
        var traffic = new TrafficConfiguration("simulation", "app.example.test");
        var definition = new DeploymentDefinition("development", "yandex", new Uri("https://app.example.test"),
            application, health, traffic);
        var deployment = Deployment.Register(user.Id, "demo", definition, now);
        var target = TargetConfiguration.Create(deployment.Id,
            new TargetDefinition("local", "local-stateless-v1", "simulation://local", "local-simulation-v1"), now);
        var specification = new DeploymentSpecification(deployment.Name, application.Image, deployment.Definition.Environment,
            "local", new MigrationSpecification(deployment.Revision,
                new SourceDeploymentSnapshot("yandex", deployment.Definition.SourceEndpoint, 0),
                target.Configuration, application, health, traffic));
        var job = Job.Create(deployment.Id, user.Id, specification, JobTrigger.Manual, "resync", null, Guid.NewGuid(), now);
        db.Users.Add(user);
        db.Deployments.Add(deployment);
        db.Targets.Add(target);
        db.Jobs.Add(job);
        db.Health.Add(HealthObservation.Record(deployment.Id, 1, 0, 1,
            DeploymentHealthStatus.Healthy, null, 0, 1, now));
        await db.SaveChangesAsync();
        var progress = job.RecordProgress(JobStatus.Running, MigrationPhase.Provisioning,
            CutoverOutcome.NotStarted, null, null, null, now);
        db.JobEvents.Add(JobEvent.Record(progress));
        await db.SaveChangesAsync();
        return (user.Id, deployment.Id, job.Id);
    }
}
