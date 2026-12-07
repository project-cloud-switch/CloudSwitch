using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using CloudSwitch.Api.Contracts;
using CloudSwitch.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CloudSwitch.Api.Tests;

public sealed class SourceOptionsTests
{
    [Theory]
    [InlineData("b1g00000000000000000", true)]
    [InlineData("b1g0000000000000000", false)]
    [InlineData("B1G00000000000000000", false)]
    [InlineData("b1g00000000000000000\n", false)]
    [InlineData("b1g0000000000000000х", false)]
    [InlineData("", false)]
    public void Yandex_ids_have_one_format(string id, bool valid)
        => Assert.Equal(valid, new SourceOptions().Find("yandex")!.IsValidId(id));

    [Fact]
    public void Only_configured_source_providers_are_known()
    {
        var options = new SourceOptions();
        Assert.NotNull(options.Find("yandex"));
        Assert.Null(options.Find("aws"));
        Assert.Null(options.Find("YANDEX"));
    }

    [Fact]
    public void Default_source_provider_limits_the_supported_target_providers()
    {
        var rule = new SourceOptions().Find("yandex")!;
        Assert.True(rule.AllowsTarget("local"));
        Assert.True(rule.AllowsTarget("selectel"));
        Assert.False(rule.AllowsTarget("aws"));
        Assert.False(rule.AllowsTarget(null));
    }

    [Fact]
    public void Configured_rule_without_target_providers_allows_any_combination()
    {
        var options = new SourceOptions
        {
            Providers = [new SourceProviderRule { Provider = "custom" }]
        };
        Assert.True(options.Find("custom")!.AllowsTarget("anything"));
    }
}

[Collection("PostgreSQL")]
[Trait("Category", "ExternalIntegration")]
public sealed class SourceIdentityTests(DatabaseFixture fixture)
{
    private HttpClient Client()
    {
        var client = fixture.Factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", fixture.Factory.CreateToken(subject: "source-" + Guid.NewGuid().ToString("N")));
        return client;
    }

    [DatabaseFact]
    public async Task Unsupported_provider_and_invalid_source_identity_are_rejected()
    {
        using var client = Client();
        var valid = PersistenceTests.Definition(await PersistenceTests.UserIdAsync(client));
        var resource = valid.Definition.SourceResource;
        foreach (var definition in new[]
        {
            valid.Definition with { SourceProvider = "aws" },
            valid.Definition with { SourceResource = resource! with { Type = "gpu-cluster" } },
            valid.Definition with { SourceResource = resource with { Type = "" } },
            valid.Definition with { SourceResource = resource with { FolderId = "B1G" + new string('a', 17) } },
            valid.Definition with { SourceResource = resource with { FolderId = "short" } },
            valid.Definition with { SourceResource = resource with { ResourceId = resource.ResourceId + "\n" } },
            valid.Definition with { SourceResource = resource with { ResourceId = "" } }
        })
        {
            using var response = await client.PostAsJsonAsync("/api/v1/deployments", valid with { Definition = definition });
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }
    }

    [DatabaseFact]
    public async Task Legacy_registration_without_source_identity_is_allowed_but_migration_is_blocked()
    {
        using var client = Client();
        var legacy = PersistenceTests.Definition(await PersistenceTests.UserIdAsync(client));
        var node = JsonSerializer.SerializeToNode(legacy, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        node["definition"]!.AsObject().Remove("sourceResource");
        using var content = new StringContent(node.ToJsonString(), Encoding.UTF8, "application/json");
        using var created = await client.PostAsync("/api/v1/deployments", content);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var deployment = (await created.Content.ReadFromJsonAsync<DeploymentResponse>())!;
        var target = await PersistenceTests.CreateTargetAsync(client, deployment.Id);

        using var response = await PersistenceTests.SubmitAsync(client, deployment.Id, target.Id, "legacy-source-identity");
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("source_identity_required", await response.Content.ReadAsStringAsync());
    }

    [DatabaseFact]
    public async Task Source_identity_is_frozen_in_the_job_and_needs_no_access_to_the_source()
    {
        using var client = Client();
        var deployment = await PersistenceTests.CreateDeploymentAsync(client);
        var target = await PersistenceTests.CreateTargetAsync(client, deployment.Id);

        using var response = await PersistenceTests.SubmitAsync(client, deployment.Id, target.Id, "source-snapshot");
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var job = (await response.Content.ReadFromJsonAsync<JobResponse>())!;

        await using var db = fixture.CreateDb();
        var stored = await db.Jobs.AsNoTracking().SingleAsync(x => x.Id == job.Id);
        var source = stored.Request.Specification.Migration!.Source;
        Assert.Equal("yandex", source.Provider);
        Assert.Equal("compute-instance", source.Resource!.Type);
        Assert.Equal("b1g" + new string('a', 17), source.Resource.FolderId);
        Assert.Equal("fhm" + new string('b', 17), source.Resource.ResourceId);
    }

    [DatabaseFact]
    public async Task Monitoring_update_keeps_the_source_identity()
    {
        using var client = Client();
        var deployment = await PersistenceTests.CreateDeploymentAsync(client);
        var request = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/deployments/{deployment.Id}/monitoring")
        {
            Content = JsonContent.Create(new MonitoringUpdateRequest
            {
                HealthCheck = new CloudSwitch.Contracts.HealthCheckPolicy { Path = "/ready", IntervalSeconds = 10, TimeoutSeconds = 3, FailureThreshold = 3, RecoveryThreshold = 2 },
                Recovery = new CloudSwitch.Contracts.RecoveryPolicy(),
                MonitoringEnabled = true
            })
        };
        request.Headers.TryAddWithoutValidation("If-Match", "\"1\"");
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        await using var db = fixture.CreateDb();
        var stored = await db.Deployments.AsNoTracking().SingleAsync(x => x.Id == deployment.Id);
        Assert.Equal("fhm" + new string('b', 17), stored.Definition.SourceResource!.ResourceId);
    }

    [DatabaseTheory]
    [InlineData("definition.application", "volumes")]
    [InlineData("definition.application", "persistentStorage")]
    [InlineData("definition", "database")]
    [InlineData("definition", "volumes")]
    [InlineData("", "replicas")]
    public async Task Unknown_fields_such_as_volumes_or_databases_are_rejected(string parent, string field)
    {
        using var client = Client();
        var node = JsonSerializer.SerializeToNode(
            PersistenceTests.Definition(await PersistenceTests.UserIdAsync(client)), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var target = parent.Split('.', StringSplitOptions.RemoveEmptyEntries).Aggregate(node, (current, name) => current[name]!);
        target[field] = new JsonObject { ["name"] = "data", ["sizeGb"] = 10 };

        using var content = new StringContent(node.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await client.PostAsync("/api/v1/deployments", content);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [DatabaseFact]
    public async Task Unknown_fields_are_rejected_for_targets_and_jobs_too()
    {
        using var client = Client();
        var deployment = await PersistenceTests.CreateDeploymentAsync(client);
        using var target = await client.PostAsync($"/api/v1/deployments/{deployment.Id}/targets", new StringContent(
            """{"provider":"local","moduleId":"local-stateless-v1","script":"rm -rf /"}""", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, target.StatusCode);

        var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/deployments/{deployment.Id}/jobs")
        { Content = new StringContent($$"""{"targetConfigurationId":"{{Guid.NewGuid()}}","moduleSource":"git::evil"}""", Encoding.UTF8, "application/json") };
        request.Headers.Add("Idempotency-Key", "unknown-field");
        using var job = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.BadRequest, job.StatusCode);
    }
}