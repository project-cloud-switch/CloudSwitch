using System.Collections.Frozen;
using System.Text.RegularExpressions;

namespace CloudSwitch.Persistence.Domain;

public sealed record ApplicationConfiguration
{
    public string Image { get; }
    public string? ImagePullSecretReference { get; }
    public int Port { get; }
    public int CpuMillicores { get; }
    public int MemoryMegabytes { get; }
    public IReadOnlyDictionary<string, string> Settings { get; }
    public IReadOnlyDictionary<string, string> SecretReferences { get; }

    public ApplicationConfiguration(string image, int port, int cpuMillicores, int memoryMegabytes,
        IReadOnlyDictionary<string, string>? settings = null, IReadOnlyDictionary<string, string>? secretReferences = null,
        string? imagePullSecretReference = null)
    {
        DomainGuard.Require(ConfigurationRules.PinnedImage(image), "Pin the application image to an explicit tag or a SHA-256 digest.");
        DomainGuard.Require(port is >= 1 and <= 65535, "Application port must be between 1 and 65535.");
        DomainGuard.Require(cpuMillicores is >= 100 and <= 64000, "CPU must be between 100 and 64000 millicores.");
        DomainGuard.Require(memoryMegabytes is >= 64 and <= 262144, "Memory must be between 64 and 262144 MB.");
        DomainGuard.Require(imagePullSecretReference is null || ConfigurationRules.SecretReference(imagePullSecretReference),
            "The registry credential must be a Vault reference.");
        ImagePullSecretReference = imagePullSecretReference;
        Image = image;
        Port = port;
        CpuMillicores = cpuMillicores;
        MemoryMegabytes = memoryMegabytes;
        Settings = ConfigurationRules.Values(settings, 8192);
        SecretReferences = ConfigurationRules.Secrets(secretReferences);
        DomainGuard.Require(!Settings.Keys.Intersect(SecretReferences.Keys).Any(), "A setting cannot also be a secret reference.");
    }
}

public sealed record HealthCheckPolicy
{
    public string Path { get; }
    public int IntervalSeconds { get; }
    public int TimeoutSeconds { get; }
    public int FailureThreshold { get; }
    public int RecoveryThreshold { get; }

    public HealthCheckPolicy(string path, int intervalSeconds, int timeoutSeconds, int failureThreshold, int recoveryThreshold)
    {
        DomainGuard.Require(path is { Length: > 0 and <= 512 } && path.StartsWith('/') && !path.StartsWith("//")
            && !path.Contains('\\') && !path.Contains('#') && !path.Contains('?'), "Health checks require a local application path.");
        DomainGuard.Require(intervalSeconds is >= 1 and <= 3600 && timeoutSeconds is >= 1 and <= 60
            && timeoutSeconds <= intervalSeconds, "Health check timeout and interval are invalid.");
        DomainGuard.Require(failureThreshold is >= 1 and <= 100 && recoveryThreshold is >= 1 and <= 100,
            "Health check thresholds must be between 1 and 100.");
        Path = path;
        IntervalSeconds = intervalSeconds;
        TimeoutSeconds = timeoutSeconds;
        FailureThreshold = failureThreshold;
        RecoveryThreshold = recoveryThreshold;
    }
}

public sealed record RecoveryPolicy
{
    public RecoveryMode Mode { get; }
    public Guid? TargetConfigurationId { get; }

    public RecoveryPolicy(RecoveryMode mode = RecoveryMode.NotifyOnly, Guid? targetConfigurationId = null)
    {
        DomainGuard.Require(Enum.IsDefined(mode), "Recovery mode is invalid.");
        DomainGuard.Require(mode != RecoveryMode.Automatic || targetConfigurationId is { } id && id != Guid.Empty,
            "Automatic recovery requires a target configuration.");
        Mode = mode;
        TargetConfigurationId = targetConfigurationId;
    }
}

public sealed record TrafficConfiguration
{
    public string Driver { get; }
    public string RecordName { get; }
    public string? ZoneReference { get; }
    public string? CredentialReference { get; }
    public int TtlSeconds { get; }
    public string TlsMode { get; }

    public TrafficConfiguration(string driver, string recordName, string? zoneReference = null, string? credentialReference = null,
        int ttlSeconds = 60, string tlsMode = "full_strict")
    {
        DomainGuard.Require(driver is "simulation" or "cloudflare-dns", "Traffic driver is invalid.");
        DomainGuard.Require(recordName is { Length: <= 253 } && Uri.CheckHostName(recordName) == UriHostNameType.Dns,
            "Traffic control requires a DNS entrypoint name.");
        DomainGuard.Require(driver != "cloudflare-dns" || !string.IsNullOrWhiteSpace(zoneReference)
            && ConfigurationRules.SecretReference(credentialReference), "DNS traffic control requires a zone and credential reference.");
        DomainGuard.Require(ttlSeconds is >= 1 and <= 300, "DNS TTL must be between 1 and 300 seconds.");
        DomainGuard.Require(tlsMode is "full_strict" or "full" or "flexible" or "off", "TLS mode is invalid.");
        Driver = driver;
        RecordName = recordName;
        ZoneReference = zoneReference;
        CredentialReference = credentialReference;
        TtlSeconds = ttlSeconds;
        TlsMode = tlsMode;
    }
}

internal static partial class ConfigurationRules
{
    public static bool PinnedImage(string? value) => !string.IsNullOrWhiteSpace(value) && ImagePattern().IsMatch(value) && !value.EndsWith(":latest", StringComparison.OrdinalIgnoreCase);
    public static bool SecretReference(string? value) => SecretPattern().IsMatch(value ?? "");

    public static IReadOnlyDictionary<string, string> Values(IReadOnlyDictionary<string, string>? values, int maximumLength)
    {
        values ??= FrozenDictionary<string, string>.Empty;
        DomainGuard.Require(values.Count <= 100 && values.All(pair => IdentifierPattern().IsMatch(pair.Key)
            && pair.Value is not null && pair.Value.Length <= maximumLength), "Configuration names or values are invalid.");
        return values.ToFrozenDictionary(StringComparer.Ordinal);
    }

    public static IReadOnlyDictionary<string, string> Secrets(IReadOnlyDictionary<string, string>? values)
    {
        var references = Values(values, 512);
        DomainGuard.Require(references.Values.All(SecretReference), "Credentials must use Vault references.");
        return references;
    }

    [GeneratedRegex(@"\A[a-zA-Z_][a-zA-Z0-9_.-]{0,63}\z")]
    private static partial Regex IdentifierPattern();
    [GeneratedRegex(@"\A[a-zA-Z0-9][a-zA-Z0-9._:/-]*(?:@sha256:[a-fA-F0-9]{64}|:[a-zA-Z0-9_][a-zA-Z0-9_.-]{0,127})\z")]
    private static partial Regex ImagePattern();
    [GeneratedRegex(@"\A(?:vault://[a-zA-Z0-9][a-zA-Z0-9_./-]{0,450}#[a-zA-Z0-9_.-]{1,64}|secret://[a-zA-Z0-9][a-zA-Z0-9_./-]{0,500})\z")]
    private static partial Regex SecretPattern();
}
