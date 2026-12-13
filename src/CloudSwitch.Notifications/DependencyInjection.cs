using CloudSwitch.Notifications.Authentication;
using CloudSwitch.Notifications.Delivery;
using CloudSwitch.Notifications.Infrastructure;
using CloudSwitch.Notifications.Subscriptions;
using CloudSwitch.Persistence;
using CloudSwitch.Persistence.Diagnostics;
using CloudSwitch.Persistence.Repositories;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;

namespace CloudSwitch.Notifications;

public static class DependencyInjection
{
    public static IServiceCollection AddCloudSwitchNotifications(
        this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
    {
        services.AddNotificationsAuthentication(configuration, environment);
        var connection = configuration.GetConnectionString("Postgres")
            ?? throw new InvalidOperationException("ConnectionStrings:Postgres is required.");
        if (string.IsNullOrWhiteSpace(new NpgsqlConnectionStringBuilder(connection).Host))
            throw new InvalidOperationException("The PostgreSQL connection requires a host.");
        services.AddSingleton(NpgsqlDataSource.Create(connection));
        services.AddDbContext<CloudSwitchDbContext>((provider, options) =>
            options.UseNpgsql(provider.GetRequiredService<NpgsqlDataSource>()));
        services.AddScoped<DeploymentRepository>();
        services.AddScoped<JobRepository>();
        services.AddScoped<UserRepository>();
        services.AddSingleton<DatabaseReadiness>();
        services.AddSingleton<CloudSwitchMetrics>();
        services.AddCloudSwitchTelemetry(configuration, "CloudSwitch.Notifications");
        services.AddScoped<ISubscriptionAuthorizer, SubscriptionAuthorizer>();
        services.AddScoped<INotificationDeliveryService, NotificationDeliveryService>();
        services.AddSingleton<INotificationSender, SignalRNotificationSender>();
        services.AddHostedService<NotificationReplayService>();
        services.AddHostedService<MetricsService>();
        services.AddOptions<RabbitMqOptions>().Bind(configuration.GetSection(RabbitMqOptions.SectionName))
            .ValidateDataAnnotations().ValidateOnStart();
        services.AddSignalR();
        services.AddHealthChecks().AddCheck<PostgresHealthCheck>("postgres", tags: ["ready"]);
        services.AddMassTransit(bus =>
        {
            bus.AddConsumer<JobStatusChangedConsumer>();
            bus.AddConsumer<DeploymentHealthChangedConsumer>();
            bus.ConfigureHealthCheckOptions(options => options.Tags.Add("ready"));
            bus.UsingRabbitMq((context, transport) =>
            {
                var rabbit = context.GetRequiredService<IOptions<RabbitMqOptions>>().Value;
                transport.Host(rabbit.Host, (ushort)rabbit.Port, rabbit.VirtualHost, host =>
                {
                    host.Username(rabbit.Username);
                    host.Password(rabbit.Password);
                });
                transport.ReceiveEndpoint("cloudswitch-notifications-job-status-changed", endpoint =>
                {
                    endpoint.ConcurrentMessageLimit = 1;
                    endpoint.UseMessageRetry(retry => retry.Intervals(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10)));
                    endpoint.ConfigureConsumer<JobStatusChangedConsumer>(context);
                });
                transport.ReceiveEndpoint("cloudswitch-notifications-deployment-health-changed", endpoint =>
                {
                    endpoint.ConcurrentMessageLimit = 1;
                    endpoint.UseMessageRetry(retry => retry.Intervals(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10)));
                    endpoint.ConfigureConsumer<DeploymentHealthChangedConsumer>(context);
                });
            });
        });
        services.Configure<MassTransitHostOptions>(options =>
        {
            options.WaitUntilStarted = configuration.GetValue("RabbitMq:WaitUntilStarted", true);
            options.StartTimeout = TimeSpan.FromSeconds(30);
            options.StopTimeout = TimeSpan.FromSeconds(10);
        });
        return services;
    }
}
