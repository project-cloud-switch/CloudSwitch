using CloudSwitch.Notifications;
using CloudSwitch.Notifications.Authentication;
using CloudSwitch.Notifications.Infrastructure;
using CloudSwitch.Notifications.Subscriptions;
using CloudSwitch.Persistence.Diagnostics;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Diagnostics.HealthChecks;

var builder = WebApplication.CreateBuilder(args);
builder.Logging.AddSafeSerilog(builder.Configuration);
builder.Services.AddProblemDetails();
builder.Services.AddCloudSwitchNotifications(builder.Configuration, builder.Environment);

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
app.MapNotificationsResyncEndpoints();

app.Run();

public partial class Program;
