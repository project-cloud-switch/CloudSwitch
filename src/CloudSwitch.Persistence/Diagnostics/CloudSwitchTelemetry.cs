using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using OpenTelemetry.Exporter;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Serilog;
using Serilog.Events;
using Serilog.Formatting;

namespace CloudSwitch.Persistence.Diagnostics;

public static class CloudSwitchTelemetry
{
    public static readonly ActivitySource ActivitySource = new("CloudSwitch");

    public static IServiceCollection AddCloudSwitchTelemetry(
        this IServiceCollection services, IConfiguration configuration, string serviceName)
    {
        services.AddOpenTelemetry()
            .ConfigureResource(resource => resource.AddService(serviceName))
            .WithTracing(tracing => tracing
                .AddSource(ActivitySource.Name, "MassTransit", "Microsoft.AspNetCore.SignalR.Server")
                .AddAspNetCoreInstrumentation()
                .AddHttpClientInstrumentation()
                .AddNpgsql()
                .AddOtlpExporter(options =>
                {
                    options.Endpoint = new Uri(configuration.GetValue("OpenTelemetry:Endpoint", "http://localhost:4317")!);
                    options.Protocol = OtlpExportProtocol.Grpc;
                }));
        return services;
    }
}

public sealed class SafeJsonFormatter : ITextFormatter
{
    public void Format(LogEvent logEvent, TextWriter output)
    {
        var payload = new SortedDictionary<string, object?>(StringComparer.Ordinal)
        {
            ["timestamp"] = logEvent.Timestamp,
            ["level"] = logEvent.Level.ToString(),
            ["message"] = SafeDiagnostics.Sanitize(logEvent.RenderMessage())
        };
        if (logEvent.Exception is not null)
        {
            payload["errorCategory"] = SafeDiagnostics.Categorize(logEvent.Exception);
            payload["error"] = SafeDiagnostics.Describe(logEvent.Exception);
        }
        foreach (var (key, value) in logEvent.Properties)
            payload[key] = SafeDiagnostics.Sanitize(value.ToString());
        if (Activity.Current is { } activity)
        {
            payload["traceId"] = activity.TraceId.ToString();
            payload["correlationId"] = activity.GetTagItem("cloudswitch.correlation_id")?.ToString()
                ?? activity.TraceId.ToString();
            payload["spanId"] = activity.SpanId.ToString();
        }
        output.WriteLine(JsonSerializer.Serialize(payload));
    }
}

public static class SafeSerilogExtensions
{
    public static ILoggingBuilder AddSafeSerilog(this ILoggingBuilder logging, IConfiguration configuration)
    {
        logging.ClearProviders();
        logging.AddSerilog(new LoggerConfiguration()
            .ReadFrom.Configuration(configuration)
            .WriteTo.Console(new SafeJsonFormatter())
            .CreateLogger(), dispose: true);
        return logging;
    }
}
