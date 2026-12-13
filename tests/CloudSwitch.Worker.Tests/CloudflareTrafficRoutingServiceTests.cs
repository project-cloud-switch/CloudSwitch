using System.Net;
using System.Text;
using System.Text.Json;
using CloudSwitch.Contracts;
using CloudSwitch.Contracts.Events;
using CloudSwitch.Persistence;
using CloudSwitch.Worker.Infrastructure;
using TrafficRouteState = CloudSwitch.Persistence.Domain.TrafficRouteState;
using CloudSwitch.Worker.Orchestration;
using CloudSwitch.Worker.Probing;
using Microsoft.Extensions.Options;
using Xunit;

namespace CloudSwitch.Worker.Tests;

public sealed class CloudflareTrafficRoutingServiceTests
{
    [Fact]
    public async Task Authorized_cutover_persists_prior_desired_observed_state_and_explicit_ttl_tls()
    {
        using var fixture = new CloudflareFixture();
        fixture.Handler.Ssl = "full";
        var execution = Execution();

        var inspected = await fixture.Routing.InspectAsync("app.example.test", TargetEndpoint,
            "cloudflare-dns", execution);
        Assert.False(inspected.MatchesExpectedTarget);
        var prior = await fixture.Store.FindAsync(execution.JobId, default);
        Assert.NotNull(prior?.PriorState);
        Assert.Contains("192.0.2.10", prior.PriorState);
        Assert.Contains("192.0.2.20", prior.DesiredState);

        var result = await fixture.Routing.CutoverAsync("app.example.test", TargetEndpoint,
            "cloudflare-dns", execution);

        Assert.True(result.IsSuccess);
        Assert.Equal(1, fixture.Handler.RecordMutationCount);
        Assert.Equal(1, fixture.Handler.TlsMutationCount);
        Assert.Equal("strict", fixture.Handler.Ssl);
        Assert.Equal("192.0.2.20", fixture.Handler.Records.Single().Content);
        Assert.Equal(45, fixture.Handler.Records.Single().Ttl);
        Assert.True(fixture.Handler.Records.Single().Proxied);
        var observed = await fixture.Store.FindAsync(execution.JobId, default);
        Assert.Contains("192.0.2.20", observed!.ObservedState);
        Assert.Equal(45, observed.TtlSeconds);
        Assert.Equal("full_strict", observed.TlsMode);
    }

    [Fact]
    public async Task External_record_edit_after_inspection_is_a_conflict_and_is_not_overwritten()
    {
        using var fixture = new CloudflareFixture();
        var execution = Execution();
        await fixture.Routing.InspectAsync("app.example.test", TargetEndpoint, "cloudflare-dns", execution);
        fixture.Handler.Records.Single().Content = "198.51.100.99";

        var result = await fixture.Routing.CutoverAsync("app.example.test", TargetEndpoint,
            "cloudflare-dns", execution);

        Assert.False(result.IsSuccess);
        Assert.Equal("ROUTING_EXTERNAL_CONFLICT", result.ErrorCode);
        Assert.Equal(0, fixture.Handler.RecordMutationCount);
        Assert.Equal("198.51.100.99", fixture.Handler.Records.Single().Content);
    }

    [Fact]
    public async Task Denied_credentials_stop_before_provider_lookup_or_mutation()
    {
        using var fixture = new CloudflareFixture();
        fixture.Vault.Denied = true;
        var execution = Execution();

        var result = await fixture.Routing.InspectAsync("app.example.test", TargetEndpoint,
            "cloudflare-dns", execution);

        Assert.False(result.MatchesExpectedTarget);
        Assert.Equal("DNS_CREDENTIALS_DENIED", result.ErrorCode);
        Assert.Equal(0, fixture.Handler.RequestCount);
        Assert.Equal(0, fixture.Handler.RecordMutationCount);
        Assert.Null(await fixture.Store.FindAsync(execution.JobId, default));
    }

