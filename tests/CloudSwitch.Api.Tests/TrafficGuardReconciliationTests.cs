using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using CloudSwitch.Api.Contracts;
using CloudSwitch.Persistence.Domain;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CloudSwitch.Api.Tests;

[Collection("PostgreSQL")]
[Trait("Category", "ExternalIntegration")]
public sealed class TrafficGuardReconciliationTests(DatabaseFixture fixture)
{
    [DatabaseFact]
    public async Task Only_the_owner_can_clear_an_uncertain_guard_with_audited_evidence()
    {
        using var owner = Client("reconcile-owner");
        var deployment = await CreateDeploymentAsync(owner);
        var target = await PersistenceTests.CreateTargetAsync(owner, deployment.Id);
        using var submitted = await PersistenceTests.SubmitAsync(owner, deployment.Id, target.Id, "reconcile-guard");
        submitted.EnsureSuccessStatusCode();
        var job = (await submitted.Content.ReadFromJsonAsync<JobResponse>())!;
        await using var db = fixture.CreateDb();
        var guard = await db.TrafficGuards.SingleAsync(item => item.ActiveJobId == job.Id);
        guard.MarkUncertain(DateTimeOffset.UtcNow, "synthetic uncertain write");
        await db.Jobs.Where(item => item.Id == job.Id).ExecuteUpdateAsync(update =>
            update.SetProperty(item => item.LeaseExpiresAt, DateTimeOffset.UtcNow.AddMinutes(-1)));
        await db.SaveChangesAsync();

        using var foreign = Client("reconcile-foreign");
        using var denied = await foreign.PostAsJsonAsync($"/api/v1/deployments/{deployment.Id}/traffic-guard/reconcile",
            new ReconcileTrafficGuardRequest { Evidence = "Verified target route before clearing guard." });
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        await db.Entry(guard).ReloadAsync();
        Assert.Equal(TrafficGuardState.Uncertain, guard.State);

        using var accepted = await owner.PostAsJsonAsync($"/api/v1/deployments/{deployment.Id}/traffic-guard/reconcile",
            new ReconcileTrafficGuardRequest { Evidence = "Verified target route before clearing guard." });
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        await db.Entry(guard).ReloadAsync();
        Assert.Equal(TrafficGuardState.Cleared, guard.State);
        Assert.Equal(deployment.UserId.ToString("D"), guard.ClearedBy);
        Assert.Equal("Verified target route before clearing guard.", guard.Evidence);
        Assert.NotNull(guard.ClearedAt);
    }

    private HttpClient Client(string subject)
    {
        var client = fixture.Factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            fixture.Factory.CreateToken(subject: subject));
        return client;
    }

    private async Task<DeploymentResponse> CreateDeploymentAsync(HttpClient client)
    {
        var request = PersistenceTests.Definition(await PersistenceTests.UserIdAsync(client));
        using var response = await client.PostAsJsonAsync("/api/v1/deployments", request);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<DeploymentResponse>())!;
    }
}
