using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using CloudSwitch.Contracts;
using CloudSwitch.Persistence;
using CloudSwitch.Worker.Infrastructure;
using TrafficRouteState = CloudSwitch.Persistence.Domain.TrafficRouteState;
using CloudSwitch.Worker.Probing;
using Microsoft.Extensions.Options;

namespace CloudSwitch.Worker.Orchestration;

public sealed class CloudflareOptions
{
    public bool Enabled { get; set; }
    public Uri BaseAddress { get; set; } = new("https://api.cloudflare.com/client/v4/");
    [Range(1, 60)] public int RequestTimeoutSeconds { get; set; } = 10;
    [Range(0, 3600)] public int PropagationTimeoutSeconds { get; set; } = 120;
    [Range(1, 60000)] public int PollIntervalMilliseconds { get; set; } = 1000;
    [Range(1, 60)] public int ProbeTimeoutSeconds { get; set; } = 5;
}

public sealed class CloudflareTrafficRoutingService(
    HttpClient client,
    IVaultSecretResolver vault,
    ITrafficRouteStateStore states,
    IHttpHealthProber prober,
    IOptions<CloudflareOptions> options,
    TimeProvider? timeProvider = null) : ITrafficRoutingService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly CloudflareOptions settings = options.Value;
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;

    public async Task<RoutingInspectionResult> InspectAsync(
        string domain, string expectedTargetEndpoint, string? provider,
        RoutingExecutionContext execution, CancellationToken cancellationToken = default)
    {
        try
        {
            var input = RouteInput.Create(domain, expectedTargetEndpoint, provider, execution.Specification);
            var token = await ResolveTokenAsync(input.CredentialReference, cancellationToken);
            var current = await ReadSnapshotAsync(input, token, cancellationToken);
            var desired = DesiredSnapshot(current.ZoneId, input,
                current.Records.Count == 1 ? current.Records[0].Id : null);
            var priorJson = Serialize(current);
            await states.RecordDesiredAsync(execution.JobId, execution.DeploymentId, execution.WorkerId,
                execution.FencingToken, "cloudflare-dns", input.ZoneReference, input.RecordName,
                input.RecordType, expectedTargetEndpoint, input.TtlSeconds, input.TlsMode,
                priorJson, Serialize(desired), cancellationToken);
            await states.RecordObservedAsync(execution.JobId, execution.WorkerId, execution.FencingToken,
                Serialize(current), cancellationToken);

            if (current.Records.Count > 1)
                return RoutingInspectionResult.Conflict(string.Join(",", current.Records.Select(record => record.Content)),
                    "Multiple DNS records exist for the frozen entrypoint; manual reconciliation is required.");
            return RouteMatches(current, desired)
                ? RoutingInspectionResult.Matches(expectedTargetEndpoint)
                : RoutingInspectionResult.PointsToSource(current.Records.SingleOrDefault()?.Content ?? "");
        }
        catch (CloudflareProviderException error)
        {
            return RoutingInspectionResult.Failure(error.ErrorCode, error.Message);
        }
    }

    public async Task<RoutingResult> CutoverAsync(
        string domain, string targetEndpoint, string? provider,
        RoutingExecutionContext execution, CancellationToken cancellationToken = default)
    {
        try
        {
            var input = RouteInput.Create(domain, targetEndpoint, provider, execution.Specification);
            var state = await states.FindAsync(execution.JobId, cancellationToken)
                ?? throw new CloudflareProviderException("ROUTING_INTENT_MISSING",
                    "The prior and desired routing state must be persisted before cutover.");
            ValidateIntent(state, input, targetEndpoint);
            var prior = Deserialize(state.PriorState);
            var desired = Deserialize(state.DesiredState);
            var token = await ResolveTokenAsync(input.CredentialReference, cancellationToken);
            var current = await ReadSnapshotAsync(input, token, cancellationToken);

            if (RouteMatches(current, desired))
            {
                await states.RecordObservedAsync(execution.JobId, execution.WorkerId, execution.FencingToken,
                    Serialize(current), cancellationToken);
                return RoutingResult.Success(PublicEntrypoint(input.RecordName, "/"));
            }

            if (!SnapshotsEqual(current, prior))
            {
                await states.RecordObservedAsync(execution.JobId, execution.WorkerId, execution.FencingToken,
                    Serialize(current), cancellationToken);
                return RoutingResult.Failure("ROUTING_EXTERNAL_CONFLICT",
                    "The DNS zone or record changed after inspection; cutover was not attempted.");
            }

            if (!string.Equals(current.TlsMode, desired.TlsMode, StringComparison.Ordinal))
            {
                await SendAsync<CloudflareSetting>(HttpMethod.Patch,
                    $"zones/{Uri.EscapeDataString(current.ZoneId)}/settings/ssl", token,
                    new { value = ProviderTlsMode(desired.TlsMode) }, cancellationToken);
            }

            var record = desired.Records.Single();
            var existing = current.Records.SingleOrDefault();
            var payload = new
            {
                type = record.Type,
                name = record.Name,
                content = record.Content,
                ttl = record.Ttl,
                proxied = record.Proxied
            };
            if (existing?.Id is { } recordId)
            {
                await SendAsync<CloudflareDnsRecord>(HttpMethod.Put,
                    $"zones/{Uri.EscapeDataString(current.ZoneId)}/dns_records/{Uri.EscapeDataString(recordId)}",
                    token, payload, cancellationToken);
            }
            else
            {
                await SendAsync<CloudflareDnsRecord>(HttpMethod.Post,
                    $"zones/{Uri.EscapeDataString(current.ZoneId)}/dns_records", token, payload, cancellationToken);
            }

            var observed = await ReadSnapshotAsync(input, token, cancellationToken);
            await states.RecordObservedAsync(execution.JobId, execution.WorkerId, execution.FencingToken,
                Serialize(observed), cancellationToken);
            if (!RouteMatches(observed, desired))
                return RoutingResult.Failure("ROUTING_RECONCILIATION_REQUIRED",
                    "The provider acknowledged the write but observed routing does not match the desired state.");

            return RoutingResult.Success(PublicEntrypoint(input.RecordName, "/"));
        }
        catch (CloudflareProviderException error)
        {
            return RoutingResult.Failure(error.ErrorCode, error.Message);
        }
    }

    public async Task<RoutingResult> VerifyEntrypointAsync(
        string domain, string healthPath, RoutingExecutionContext execution,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var state = await states.FindAsync(execution.JobId, cancellationToken);
            if (state is null)
                return RoutingResult.Failure("ROUTING_INTENT_MISSING", "Persisted routing state is required for verification.");
            var input = RouteInput.Create(domain, state.TargetEndpoint, state.Provider, execution.Specification);
            ValidateIntent(state, input, state.TargetEndpoint);
            var desired = Deserialize(state.DesiredState);
            var token = await ResolveTokenAsync(input.CredentialReference, cancellationToken);
            var endpoint = new UriBuilder(Uri.UriSchemeHttps, input.RecordName) { Path = healthPath }.Uri;
            var deadline = clock.GetUtcNow().AddSeconds(settings.PropagationTimeoutSeconds);
            ProbeResult? lastProbe = null;

            while (true)
            {
                var observed = await ReadSnapshotAsync(input, token, cancellationToken);
                await states.RecordObservedAsync(execution.JobId, execution.WorkerId, execution.FencingToken,
                    Serialize(observed), cancellationToken);
                if (!RouteMatches(observed, desired))
                    return RoutingResult.Failure("ROUTING_NOT_CONVERGED",
                        "The provider no longer exposes the desired target record; public verification stopped.");

                var remaining = deadline - clock.GetUtcNow();
                var probeTimeout = remaining > TimeSpan.Zero && remaining < TimeSpan.FromSeconds(settings.ProbeTimeoutSeconds)
                    ? remaining
                    : TimeSpan.FromSeconds(settings.ProbeTimeoutSeconds);
                lastProbe = await prober.ProbeAsync(endpoint, probeTimeout, cancellationToken,
                    execution.ExpectedApplicationIdentity);
                if (lastProbe.IsHealthy && string.Equals(lastProbe.ObservedRevision?.Trim(),
                        execution.ExpectedApplicationIdentity.Trim(), StringComparison.OrdinalIgnoreCase))
                    return RoutingResult.Success(endpoint.ToString());
                if (lastProbe.Category == ProbeStatusCategory.CertificateFailure)
                    return RoutingResult.Failure("ENTRYPOINT_CERTIFICATE_FAILED",
                        "Public HTTPS certificate validation failed; the migration was not marked successful.");

                if (clock.GetUtcNow() >= deadline)
                    break;
                var delay = TimeSpan.FromMilliseconds(settings.PollIntervalMilliseconds);
                var untilDeadline = deadline - clock.GetUtcNow();
                if (delay > untilDeadline)
                    delay = untilDeadline;
                if (delay > TimeSpan.Zero)
                    await Task.Delay(delay, clock, cancellationToken);
            }

            return lastProbe?.StatusCode is >= 200 and <= 299
                ? RoutingResult.Failure("UNEXPECTED_APPLICATION",
                    "The public endpoint answered without the expected target application and revision identity.")
                : RoutingResult.Failure("ENTRYPOINT_VERIFICATION_TIMEOUT",
                    "Public target verification did not succeed before the propagation deadline.");
        }
        catch (CloudflareProviderException error)
        {
            return RoutingResult.Failure(error.ErrorCode, error.Message);
        }
    }

    private async Task<string> ResolveTokenAsync(string reference, CancellationToken cancellationToken)
    {
        try
        {
            var token = await vault.ResolveSecretAsync(reference, cancellationToken);
            if (string.IsNullOrWhiteSpace(token))
                throw new CloudflareProviderException("DNS_CREDENTIALS_DENIED", "The Cloudflare credential is empty.");
            return token;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (CloudflareProviderException) { throw; }
        catch (Exception error) when (error is InvalidOperationException or KeyNotFoundException or UnauthorizedAccessException)
        {
            throw new CloudflareProviderException("DNS_CREDENTIALS_DENIED",
                "The frozen Cloudflare credential could not be resolved; no DNS mutation was attempted.");
        }
        catch (Exception)
        {
            throw new CloudflareProviderException("DNS_CREDENTIALS_UNAVAILABLE",
                "The credential provider is unavailable; no DNS mutation was attempted.");
        }
    }

    private async Task<ProviderRouteSnapshot> ReadSnapshotAsync(
        RouteInput input, string token, CancellationToken cancellationToken)
    {
        var zones = await SendAsync<List<CloudflareZone>>(HttpMethod.Get,
            $"zones?name={Uri.EscapeDataString(input.ZoneReference)}&status=active&match=all",
            token, null, cancellationToken);
        var matches = zones.Where(zone => string.Equals(zone.Name.TrimEnd('.'), input.ZoneReference,
            StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count != 1)
            throw new CloudflareProviderException("DNS_ZONE_NOT_AUTHORIZED",
                "The credential does not identify exactly one active authorized Cloudflare zone.");
        var zone = matches[0];
        if (!input.RecordName.Equals(input.ZoneReference, StringComparison.OrdinalIgnoreCase)
            && !input.RecordName.EndsWith("." + input.ZoneReference, StringComparison.OrdinalIgnoreCase))
            throw new CloudflareProviderException("DNS_RECORD_OUTSIDE_ZONE",
                "The frozen record name is outside the authorized Cloudflare zone.");

        var setting = await SendAsync<CloudflareSetting>(HttpMethod.Get,
            $"zones/{Uri.EscapeDataString(zone.Id)}/settings/ssl", token, null, cancellationToken);
        var records = await SendAsync<List<CloudflareDnsRecord>>(HttpMethod.Get,
            $"zones/{Uri.EscapeDataString(zone.Id)}/dns_records?name={Uri.EscapeDataString(input.RecordName)}&match=all",
            token, null, cancellationToken);
        return new ProviderRouteSnapshot
        {
            ZoneId = zone.Id,
            TlsMode = ContractTlsMode(setting.Value),
            Records = records.Where(record => string.Equals(record.Name.TrimEnd('.'), input.RecordName,
                    StringComparison.OrdinalIgnoreCase))
                .Select(record => new ProviderDnsRecordState
                {
                    Id = record.Id,
                    Type = record.Type.ToUpperInvariant(),
                    Name = NormalizeName(record.Name),
                    Content = NormalizeContent(record.Content),
                    Ttl = record.Ttl,
                    Proxied = record.Proxied == true
                }).OrderBy(record => record.Id, StringComparer.Ordinal).ToList()
        };
    }

    private async Task<T> SendAsync<T>(HttpMethod method, string path, string token, object? payload,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (payload is not null)
            request.Content = new StringContent(JsonSerializer.Serialize(payload, JsonOptions), Encoding.UTF8, "application/json");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(settings.RequestTimeoutSeconds));
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new CloudflareProviderException("DNS_CREDENTIALS_DENIED",
                    "Cloudflare denied the frozen credential or its zone permissions.");
            if (response.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed)
                throw new CloudflareProviderException("ROUTING_EXTERNAL_CONFLICT",
                    "Cloudflare rejected the mutation because the record changed; no retry was attempted.");
            if (!response.IsSuccessStatusCode)
                throw new CloudflareProviderException("DNS_PROVIDER_FAILED",
                    $"Cloudflare returned HTTP {(int)response.StatusCode}; no automatic mutation retry was attempted.");
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            var envelope = await JsonSerializer.DeserializeAsync<CloudflareEnvelope<T>>(stream, JsonOptions, timeout.Token);
            if (envelope is null || !envelope.Success || envelope.Result is null)
                throw new CloudflareProviderException("DNS_PROVIDER_FAILED",
                    "Cloudflare returned an unsuccessful or invalid response; no automatic mutation retry was attempted.");
            return envelope.Result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (OperationCanceledException)
        {
            throw new CloudflareProviderException("DNS_PROVIDER_TIMEOUT",
                "Cloudflare request timed out; the write result is ambiguous and will not be retried blindly.");
        }
        catch (CloudflareProviderException) { throw; }
        catch (HttpRequestException)
        {
            throw new CloudflareProviderException("DNS_PROVIDER_UNAVAILABLE",
                "Cloudflare could not be reached; no automatic mutation retry was attempted.");
        }
        catch (JsonException)
        {
            throw new CloudflareProviderException("DNS_PROVIDER_FAILED",
                "Cloudflare returned malformed JSON; no automatic mutation retry was attempted.");
        }
    }

    private ProviderRouteSnapshot DesiredSnapshot(string zoneId, RouteInput input, string? existingRecordId)
        => new()
        {
            ZoneId = zoneId,
            TlsMode = input.TlsMode,
            Records =
            [
                new ProviderDnsRecordState
                {
                    Id = existingRecordId,
                    Type = input.RecordType,
                    Name = input.RecordName,
                    Content = input.RecordContent,
                    Ttl = input.TtlSeconds,
                    Proxied = true
                }
            ]
        };

    private static bool RouteMatches(ProviderRouteSnapshot observed, ProviderRouteSnapshot desired)
        => observed.ZoneId == desired.ZoneId && observed.TlsMode == desired.TlsMode
            && observed.Records.Count == 1 && desired.Records.Count == 1
            && RecordMatches(observed.Records[0], desired.Records[0]);

    private static bool RecordMatches(ProviderDnsRecordState observed, ProviderDnsRecordState desired)
        => observed.Type == desired.Type && observed.Name == desired.Name && observed.Content == desired.Content
            && observed.Ttl == desired.Ttl && observed.Proxied == desired.Proxied;

    private static bool SnapshotsEqual(ProviderRouteSnapshot observed, ProviderRouteSnapshot prior)
        => Serialize(observed) == Serialize(prior);

    private static void ValidateIntent(TrafficRouteState state, RouteInput input, string targetEndpoint)
    {
        if (state.Provider != "cloudflare-dns" || state.ZoneReference != input.ZoneReference
            || state.RecordName != input.RecordName || state.RecordType != input.RecordType
            || state.TargetEndpoint != targetEndpoint || state.TtlSeconds != input.TtlSeconds
            || state.TlsMode != input.TlsMode)
            throw new CloudflareProviderException("ROUTING_INTENT_MISMATCH",
                "The frozen execution input does not match the persisted routing intent.");
    }

    private static string Serialize(ProviderRouteSnapshot snapshot)
        => JsonSerializer.Serialize(snapshot, JsonOptions);

    private static ProviderRouteSnapshot Deserialize(string? value)
        => value is not null
            ? JsonSerializer.Deserialize<ProviderRouteSnapshot>(value, JsonOptions)
                ?? throw new CloudflareProviderException("ROUTING_INTENT_INVALID", "Persisted routing state is invalid.")
            : throw new CloudflareProviderException("ROUTING_INTENT_INVALID", "Prior routing state was not persisted.");

    private static string PublicEntrypoint(string domain, string path)
        => new UriBuilder(Uri.UriSchemeHttps, domain) { Path = path }.Uri.ToString();

    private static string ProviderTlsMode(string value) => value == "full_strict" ? "strict" : value;

    private static string ContractTlsMode(string value) => value.Trim().ToLowerInvariant() switch
    {
        "strict" => "full_strict",
        var other => other
    };

    private static string NormalizeName(string value) => value.Trim().TrimEnd('.').ToLowerInvariant();

    private static string NormalizeContent(string value)
        => IPAddress.TryParse(value, out var address) ? address.ToString() : NormalizeName(value);

    private sealed record RouteInput
    {
        public required string ZoneReference { get; init; }
        public required string CredentialReference { get; init; }
        public required string RecordName { get; init; }
        public required string RecordType { get; init; }
        public required string RecordContent { get; init; }
        public required int TtlSeconds { get; init; }
        public required string TlsMode { get; init; }

        public static RouteInput Create(string domain, string targetEndpoint, string? provider,
            DeploymentSpecification specification)
        {
            if (!string.Equals(provider, "cloudflare-dns", StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrWhiteSpace(specification.TrafficZoneReference)
                || string.IsNullOrWhiteSpace(specification.TrafficCredentialReference))
                throw new CloudflareProviderException("DNS_CONFIGURATION_INVALID",
                    "Cloudflare requires the frozen provider, zone and Vault credential reference.");
            if (specification.TrafficTlsMode == "off")
                throw new CloudflareProviderException("HTTPS_REQUIRED",
                    "TLS mode 'off' cannot satisfy required public HTTPS verification.");
            if (specification.TrafficTtlSeconds is < 1 or > 300
                || specification.TrafficTlsMode is not ("full_strict" or "full" or "flexible"))
                throw new CloudflareProviderException("DNS_CONFIGURATION_INVALID", "The frozen TTL or TLS mode is invalid.");
            if (!Uri.TryCreate(targetEndpoint, UriKind.Absolute, out var target)
                || target.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(target.UserInfo)
                || !string.IsNullOrEmpty(target.Query) || !string.IsNullOrEmpty(target.Fragment))
                throw new CloudflareProviderException("TARGET_ENDPOINT_INVALID", "The target endpoint is not a safe absolute HTTP(S) URI.");

            var recordName = NormalizeName(domain);
            var zone = NormalizeName(specification.TrafficZoneReference);
            var recordType = IPAddress.TryParse(target.Host, out var address)
                ? address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? "AAAA" : "A"
                : "CNAME";
            var content = NormalizeContent(target.Host);
            if (recordType == "CNAME" && recordName == content)
                throw new CloudflareProviderException("TARGET_ENDPOINT_INVALID", "A CNAME record cannot target itself.");
            return new RouteInput
            {
                ZoneReference = zone,
                CredentialReference = specification.TrafficCredentialReference,
                RecordName = recordName,
                RecordType = recordType,
                RecordContent = content,
                TtlSeconds = specification.TrafficTtlSeconds,
                TlsMode = specification.TrafficTlsMode
            };
        }
    }

    private sealed class ProviderRouteSnapshot
    {
        public string ZoneId { get; set; } = "";
        public string TlsMode { get; set; } = "";
        public List<ProviderDnsRecordState> Records { get; set; } = [];
    }

    private sealed class ProviderDnsRecordState
    {
        public string? Id { get; set; }
        public string Type { get; set; } = "";
        public string Name { get; set; } = "";
        public string Content { get; set; } = "";
        public int Ttl { get; set; }
        public bool Proxied { get; set; }
    }

    private sealed class CloudflareEnvelope<T>
    {
        public bool Success { get; set; }
        public T? Result { get; set; }
    }

    private sealed class CloudflareZone
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
    }

    private sealed class CloudflareSetting
    {
        public string Value { get; set; } = "";
    }

    private sealed class CloudflareDnsRecord
    {
        public string? Id { get; set; }
        public string Type { get; set; } = "";
        public string Name { get; set; } = "";
        public string Content { get; set; } = "";
        public int Ttl { get; set; }
        public bool? Proxied { get; set; }
    }

    private sealed class CloudflareProviderException(string errorCode, string message) : Exception(message)
    {
        public string ErrorCode { get; } = errorCode;
    }
}