    [Fact]
    public async Task Cloudflare_forbidden_response_is_safe_and_does_not_mutate()
    {
        using var fixture = new CloudflareFixture();
        fixture.Handler.Denied = true;
        var execution = Execution();

        var result = await fixture.Routing.InspectAsync("app.example.test", TargetEndpoint,
            "cloudflare-dns", execution);

        Assert.Equal("DNS_CREDENTIALS_DENIED", result.ErrorCode);
        Assert.DoesNotContain("synthetic-cloudflare-token", result.ErrorMessage);
        Assert.Equal(0, fixture.Handler.RecordMutationCount);
    }

    [Fact]
    public async Task Provider_timeout_is_not_retried_inside_the_adapter()
    {
        using var fixture = new CloudflareFixture();
        fixture.Handler.TimeoutNextRecordMutation = true;
        var execution = Execution();
        await fixture.Routing.InspectAsync("app.example.test", TargetEndpoint, "cloudflare-dns", execution);

        var result = await fixture.Routing.CutoverAsync("app.example.test", TargetEndpoint,
            "cloudflare-dns", execution);

        Assert.False(result.IsSuccess);
        Assert.Equal("DNS_PROVIDER_TIMEOUT", result.ErrorCode);
        Assert.Equal(1, fixture.Handler.RecordMutationCount);
        Assert.Equal("192.0.2.10", fixture.Handler.Records.Single().Content);
        var state = await fixture.Store.FindAsync(execution.JobId, default);
        Assert.Contains("192.0.2.10", state!.ObservedState);
    }

    [Fact]
    public async Task Crash_after_mutation_reconciles_the_observed_target_without_a_second_write()
    {
        using var fixture = new CloudflareFixture();
        fixture.Handler.CrashAfterRecordMutation = true;
        var execution = Execution();
        await fixture.Routing.InspectAsync("app.example.test", TargetEndpoint, "cloudflare-dns", execution);

        var interrupted = await fixture.Routing.CutoverAsync("app.example.test", TargetEndpoint,
            "cloudflare-dns", execution);
        Assert.Equal("DNS_PROVIDER_TIMEOUT", interrupted.ErrorCode);
        Assert.Equal("192.0.2.20", fixture.Handler.Records.Single().Content);
        Assert.Equal(1, fixture.Handler.RecordMutationCount);

        var reconciled = await fixture.Routing.CutoverAsync("app.example.test", TargetEndpoint,
            "cloudflare-dns", execution);
        Assert.True(reconciled.IsSuccess);
        Assert.Equal(1, fixture.Handler.RecordMutationCount);
        var state = await fixture.Store.FindAsync(execution.JobId, default);
        Assert.Contains("192.0.2.20", state!.ObservedState);
    }

    [Fact]
    public async Task Failed_uncertain_cutover_is_not_blindly_retried_after_redelivery()
    {
        using var fixture = new CloudflareFixture();
        fixture.Handler.TimeoutNextRecordMutation = true;
        await using var context = await WorkerTestContext.StartAsync();
        var request = Request();
        context.Store.RegisterJob(request);
        var access = new AccessOptions { DnsZones = [new DnsZoneGrant { Zone = "example.test", UserIds = [request.UserId] }] };
        var orchestrator = context.Orchestrator(routing: fixture.Routing, access: access);

        var first = await orchestrator.ExecuteMigrationAsync(request);
        Assert.Equal("DNS_PROVIDER_TIMEOUT", first.ErrorCode);
        Assert.Equal(CutoverOutcome.Uncertain, context.Harness.Published.Select<JobStatusChanged>()
            .Last().Context.Message.Cutover);
        var redelivered = await orchestrator.ExecuteMigrationAsync(request);

        Assert.Equal("JOB_NOT_ACQUIRED", redelivered.ErrorCode);
        Assert.Equal(1, fixture.Handler.RecordMutationCount);
    }

    [Fact]
    public async Task Stale_dns_with_healthy_old_source_never_passes_expected_identity_verification()
    {
        using var fixture = new CloudflareFixture();
        fixture.Prober.Result = ProbeResult.Success(200, TimeSpan.FromMilliseconds(10), revision: "old-source-revision");
        var execution = await ConvergeAsync(fixture);

        var result = await fixture.Routing.VerifyEntrypointAsync("app.example.test", "/health", execution);

        Assert.False(result.IsSuccess);
        Assert.Equal("UNEXPECTED_APPLICATION", result.ErrorCode);
        Assert.Single(fixture.Prober.Calls);
        Assert.Equal(execution.ExpectedApplicationIdentity, fixture.Prober.Calls.Single().ExpectedIdentity);
    }

