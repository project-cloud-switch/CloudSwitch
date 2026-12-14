using CloudSwitch.Persistence;
using CloudSwitch.Persistence.Diagnostics;
using CloudSwitch.Persistence.Repositories;
using CloudSwitch.Worker.Consumers;
using CloudSwitch.Worker.Doctor;
using CloudSwitch.Worker.Infrastructure;
using CloudSwitch.Worker.Orchestration;
using CloudSwitch.Worker.Probing;
using CloudSwitch.Worker.Recovery;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Npgsql;

namespace CloudSwitch.Worker;

public static class DependencyInjection
{
    public static IServiceCollection AddCloudSwitchWorker(this IServiceCollection services,
        IConfiguration configuration, IHostEnvironment environment)
    {
        var isSimulation = configuration.GetValue<bool>("Worker:Simulation");
        if (isSimulation && !environment.IsDevelopment())
            throw new InvalidOperationException("Deterministic simulation is available only in Development.");
        if (!isSimulation && !RealExecutionConfigured(configuration))
            throw new InvalidOperationException(
                "Real execution requires a durable Terraform backend, HTTPS Vault and explicitly enabled HTTPS Cloudflare routing.");

        var connection = configuration.GetConnectionString("Postgres")
            ?? throw new InvalidOperationException("ConnectionStrings:Postgres is required.");
        if (string.IsNullOrWhiteSpace(new NpgsqlConnectionStringBuilder(connection).Host))
            throw new InvalidOperationException("The PostgreSQL connection requires a host.");

        var rabbit = configuration.GetRequiredSection("RabbitMq").Get<RabbitMqOptions>()
            ?? throw new InvalidOperationException("RabbitMq configuration is required.");

        services.AddOptions<RabbitMqOptions>().Bind(configuration.GetSection("RabbitMq")).ValidateDataAnnotations().ValidateOnStart();
        services.AddOptions<WorkerOptions>().Bind(configuration.GetSection("Worker")).ValidateDataAnnotations().ValidateOnStart();
        services.AddOptions<DoctorOptions>().Bind(configuration.GetSection("Doctor"));
        services.AddOptions<HttpHealthProberOptions>().Bind(configuration.GetSection("Probing"));
        services.AddOptions<AccessOptions>().Bind(configuration.GetSection("Access")).ValidateOnStart();
        services.AddSingleton<IValidateOptions<AccessOptions>, AccessOptionsValidator>();
        services.AddOptions<CloudflareOptions>().Bind(configuration.GetSection("Cloudflare"))
            .ValidateDataAnnotations().ValidateOnStart();
        services.AddOptions<SourceOptions>().Bind(configuration.GetSection("Sources")).ValidateOnStart();
        services.AddDbContext<CloudSwitchDbContext>(options => options.UseNpgsql(connection));
        services.AddSingleton(NpgsqlDataSource.Create(connection));
        services.AddSingleton<DatabaseReadiness>();
        services.AddSingleton<CloudSwitch.Persistence.Diagnostics.CloudSwitchMetrics>();
        services.AddCloudSwitchTelemetry(configuration, "CloudSwitch.Worker");
        services.AddHealthChecks().AddCheck<PostgresHealthCheck>("postgres", tags: ["ready"]);

        // Shared persistence services for Doctor and TrafficGuard reconciliation
        services.AddScoped<DeploymentRepository>();
        services.AddScoped<TargetRepository>();
        services.AddScoped<JobRepository>();
        services.AddScoped<UserRepository>();
        services.AddScoped<UnitOfWork>();
        services.AddOptions<ModuleCatalogOptions>().Bind(configuration.GetSection("Terraform"));
        services.AddSingleton<ApprovedModules>();
        services.AddScoped<JobSubmissionService>();
        services.AddScoped<ITrafficGuardReconciliationService, TrafficGuardReconciliationService>();
        services.AddSingleton<ITrafficRouteStateStore, TrafficRouteStateStore>();

        // Probing
        services.AddSingleton<IHttpHealthProber, HttpHealthProber>();

        if (isSimulation)
        {
            services.AddSingleton<IVaultSecretResolver, DeterministicVaultResolver>();
            services.AddSingleton<IInfrastructureExecutor, DeterministicInfrastructureExecutor>();
            services.AddSingleton<ITargetHealthValidator, DeterministicHealthValidator>();
            services.AddSingleton<ITrafficRoutingService, DeterministicTrafficRoutingService>();
        }
        else
        {
            services.AddOptions<VaultOptions>().Bind(configuration.GetSection("Vault")).ValidateDataAnnotations().ValidateOnStart();
            services.AddSingleton(provider => provider.GetRequiredService<IOptions<VaultOptions>>().Value);
            services.AddSingleton<IVaultSecretResolver, ScopedVaultSecretResolver>();
            services.AddSingleton<ITerraformProcessRunner, TerraformProcessRunner>();
            services.AddSingleton<IInfrastructureExecutor>(provider => new TerraformInfrastructureExecutor(
                provider.GetRequiredService<ITerraformProcessRunner>(),
                provider.GetRequiredService<IVaultSecretResolver>(),
                backendConnectionString: configuration.GetValue<string>("Terraform:BackendConnection")));
            services.AddSingleton<ITargetHealthValidator, HttpTargetHealthValidator>();
            services.AddHttpClient<CloudflareTrafficRoutingService>((provider, client) =>
            {
                client.BaseAddress = provider.GetRequiredService<IOptions<CloudflareOptions>>().Value.BaseAddress;
                client.Timeout = Timeout.InfiniteTimeSpan;
            });
            services.AddSingleton<ITrafficRoutingService>(provider =>
                provider.GetRequiredService<CloudflareTrafficRoutingService>());
        }

        services.AddSingleton<IJobLeaseStore, PostgresJobLeaseStore>();
        services.AddSingleton<IMigrationOrchestrator, MigrationOrchestrator>();
        services.AddHostedService<DoctorMonitoringService>();
        services.AddHostedService<JobRecoveryService>();
        services.AddHostedService<MetricsService>();

        services.Configure<MassTransitHostOptions>(options =>
        {
            options.WaitUntilStarted = configuration.GetValue("RabbitMq:WaitUntilStarted", true);
            options.StartTimeout = TimeSpan.FromSeconds(30);
            options.StopTimeout = TimeSpan.FromSeconds(10);
        });

        services.AddMassTransit(bus =>
        {
            bus.AddConsumer<DeploymentRequestedConsumer>();
            bus.ConfigureHealthCheckOptions(options => options.Tags.Add("ready"));
            bus.AddEntityFrameworkOutbox<CloudSwitchDbContext>(outbox =>
            {
                outbox.UsePostgres();
                outbox.UseBusOutbox();
                outbox.QueryDelay = TimeSpan.FromSeconds(1);
            });
            bus.UsingRabbitMq((context, transport) =>
            {
                transport.Host(rabbit.Host, (ushort)rabbit.Port, rabbit.VirtualHost, host =>
                {
                    host.Username(rabbit.Username);
                    host.Password(rabbit.Password);
                });
                transport.ReceiveEndpoint("cloudswitch-worker-deployment-requested", endpoint =>
                {
                    endpoint.ConcurrentMessageLimit = 4;
                    endpoint.UseMessageRetry(retry => retry.Intervals(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10)));
                    endpoint.ConfigureConsumer<DeploymentRequestedConsumer>(context);
                });
            });
        });

        return services;
    }

    private static bool RealExecutionConfigured(IConfiguration configuration)
    {
        var vault = configuration["Vault:Address"];
        var cloudflare = configuration["Cloudflare:BaseAddress"];
        return !string.IsNullOrWhiteSpace(configuration["Terraform:BackendConnection"])
            && !string.IsNullOrWhiteSpace(configuration["Vault:Token"])
            && Uri.TryCreate(vault, UriKind.Absolute, out var vaultAddress) && vaultAddress.Scheme == Uri.UriSchemeHttps
            && configuration.GetValue<bool>("Cloudflare:Enabled")
            && (string.IsNullOrWhiteSpace(cloudflare)
                || Uri.TryCreate(cloudflare, UriKind.Absolute, out var cloudflareAddress)
                && cloudflareAddress.Scheme == Uri.UriSchemeHttps);
    }
}
