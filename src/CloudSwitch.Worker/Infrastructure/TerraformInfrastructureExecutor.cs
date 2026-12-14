using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using CloudSwitch.Contracts;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace CloudSwitch.Worker.Infrastructure;

public sealed partial class TerraformInfrastructureExecutor : IInfrastructureExecutor
{
    private static readonly HashSet<string> DefaultApprovedModules = new(StringComparer.OrdinalIgnoreCase)
    {
        "container-vm-selectel:v1.0.0",
        "container-vm-selectel",
        "selectel-container-vm",
        "local-stateless-v1:local-simulation-v1",
        "local-sim",
        "docker-sim"
    };

    private static readonly HashSet<string> ApprovedProviders = new(StringComparer.OrdinalIgnoreCase)
    {
        "selectel",
        "local",
        "docker",
        "yandex-fallback"
    };

    private static readonly HashSet<string> ProtectedModuleInputs = new(StringComparer.OrdinalIgnoreCase)
    {
        "source", "container_image", "container_port", "cpu_cores", "memory_mb",
        "environment_variables", "secrets", "image_pull_secret"
    };

    private readonly ITerraformProcessRunner _runner;
    private readonly IVaultSecretResolver _vaultResolver;
    private readonly string _terraformExecutable;
    private readonly string _baseWorkingDirectory;
    private readonly string? _backendConnectionString;
    private readonly string? _backendPassword;
    private readonly HashSet<string> _approvedModules;
    private readonly ILogger<TerraformInfrastructureExecutor>? _logger;

    public TerraformInfrastructureExecutor(
        ITerraformProcessRunner runner,
        IVaultSecretResolver vaultResolver,
        string? baseWorkingDirectory = null,
        string? terraformExecutable = null,
        IEnumerable<string>? approvedModules = null,
        ILogger<TerraformInfrastructureExecutor>? logger = null,
        string? backendConnectionString = null)
    {
        _runner = runner ?? throw new ArgumentNullException(nameof(runner));
        _vaultResolver = vaultResolver ?? throw new ArgumentNullException(nameof(vaultResolver));
        _terraformExecutable = terraformExecutable ?? "terraform";
        _baseWorkingDirectory = baseWorkingDirectory ?? Path.Combine(Path.GetTempPath(), "cloudswitch_tf");
        if (!string.IsNullOrWhiteSpace(backendConnectionString))
        {
            var backend = new NpgsqlConnectionStringBuilder(backendConnectionString);
            if (string.IsNullOrWhiteSpace(backend.Host) || string.IsNullOrWhiteSpace(backend.Database)
                || string.IsNullOrWhiteSpace(backend.Username))
                throw new ArgumentException("Terraform backend requires host, database and username.", nameof(backendConnectionString));
            _backendConnectionString = PostgresBackendConnection(backend);
            _backendPassword = backend.Password;
        }
        _approvedModules = approvedModules is not null
            ? new HashSet<string>(approvedModules, StringComparer.OrdinalIgnoreCase)
            : DefaultApprovedModules;
        _logger = logger;
    }