    [Fact]
    public async Task Healthy_old_source_without_revision_identity_is_rejected()
    {
        using var fixture = new CloudflareFixture();
        fixture.Prober.Result = ProbeResult.Success(200, TimeSpan.FromMilliseconds(10));
        var execution = await ConvergeAsync(fixture);

        var result = await fixture.Routing.VerifyEntrypointAsync("app.example.test", "/health", execution);

        Assert.False(result.IsSuccess);
        Assert.Equal("UNEXPECTED_APPLICATION", result.ErrorCode);
    }

    [Fact]
    public async Task Wrong_application_revision_is_rejected_even_with_http_200()
    {
        using var fixture = new CloudflareFixture();
        fixture.Prober.Result = ProbeResult.Success(200, TimeSpan.FromMilliseconds(10), revision: "another-application-v9");
        var execution = await ConvergeAsync(fixture);

        var result = await fixture.Routing.VerifyEntrypointAsync("app.example.test", "/health", execution);

        Assert.False(result.IsSuccess);
        Assert.Equal("UNEXPECTED_APPLICATION", result.ErrorCode);
    }

    [Fact]
    public async Task Certificate_failure_is_terminal_for_public_https_verification()
    {
        using var fixture = new CloudflareFixture();
        fixture.Prober.Result = ProbeResult.Failure(ProbeStatusCategory.CertificateFailure, "invalid certificate");
        var execution = await ConvergeAsync(fixture);

        var result = await fixture.Routing.VerifyEntrypointAsync("app.example.test", "/health", execution);

        Assert.False(result.IsSuccess);
        Assert.Equal("ENTRYPOINT_CERTIFICATE_FAILED", result.ErrorCode);
        Assert.Single(fixture.Prober.Calls);
    }

    [Fact]
    public async Task Expected_target_identity_over_bounded_public_https_succeeds()
    {
        using var fixture = new CloudflareFixture();
        var execution = await ConvergeAsync(fixture);
        fixture.Prober.Result = ProbeResult.Success(200, TimeSpan.FromMilliseconds(10),
            revision: execution.ExpectedApplicationIdentity);

        var result = await fixture.Routing.VerifyEntrypointAsync("app.example.test", "/health", execution);

        Assert.True(result.IsSuccess);
        var call = Assert.Single(fixture.Prober.Calls);
        Assert.Equal(Uri.UriSchemeHttps, call.Endpoint.Scheme);
        Assert.Equal("app.example.test", call.Endpoint.Host);
        Assert.Equal("/health", call.Endpoint.AbsolutePath);
        Assert.Equal(execution.ExpectedApplicationIdentity, call.ExpectedIdentity);
    }

    [Fact]
    public async Task Wrong_public_application_prevents_orchestrated_success()
    {
        using var fixture = new CloudflareFixture();
        fixture.Prober.Result = ProbeResult.Success(200, TimeSpan.FromMilliseconds(10), revision: "wrong-application");
        await using var context = await WorkerTestContext.StartAsync();
        var request = Request();
        context.Store.RegisterJob(request);

        var access = new AccessOptions { DnsZones = [new DnsZoneGrant { Zone = "example.test", UserIds = [request.UserId] }] };
        var outcome = await context.Orchestrator(routing: fixture.Routing, access: access).ExecuteMigrationAsync(request);

        Assert.False(outcome.IsSuccess);
        Assert.Equal(JobStatus.Failed, outcome.FinalStatus);
        Assert.Equal("UNEXPECTED_APPLICATION", outcome.ErrorCode);
        Assert.DoesNotContain(context.Harness.Published.Select<JobStatusChanged>(),
            item => item.Context.Message.Status == JobStatus.Succeeded);
    }

    private const string TargetEndpoint = "http://192.0.2.20:8080";

    private static async Task<RoutingExecutionContext> ConvergeAsync(CloudflareFixture fixture)
    {
        var execution = Execution();
        await fixture.Routing.InspectAsync("app.example.test", TargetEndpoint, "cloudflare-dns", execution);
        var result = await fixture.Routing.CutoverAsync("app.example.test", TargetEndpoint, "cloudflare-dns", execution);
        Assert.True(result.IsSuccess);
        return execution;
    }

