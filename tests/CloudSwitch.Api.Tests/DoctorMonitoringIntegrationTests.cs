using System.Net.Http.Headers;
using System.Net.Http.Json;
using CloudSwitch.Api.Contracts;
using CloudSwitch.Contracts;
using CloudSwitch.Persistence;
using CloudSwitch.Worker.Doctor;
using CloudSwitch.Worker.Probing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;
using Domain = CloudSwitch.Persistence.Domain;

namespace CloudSwitch.Api.Tests;

[Collection("PostgreSQL")]
[Trait("Category", "ExternalIntegration")]
public sealed class DoctorMonitoringIntegrationTests(DatabaseFixture fixture)
{
    [DatabaseFact]
    public async Task Confirmed_failure_creates_one_automatic_job_with_durable_health_and_request_events()
    {
        using var client = fixture.Factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.Factory.CreateToken());
        var deployment = await PersistenceTests.CreateDeploymentAsync(client);
        var target = await PersistenceTests.CreateTargetAsync(client, deployment.Id);
        var definition = deployment.Definition with
        {
            Recovery = new RecoveryPolicy { Mode = RecoveryMode.Automatic, TargetConfigurationId = target.Id }
        };
        using var update = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/deployments/{deployment.Id}")
        {
            Content = JsonContent.Create(new DeploymentRequest { Name = deployment.Name, Definition = definition })
        };
        update.Headers.TryAddWithoutValidation("If-Match", "\"1\"");
        using var updated = await client.SendAsync(update);
        Assert.Equal(System.Net.HttpStatusCode.OK, updated.StatusCode);

        var doctor = new DoctorMonitoringService(
            fixture.Factory.Services.GetRequiredService<IServiceScopeFactory>(),
            new FailedProber(), Options.Create(new DoctorOptions()), NullLogger<DoctorMonitoringService>.Instance);
        await doctor.PollDeploymentsOnceAsync();
        await doctor.PollDeploymentsOnceAsync();
        await doctor.PollDeploymentsOnceAsync();

        await using var db = fixture.CreateDb();
        var job = await db.Jobs.SingleOrDefaultAsync(item => item.DeploymentId == deployment.Id);
        Assert.NotNull(job);
        Assert.Equal(Domain.JobTrigger.Automatic, job.Trigger);
        Assert.NotNull(job.IncidentId);
        var health = await db.Health.SingleAsync(item => item.DeploymentId == deployment.Id);
        Assert.Equal(Domain.DeploymentHealthStatus.Unhealthy, health.Status);
        Assert.Equal(job.IncidentId, health.IncidentId);
        Assert.Single(db.TrafficGuards.Where(item => item.ActiveJobId == job.Id));
        Assert.Contains(db.Set<MassTransit.EntityFrameworkCoreIntegration.OutboxMessage>(), item => item.MessageId == job.Request.EventId);

        await doctor.PollDeploymentsOnceAsync();
        Assert.Equal(1, await db.Jobs.CountAsync(item => item.DeploymentId == deployment.Id));
    }

    private sealed class FailedProber : IHttpHealthProber
    {
        public Task<ProbeResult> ProbeAsync(Uri endpoint, TimeSpan timeout, CancellationToken cancellationToken = default,
            string? expectedRevision = null)
            => Task.FromResult(ProbeResult.Failure(ProbeStatusCategory.ConnectionFailure, "Synthetic outage."));
    }
}
