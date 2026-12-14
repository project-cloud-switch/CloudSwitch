using CloudSwitch.Api.Authentication;
using CloudSwitch.Api.Infrastructure;
using CloudSwitch.Api.OpenApi;
using CloudSwitch.Api.Services;
using CloudSwitch.Persistence;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using CloudSwitch.Persistence.Diagnostics;

var migrateOnly = args.Contains("--migrate");
var builder = WebApplication.CreateBuilder(args.Where(arg => arg != "--migrate").ToArray());
builder.Logging.AddSafeSerilog(builder.Configuration);
builder.Services.AddProblemDetails(options =>
    options.CustomizeProblemDetails = context =>
        context.ProblemDetails.Extensions["traceId"] = context.HttpContext.TraceIdentifier);
builder.Services.AddExceptionHandler<ApiExceptionHandler>();
builder.Services.AddControllers(options =>
{
    foreach (var status in new[] { 401, 403, 429, 500, 503 })
        options.Filters.Add(new ProducesResponseTypeAttribute(typeof(ProblemDetails), status, "application/problem+json"));
});
builder.Services.Configure<EndpointOptions>(builder.Configuration.GetSection("Endpoints"));
builder.Services.Configure<JsonOptions>(options =>
    options.JsonSerializerOptions.UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow);
builder.Services.AddOptions<AccessOptions>().Bind(builder.Configuration.GetSection("Access")).ValidateOnStart();
builder.Services.AddSingleton<IValidateOptions<AccessOptions>, AccessOptionsValidator>();
builder.Services.AddOptions<SourceOptions>().Bind(builder.Configuration.GetSection("Sources")).ValidateOnStart();
builder.Services.AddApiAuthentication(builder.Configuration, builder.Environment);
builder.Services.AddApiRateLimiting(builder.Configuration);
builder.Services.AddApiInfrastructure(builder.Configuration);
builder.Services.AddScoped<DeploymentService>();
builder.Services.AddScoped<TargetService>();
builder.Services.AddScoped<JobService>();
builder.Services.AddOpenApi(options =>
{
    options.AddDocumentTransformer<BearerSecurityTransformer>();
    options.AddOperationTransformer<BearerSecurityTransformer>();
    options.AddOperationTransformer<ApiOperationTransformer>();
});

var app = builder.Build();

if (migrateOnly)
{
    await using var scope = app.Services.CreateAsyncScope();
    var db = scope.ServiceProvider.GetRequiredService<CloudSwitchDbContext>();
    await db.Database.MigrateAsync();
    return;
}

app.UseExceptionHandler();
app.UseStatusCodePages(context => Results.Problem(statusCode: context.HttpContext.Response.StatusCode,
    extensions: new Dictionary<string, object?> { ["traceId"] = context.HttpContext.TraceIdentifier })
    .ExecuteAsync(context.HttpContext));
app.UseRouting();
app.UseMiddleware<HttpMetricsMiddleware>();
app.UseAuthentication();
app.UseRateLimiter();
app.UseAuthorization();

app.MapHealthChecks("/health/live", new HealthCheckOptions
{
    Predicate = _ => false
}).AllowAnonymous().DisableRateLimiting();

app.MapHealthChecks("/health/ready", new HealthCheckOptions
{
    Predicate = check => check.Tags.Contains("ready"),
    ResultStatusCodes =
    {
        [HealthStatus.Degraded] = StatusCodes.Status503ServiceUnavailable
    }
}).AllowAnonymous().DisableRateLimiting();

app.MapGet("/metrics", (CloudSwitch.Persistence.Diagnostics.CloudSwitchMetrics metrics) =>
    Results.Text(metrics.ExportPrometheus(), "text/plain; version=0.0.4")).AllowAnonymous().DisableRateLimiting();

app.MapControllers();

if (app.Environment.IsDevelopment())
    app.MapOpenApi().AllowAnonymous();

app.Run();