    private static DeploymentRequested Request()
    {
        var request = WorkerTestContext.Request();
        return request with
        {
            Specification = request.Specification with
            {
                TrafficRoutingProvider = "cloudflare-dns",
                EntrypointDomain = "app.example.test",
                TrafficZoneReference = "example.test",
                TrafficCredentialReference = $"vault://users/{request.UserId:D}/dns#token",
                TrafficTtlSeconds = 45,
                TrafficTlsMode = "full_strict",
                TargetConfigurationRevision = 7
            }
        };
    }

    private static RoutingExecutionContext Execution()
    {
        var request = Request();
        return new RoutingExecutionContext
        {
            JobId = request.JobId,
            DeploymentId = request.DeploymentId,
            UserId = request.UserId,
            WorkerId = "worker-a",
            FencingToken = 1,
            ExpectedApplicationIdentity = ApplicationIdentity.For(request.Specification),
            Specification = request.Specification with { SourceEndpoint = TargetEndpoint }
        };
    }

    private sealed class CloudflareFixture : IDisposable
    {
        public CloudflareFixture()
        {
            Client = new HttpClient(Handler) { BaseAddress = new Uri("https://cloudflare.test/client/v4/") };
            Routing = CreateRouting();
        }

        public CloudflareHandler Handler { get; } = new();
        public InMemoryRouteStore Store { get; } = new();
        public StubVault Vault { get; } = new();
        public StubProber Prober { get; } = new();
        public HttpClient Client { get; }
        public CloudflareTrafficRoutingService Routing { get; private set; }

        private CloudflareTrafficRoutingService CreateRouting() => new(Client, Vault, Store, Prober,
            Options.Create(new CloudflareOptions
            {
                Enabled = true,
                BaseAddress = Client.BaseAddress!,
                RequestTimeoutSeconds = 1,
                PropagationTimeoutSeconds = 0,
                PollIntervalMilliseconds = 1,
                ProbeTimeoutSeconds = 1
            }));

        public void Dispose() => Client.Dispose();
    }

    private sealed class InMemoryRouteStore : ITrafficRouteStateStore
    {
        private readonly Dictionary<Guid, TrafficRouteState> states = [];

        public Task<TrafficRouteState?> FindAsync(Guid jobId, CancellationToken cancellationToken)
            => Task.FromResult(states.GetValueOrDefault(jobId));

        public Task<TrafficRouteState> RecordDesiredAsync(Guid jobId, Guid deploymentId, string workerId,
            long fencingToken, string provider, string zoneReference, string recordName, string recordType,
            string targetEndpoint, int ttlSeconds, string tlsMode, string? priorState, string desiredState,
            CancellationToken cancellationToken)
        {
            if (states.TryGetValue(jobId, out var existing))
                return Task.FromResult(existing);
            var state = TrafficRouteState.Create(jobId, deploymentId, provider, zoneReference, recordName,
                recordType, targetEndpoint, ttlSeconds, tlsMode, priorState, desiredState, fencingToken,
                DateTimeOffset.UtcNow);
            states[jobId] = state;
            return Task.FromResult(state);
        }

        public Task<TrafficRouteState> RecordObservedAsync(Guid jobId, string workerId, long fencingToken,
            string observedState, CancellationToken cancellationToken)
        {
            var state = states[jobId];
            state.Observe(observedState, fencingToken, DateTimeOffset.UtcNow);
            return Task.FromResult(state);
        }
    }

    private sealed class StubVault : IVaultSecretResolver
    {
        public bool Denied { get; set; }

        public Task<string> ResolveSecretAsync(string vaultReference, CancellationToken cancellationToken = default)
            => Denied
                ? throw new InvalidOperationException("synthetic-cloudflare-token must not leak")
                : Task.FromResult("synthetic-cloudflare-token");

