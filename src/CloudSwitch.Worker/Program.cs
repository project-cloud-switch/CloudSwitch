using CloudSwitch.Persistence.Diagnostics;
using System.Runtime.CompilerServices;
using CloudSwitch.Worker;
using CloudSwitch.Worker.Infrastructure;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Diagnostics.HealthChecks;

[assembly: InternalsVisibleTo("CloudSwitch.Worker.Tests")]

var builder = WebApplication.CreateBuilder(args);
builder.Logging.AddSafeSerilog(builder.Configuration);
builder.Services.AddCloudSwitchWorker(builder.Configuration, builder.Environment);
builder.Services.AddProblemDetails();
var app = builder.Build();
app.UseExceptionHandler();
app.UseMiddleware<HttpMetricsMiddleware>();
app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false })
    .AllowAnonymous();
app.MapHealthChecks("/health/ready", new HealthCheckOptions
{
    Predicate = check => check.Tags.Contains("ready"),
    ResultStatusCodes = { [HealthStatus.Degraded] = StatusCodes.Status503ServiceUnavailable }
}).AllowAnonymous();
app.MapGet("/metrics", (CloudSwitchMetrics metrics) =>
    Results.Text(metrics.ExportPrometheus(), "text/plain; version=0.0.4")).AllowAnonymous();
var logger = app.Services.GetRequiredService<ILogger<Program>>();
logger.LogInformation("CloudSwitch Worker simulation is using PostgreSQL and RabbitMQ.");
await app.RunAsync();

internal partial class Program;
