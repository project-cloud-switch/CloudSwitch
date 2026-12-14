using System.Diagnostics;
using System.Text.Json;
using CloudSwitch.Persistence.Diagnostics;
using Serilog.Events;
using Serilog.Parsing;
using Xunit;

namespace CloudSwitch.Api.Tests;

public sealed class TelemetryTests
{
    [Fact]
    public void Safe_json_formatter_redacts_secrets_and_includes_trace_fields()
    {
        const string secret = "synthetic-telemetry-secret";
        var logEvent = new LogEvent(DateTimeOffset.Now, LogEventLevel.Error,
            new InvalidOperationException($"password={secret}"),
            new MessageTemplate([new TextToken("Authorization: Bearer " + secret)]), []);
        using var activity = new Activity("telemetry-test").Start();
        activity.SetTag("cloudswitch.correlation_id", "synthetic-correlation");
        using var writer = new StringWriter();
        new SafeJsonFormatter().Format(logEvent, writer);
        var body = writer.ToString();
        var json = JsonDocument.Parse(body).RootElement;

        Assert.DoesNotContain(secret, body);
        Assert.Equal(Activity.Current!.TraceId.ToString(), json.GetProperty("traceId").GetString());
        Assert.Equal("synthetic-correlation", json.GetProperty("correlationId").GetString());
        Assert.Equal("internal_error", json.GetProperty("errorCategory").GetString());
        Assert.False(string.IsNullOrWhiteSpace(json.GetProperty("message").GetString()));
    }
}
