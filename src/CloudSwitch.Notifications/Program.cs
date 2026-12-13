using CloudSwitch.Notifications.Authentication;
using CloudSwitch.Notifications.Infrastructure;
using CloudSwitch.Notifications.Subscriptions;
using CloudSwitch.Persistence;
using CloudSwitch.Persistence.Diagnostics;
using CloudSwitch.Persistence.Repositories;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);
builder.Logging.AddSafeConsole();
builder.Services.AddProblemDetails();
builder.Services.AddNotificationsAuthentication(builder.Configuration, builder.Environment);
var connection = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("ConnectionStrings:Postgres is required.");
if (string.IsNullOrWhiteSpace(new NpgsqlConnectionStringBuilder(connection).Host))
    throw new InvalidOperationException("The PostgreSQL connection requires a host.");
builder.Services.AddSingleton(NpgsqlDataSource.Create(connection));
builder.Services.AddDbContext<CloudSwitchDbContext>((provider, options) =>
    options.UseNpgsql(provider.GetRequiredService<NpgsqlDataSource>()));
builder.Services.AddScoped<DeploymentRepository>();
builder.Services.AddScoped<JobRepository>();
builder.Services.AddScoped<UserRepository>();
builder.Services.AddSingleton<DatabaseReadiness>();
builder.Services.AddSingleton<CloudSwitchMetrics>();
builder.Services.AddScoped<ISubscriptionAuthorizer, SubscriptionAuthorizer>();
builder.Services.AddSignalR();
builder.Services.AddHealthChecks().AddCheck<PostgresHealthCheck>("postgres", tags: ["ready"]);

var app = builder.Build();
app.UseExceptionHandler();
app.UseRouting();
app.UseMiddleware<HttpMetricsMiddleware>();
app.UseAuthentication();
app.UseAuthorization();

app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false })
    .AllowAnonymous();
app.MapHealthChecks("/health/ready", new HealthCheckOptions
{
    Predicate = check => check.Tags.Contains("ready"),
    ResultStatusCodes = { [HealthStatus.Degraded] = StatusCodes.Status503ServiceUnavailable }
}).AllowAnonymous();
app.MapGet("/metrics", (CloudSwitchMetrics metrics) =>
    Results.Text(metrics.ExportPrometheus(), "text/plain; version=0.0.4")).AllowAnonymous();
app.MapGet("/api/v1/account", async Task<NotificationAccount> (ICurrentAccount accounts, CancellationToken cancellationToken)
    => await accounts.GetAsync(cancellationToken));
app.MapHub<UpdatesHub>("/hubs/updates").RequireAuthorization();

app.Run();

public partial class Program;