        public Task<IReadOnlyDictionary<string, string>> ResolveSecretsAsync(
            IReadOnlyDictionary<string, string>? secretReferences, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class StubProber : IHttpHealthProber
    {
        public ProbeResult Result { get; set; } = ProbeResult.Failure(ProbeStatusCategory.ConnectionFailure, "not configured");
        public List<(Uri Endpoint, string? ExpectedIdentity)> Calls { get; } = [];

        public Task<ProbeResult> ProbeAsync(Uri endpoint, TimeSpan timeout,
            CancellationToken cancellationToken = default, string? expectedRevision = null)
        {
            Calls.Add((endpoint, expectedRevision));
            return Task.FromResult(Result);
        }
    }

    private sealed class CloudflareHandler : HttpMessageHandler
    {
        private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

        public string ZoneId { get; } = "zone-123";
        public string Ssl { get; set; } = "strict";
        public bool Denied { get; set; }
        public bool TimeoutNextRecordMutation { get; set; }
        public bool CrashAfterRecordMutation { get; set; }
        public int RequestCount { get; private set; }
        public int RecordMutationCount { get; private set; }
        public int TlsMutationCount { get; private set; }
        public List<FakeDnsRecord> Records { get; } =
        [
            new FakeDnsRecord
            {
                Id = "record-source", Type = "A", Name = "app.example.test",
                Content = "192.0.2.10", Ttl = 60, Proxied = true
            }
        ];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestCount++;
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal("synthetic-cloudflare-token", request.Headers.Authorization?.Parameter);
            if (Denied)
                return Response(HttpStatusCode.Forbidden, new { success = false, result = (object?)null });
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.EndsWith("/zones", StringComparison.Ordinal))
                return Json(new[] { new { id = ZoneId, name = "example.test" } });
            if (request.Method == HttpMethod.Get && path.EndsWith("/settings/ssl", StringComparison.Ordinal))
                return Json(new { value = Ssl });
            if (request.Method == HttpMethod.Get && path.EndsWith("/dns_records", StringComparison.Ordinal))
                return Json(Records);
            if (request.Method == HttpMethod.Patch && path.EndsWith("/settings/ssl", StringComparison.Ordinal))
            {
                TlsMutationCount++;
                using var body = await ReadBodyAsync(request, cancellationToken);
                Ssl = body.RootElement.GetProperty("value").GetString()!;
                return Json(new { value = Ssl });
            }
            if (request.Method == HttpMethod.Put && path.Contains("/dns_records/", StringComparison.Ordinal)
                || request.Method == HttpMethod.Post && path.EndsWith("/dns_records", StringComparison.Ordinal))
            {
                RecordMutationCount++;
                if (TimeoutNextRecordMutation)
                {
                    TimeoutNextRecordMutation = false;
                    throw new TaskCanceledException("simulated provider timeout");
                }
                using var body = await ReadBodyAsync(request, cancellationToken);
                var record = request.Method == HttpMethod.Put
                    ? Records.Single()
                    : new FakeDnsRecord { Id = "record-created" };
                record.Type = body.RootElement.GetProperty("type").GetString()!;
                record.Name = body.RootElement.GetProperty("name").GetString()!;
                record.Content = body.RootElement.GetProperty("content").GetString()!;
                record.Ttl = body.RootElement.GetProperty("ttl").GetInt32();
                record.Proxied = body.RootElement.GetProperty("proxied").GetBoolean();
                if (request.Method == HttpMethod.Post)
                    Records.Add(record);
                if (CrashAfterRecordMutation)
                {
                    CrashAfterRecordMutation = false;
                    throw new TaskCanceledException("simulated crash after provider mutation");
                }
                return Json(record);
            }
            return Response(HttpStatusCode.NotFound, new { success = false, result = (object?)null });
        }

        private static async Task<JsonDocument> ReadBodyAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
            => JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));

        private static HttpResponseMessage Json(object result)
            => Response(HttpStatusCode.OK, new { success = true, result });

        private static HttpResponseMessage Response(HttpStatusCode status, object body)
            => new(status)
            {
                Content = new StringContent(JsonSerializer.Serialize(body, JsonOptions),
                    Encoding.UTF8, "application/json")
            };
    }

    private sealed class FakeDnsRecord
    {
        public string Id { get; set; } = "";
        public string Type { get; set; } = "";
        public string Name { get; set; } = "";
        public string Content { get; set; } = "";
        public int Ttl { get; set; }
        public bool Proxied { get; set; }
    }
}