    public async Task<ProvisioningResult> ProvisionAsync(ProvisioningRequest request, CancellationToken cancellationToken = default)
    {
        var startTime = DateTimeOffset.UtcNow;

        if (cancellationToken.IsCancellationRequested)
            return ProvisioningResult.Failure("OPERATION_CANCELLED", "Provisioning was cancelled before execution.", TimeSpan.Zero);

        if (request.Timeout <= TimeSpan.Zero)
            return ProvisioningResult.Failure("TIMEOUT", "Execution timed out.", TimeSpan.Zero);

        // 1. Validate Provider
        if (!ApprovedProviders.Contains(request.Provider))
            return ProvisioningResult.Failure("INVALID_PROVIDER",
                OutputSanitizer.Sanitize($"Provider '{request.Provider}' is not supported or approved."), TimeSpan.Zero);

        // 2. Validate Module
        if (string.IsNullOrWhiteSpace(request.TerraformModule) || !_approvedModules.Contains(request.TerraformModule))
            return ProvisioningResult.Failure("INVALID_MODULE",
                OutputSanitizer.Sanitize($"Module '{request.TerraformModule}' is not in approved allowlist."), TimeSpan.Zero);

        // 3. Validate Pinned Image
        var image = request.Specification.ContainerImage;
        if (string.IsNullOrWhiteSpace(image) || !PinnedImage().IsMatch(image) || image.EndsWith(":latest", StringComparison.OrdinalIgnoreCase))
            return ProvisioningResult.Failure("IMAGE_NOT_PINNED",
                OutputSanitizer.Sanitize("Container image must use an explicit tag or a complete SHA-256 digest."), TimeSpan.Zero);

        // 4. Validate immutable snapshot consistency
        var specification = request.Specification;
        if (specification.TargetConfigurationId != request.TargetConfigurationId
            || specification.Provider != request.Provider || specification.TerraformModule != request.TerraformModule
            || specification.TargetInputs?.Keys.Any(ProtectedModuleInputs.Contains) == true)
            return ProvisioningResult.Failure("INVALID_SNAPSHOT", "Target inputs must match the immutable snapshot and cannot override protected module arguments.", TimeSpan.Zero);

        // 5. Setup isolated working directory
        var workDir = request.WorkingDirectory ?? Path.Combine(_baseWorkingDirectory, $"{request.DeploymentId:N}_{request.Provider}");
        Directory.CreateDirectory(workDir);

        // 6. Resolve Vault secrets
        IReadOnlyDictionary<string, string> appSecrets;
        IReadOnlyDictionary<string, string> targetSecrets;
        string? pullSecret = null;
        try
        {
            appSecrets = await _vaultResolver.ResolveSecretsAsync(specification.SecretReferences, cancellationToken);
            targetSecrets = await _vaultResolver.ResolveSecretsAsync(specification.TargetSecretReferences, cancellationToken);
            if (!string.IsNullOrWhiteSpace(specification.ImagePullSecretReference))
                pullSecret = await _vaultResolver.ResolveSecretAsync(specification.ImagePullSecretReference, cancellationToken);
        }
        catch (Exception ex)
        {
            return ProvisioningResult.Failure("VAULT_RESOLUTION_FAILED",
                OutputSanitizer.Sanitize($"Failed to resolve required Vault secrets: {ex.Message}"), DateTimeOffset.UtcNow - startTime);
        }

        // Compute stable state fingerprint
        var ordered = specification with
        {
            Env = specification.Env?.OrderBy(p => p.Key, StringComparer.Ordinal).ToDictionary(p => p.Key, p => p.Value),
            SecretReferences = specification.SecretReferences?.OrderBy(p => p.Key, StringComparer.Ordinal).ToDictionary(p => p.Key, p => p.Value),
            TargetInputs = specification.TargetInputs?.OrderBy(p => p.Key, StringComparer.Ordinal).ToDictionary(p => p.Key, p => p.Value),
            TargetSecretReferences = specification.TargetSecretReferences?.OrderBy(p => p.Key, StringComparer.Ordinal).ToDictionary(p => p.Key, p => p.Value)
        };
        var identity = $"{request.DeploymentId:D}:{JsonSerializer.Serialize(ordered)}";
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))).ToLowerInvariant();

        // 7. Write Terraform configuration without plaintext secret values
        var tfConfig = GenerateTerraformConfig(specification);
        var mainTfPath = Path.Combine(workDir, "main.tf.json");
        await File.WriteAllTextAsync(mainTfPath, tfConfig, cancellationToken);
        var sensitiveVarsPath = Path.Combine(workDir, "secrets.auto.tfvars.json");
        try
        {
            var resolvedSecrets = new Dictionary<string, string>(appSecrets, StringComparer.Ordinal);
            foreach (var (key, value) in targetSecrets)
                resolvedSecrets[key] = value;
            var sensitiveVars = new JsonObject
            {
                ["application_secrets"] = new JsonObject(resolvedSecrets
                    .Select(pair => new KeyValuePair<string, JsonNode?>(pair.Key, pair.Value))),
                ["image_pull_secret"] = pullSecret
            };
            await File.WriteAllTextAsync(sensitiveVarsPath, sensitiveVars.ToJsonString(), cancellationToken);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(sensitiveVarsPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch
        {
            if (File.Exists(sensitiveVarsPath))
                File.Delete(sensitiveVarsPath);
            throw;
        }

        // Also write metadata for reconciliation
        var metaPath = Path.Combine(workDir, ".cloudswitch_meta.json");
        var meta = new JsonObject
        {
            ["fingerprint"] = fingerprint,
            ["deploymentId"] = request.DeploymentId.ToString(),
            ["provider"] = request.Provider,
            ["module"] = request.TerraformModule
        };
        await File.WriteAllTextAsync(metaPath, meta.ToJsonString(), cancellationToken);

        // 8. Execute Terraform init and apply
        var backendPath = WriteBackendConfigIfNeeded(workDir);
        try
        {
            var initResult = await _runner.RunAsync(
                _terraformExecutable, "init -input=false -no-color", workDir, environmentVariables: BackendEnvironment(), timeout: TimeSpan.FromMinutes(2), cancellationToken: cancellationToken);

            if (initResult.ExitCode != 0)
            {
                return ProvisioningResult.Failure("TERRAFORM_INIT_FAILED",
                    OutputSanitizer.Sanitize($"terraform init failed: {initResult.StandardError}"),
                    DateTimeOffset.UtcNow - startTime);
            }

            if (_backendConnectionString is not null)
            {
                var workspaceResult = await _runner.RunAsync(_terraformExecutable,
                    $"workspace select -or-create=true {WorkspaceName(request.DeploymentId)}", workDir,
                    environmentVariables: BackendEnvironment(), timeout: TimeSpan.FromSeconds(30), cancellationToken: cancellationToken);
                if (workspaceResult.ExitCode != 0)
                    return ProvisioningResult.Failure("TERRAFORM_WORKSPACE_FAILED",
                        OutputSanitizer.Sanitize($"terraform workspace selection failed: {workspaceResult.StandardError}"),
                        DateTimeOffset.UtcNow - startTime);
            }

            var applyResult = await _runner.RunAsync(
                _terraformExecutable, "apply -input=false -auto-approve -no-color", workDir, environmentVariables: BackendEnvironment(), timeout: request.Timeout, cancellationToken: cancellationToken);

            if (applyResult.ExitCode != 0)
            {
                return ProvisioningResult.Failure("TERRAFORM_APPLY_FAILED",
                    OutputSanitizer.Sanitize($"terraform apply failed: {applyResult.StandardError}"),
                    DateTimeOffset.UtcNow - startTime);
            }

            var outputResult = await _runner.RunAsync(
                _terraformExecutable, "output -json", workDir, environmentVariables: BackendEnvironment(), timeout: TimeSpan.FromSeconds(30), cancellationToken: cancellationToken);
            if (outputResult.ExitCode != 0)
                return ProvisioningResult.Failure("TERRAFORM_OUTPUT_FAILED",
                    OutputSanitizer.Sanitize($"terraform output failed: {outputResult.StandardError}"), DateTimeOffset.UtcNow - startTime);
            if (!TryParseTerraformOutputs(outputResult.StandardOutput, request.DeploymentId, out var endpoint, out var deployedId))
                return ProvisioningResult.Failure("TERRAFORM_OUTPUT_INVALID",
                    "Terraform did not return a valid target_endpoint. Provisioning requires manual reconciliation.", DateTimeOffset.UtcNow - startTime);

            var duration = DateTimeOffset.UtcNow - startTime;
            return ProvisioningResult.Success(
                endpoint,
                deployedId,
                fingerprint,
                duration,
                OutputSanitizer.Sanitize(applyResult.StandardOutput));
        }
        finally
        {
            DeleteSensitiveFile(sensitiveVarsPath);
            DeleteSensitiveFile(backendPath);
        }
    }

    public async Task<ReconciliationResult> ReconcileAsync(ReconciliationRequest request, CancellationToken cancellationToken = default)
    {
        var workDir = request.WorkingDirectory ?? Path.Combine(_baseWorkingDirectory, $"{request.DeploymentId:N}_{request.Provider}");
        var metaPath = Path.Combine(workDir, ".cloudswitch_meta.json");
        var statePath = Path.Combine(workDir, "terraform.tfstate");
        var backendPath = WriteBackendConfigIfNeeded(workDir);
        try
        {
            if (_backendConnectionString is null && (!Directory.Exists(workDir) || (!File.Exists(metaPath) && !File.Exists(statePath))))
            {
                return ReconciliationResult.NotFound(
                    $"No existing target infrastructure found for deployment {request.DeploymentId} on provider {request.Provider}.");
        }

        if (_backendConnectionString is not null)
        {
            if (request.Specification is null || !ApprovedProviders.Contains(request.Provider)
                || !_approvedModules.Contains(request.TerraformModule)
                || request.Specification.Provider != request.Provider
                || request.Specification.TerraformModule != request.TerraformModule
                || request.TargetConfigurationId != request.Specification.TargetConfigurationId)
                return ReconciliationResult.Conflict("CONFLICTING_TARGET_STATE",
                    "A consistent frozen target specification is required for durable state reconciliation.");
            Directory.CreateDirectory(workDir);
            await File.WriteAllTextAsync(Path.Combine(workDir, "main.tf.json"),
                GenerateTerraformConfig(request.Specification), cancellationToken);
            var initResult = await _runner.RunAsync(_terraformExecutable,
                "init -input=false -no-color", workDir, environmentVariables: BackendEnvironment(), timeout: TimeSpan.FromMinutes(2), cancellationToken: cancellationToken);
            if (initResult.ExitCode != 0)
                return ReconciliationResult.Conflict("CONFLICTING_TARGET_STATE",
                    OutputSanitizer.Sanitize($"Unable to initialize the durable backend: {initResult.StandardError}"));
            var workspaceResult = await _runner.RunAsync(_terraformExecutable,
                $"workspace select -or-create=true {WorkspaceName(request.DeploymentId)}", workDir,
                environmentVariables: BackendEnvironment(), timeout: TimeSpan.FromSeconds(30), cancellationToken: cancellationToken);
            if (workspaceResult.ExitCode != 0)
                return ReconciliationResult.Conflict("CONFLICTING_TARGET_STATE",
                    OutputSanitizer.Sanitize($"Unable to select the durable workspace: {workspaceResult.StandardError}"));
        }

        string? savedFingerprint = null;
        if (File.Exists(metaPath))
        {
            try
            {
                var metaJson = await File.ReadAllTextAsync(metaPath, cancellationToken);
                var meta = JsonNode.Parse(metaJson);
                savedFingerprint = meta?["fingerprint"]?.ToString();
            }
            catch
            {
                // ignore
            }
        }

        if (request.StateFingerprint is not null && savedFingerprint is not null && request.StateFingerprint != savedFingerprint)
        {
            return ReconciliationResult.Conflict("CONFLICTING_TARGET_STATE", "The target state fingerprint does not match the saved checkpoint.");
        }

        // Run terraform output to inspect existing provisioned state
        var outputResult = await _runner.RunAsync(
            _terraformExecutable, "output -json", workDir, environmentVariables: BackendEnvironment(), timeout: TimeSpan.FromSeconds(30), cancellationToken: cancellationToken);

        if (outputResult.ExitCode != 0)
        {
            return ReconciliationResult.Conflict("CONFLICTING_TARGET_STATE",
                OutputSanitizer.Sanitize($"Unable to read terraform outputs: {outputResult.StandardError}"));
        }

        if (!TryParseTerraformOutputs(outputResult.StandardOutput, request.DeploymentId, out var endpoint, out var deployedId))
            return ReconciliationResult.Conflict("CONFLICTING_TARGET_STATE",
                "Terraform state does not contain a valid target_endpoint. Manual reconciliation is required.");

        if (request.ExpectedTargetEndpoint is not null && request.ExpectedTargetEndpoint != endpoint)
        {
            return ReconciliationResult.Conflict("CONFLICTING_TARGET_STATE",
                $"Expected target endpoint '{request.ExpectedTargetEndpoint}' does not match observed endpoint '{endpoint}'.");
        }

        return ReconciliationResult.Found(
            endpoint,
            deployedId,
            savedFingerprint ?? request.StateFingerprint ?? "converged",
            isHealthy: true);
        }
        finally
        {
            DeleteSensitiveFile(backendPath);
        }
    }

    private string? WriteBackendConfigIfNeeded(string workDir)
    {
        if (_backendConnectionString is null)
            return null;
        Directory.CreateDirectory(workDir);
        var path = Path.Combine(workDir, "backend.tf.json");
        var config = new JsonObject
        {
            ["terraform"] = new JsonObject
            {
                ["backend"] = new JsonObject
                {
                    ["pg"] = new JsonObject
                    {
                        ["conn_str"] = _backendConnectionString,
                        ["schema_name"] = "public"
                    }
                }
            }
        };
        File.WriteAllText(path, config.ToJsonString());
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        return path;
    }

    private IReadOnlyDictionary<string, string>? BackendEnvironment()
        => string.IsNullOrEmpty(_backendPassword)
            ? null
            : new Dictionary<string, string> { ["PGPASSWORD"] = _backendPassword };

    private static string PostgresBackendConnection(NpgsqlConnectionStringBuilder backend)
    {
        var sslMode = backend.SslMode switch
        {
            SslMode.Disable => "disable",
            SslMode.Allow => "allow",
            SslMode.Prefer => "prefer",
            SslMode.Require => "require",
            SslMode.VerifyCA => "verify-ca",
            SslMode.VerifyFull => "verify-full",
            _ => throw new ArgumentException("Unsupported Terraform backend TLS mode.")
        };
        static string Quote(string value) => $"'{value.Replace("\\", "\\\\").Replace("'", "\\'")}'";
        return $"host={Quote(backend.Host!)} port={backend.Port} dbname={Quote(backend.Database!)} user={Quote(backend.Username!)} sslmode={sslMode}";
    }

    private static string WorkspaceName(Guid deploymentId) => $"cloudswitch-{deploymentId:N}";

    private static void DeleteSensitiveFile(string? path)
    {
        if (path is not null && File.Exists(path))
        {
            try { File.Delete(path); } catch { /* best-effort cleanup */ }
        }
    }

    private static string GenerateTerraformConfig(DeploymentSpecification spec)
    {
        var moduleSource = spec.TargetModuleSource ?? spec.TerraformModule ?? "modules/local/stateless";

        var mergedEnv = new JsonObject();
        if (spec.Env is not null)
        {
            foreach (var (k, v) in spec.Env)
                mergedEnv[k] = v;
        }
        mergedEnv["CLOUDSWITCH_APPLICATION_IDENTITY"] = ApplicationIdentity.For(spec);

        var moduleInputs = new JsonObject
        {
            ["source"] = moduleSource,
            ["container_image"] = spec.ContainerImage,
            ["container_port"] = spec.ContainerPort,
            ["cpu_cores"] = spec.CpuCores,
            ["memory_mb"] = spec.MemoryMb,
            ["environment_variables"] = mergedEnv,
            ["secrets"] = "${var.application_secrets}",
            ["image_pull_secret"] = "${var.image_pull_secret}"
        };

        if (spec.TargetInputs is not null)
        {
            foreach (var (k, v) in spec.TargetInputs)
                moduleInputs[k] = v;
        }

        var config = new JsonObject
        {
            ["variable"] = new JsonObject
            {
                ["application_secrets"] = new JsonObject
                {
                    ["type"] = "map(string)",
                    ["sensitive"] = true
                },
                ["image_pull_secret"] = new JsonObject
                {
                    ["type"] = "string",
                    ["sensitive"] = true,
                    ["nullable"] = true,
                    ["default"] = null
                }
            },
            ["module"] = new JsonObject
            {
                ["target_service"] = moduleInputs
            },
            ["output"] = new JsonObject
            {
                ["target_endpoint"] = new JsonObject
                {
                    ["value"] = "${module.target_service.target_endpoint}"
                },
                ["deployed_identity"] = new JsonObject
                {
                    ["value"] = "${module.target_service.deployed_identity}"
                }
            }
        };

        return config.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    private static bool TryParseTerraformOutputs(string outputJson, Guid deploymentId,
        out string targetEndpoint, out string deployedIdentity)
    {
        targetEndpoint = "";
        deployedIdentity = "";
        try
        {
            if (string.IsNullOrWhiteSpace(outputJson) || !outputJson.TrimStart().StartsWith('{'))
                return false;
            var doc = JsonNode.Parse(outputJson);
            var endpoint = doc?["target_endpoint"]?["value"]?.ToString();
            if (string.IsNullOrWhiteSpace(endpoint)
                || !Uri.TryCreate(endpoint, UriKind.Absolute, out var uri)
                || uri.Scheme is not ("http" or "https")
                || !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
                return false;
            targetEndpoint = endpoint;
            deployedIdentity = doc?["deployed_identity"]?["value"]?.ToString() ?? $"tf-vm-{deploymentId:N}"[..12];
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    [GeneratedRegex(@"\A[a-zA-Z0-9][a-zA-Z0-9._:/-]*(?:@sha256:[a-fA-F0-9]{64}|:[a-zA-Z0-9_][a-zA-Z0-9_.-]{0,127})\z")]
    private static partial Regex PinnedImage();
}
