using System.Net;
using CloudSwitch.Persistence.Diagnostics;
using Xunit;

namespace CloudSwitch.Api.Tests;

public sealed class MetricsTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    [Fact]
    public async Task Metrics_endpoint_exposes_http_duration_success_and_error_metrics()
    {
        using var client = factory.CreateClient();
        using (var health = await client.GetAsync("/health/live"))
            Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        using (var unauthorized = await client.GetAsync("/api/v1/me"))
            Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);

        using var response = await client.GetAsync("/metrics");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/plain", response.Content.Headers.ContentType?.MediaType);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("cloudswitch_http_requests_total", body);
        Assert.Contains("method=\"GET\",route=\"/health/live\",status=\"200\"", body);
        Assert.Contains("status=\"401\"", body);
        Assert.Contains("cloudswitch_http_errors_total", body);
        Assert.Contains("cloudswitch_http_request_duration_milliseconds_sum", body);
        Assert.Contains("cloudswitch_http_request_duration_milliseconds_count", body);
    }

    [Fact]
    public void Metrics_export_includes_execution_queue_and_custom_metrics()
    {
        using var metrics = new CloudSwitchMetrics();
        metrics.ObserveJobExecution("Succeeded", "Completed", TimeSpan.FromMilliseconds(25));
        metrics.ObserveRecoveryAttempt();
        metrics.ObserveProbeFailure("Timeout");
        metrics.ObserveUncertainCutover();
        metrics.ObserveOutboxLag(TimeSpan.FromMilliseconds(15));
        metrics.SetTasksPending(3);
        metrics.SetQueueLength("cloudswitch-worker-deployment-requested", 4);
        var body = metrics.ExportPrometheus();

        Assert.Contains("cloudswitch_job_duration_milliseconds_sum", body);
        Assert.Contains("cloudswitch_recovery_attempts_total 1", body);
        Assert.Contains("category=\"Timeout\"", body);
        Assert.Contains("cloudswitch_uncertain_cutovers_total 1", body);
        Assert.Contains("cloudswitch_outbox_lag_milliseconds_sum", body);
        Assert.Contains("cloudswitch_tasks_pending_total 3", body);
        Assert.Contains("queue=\"cloudswitch-worker-deployment-requested\"", body);
        Assert.Contains("cloudswitch_queue_messages", body);
    }

    [Fact]
    public void Metrics_export_escapes_label_values_and_uses_route_templates()
    {
        using var metrics = new CloudSwitchMetrics();
        metrics.ObserveHttpRequest("GET", "/items/{id}\\\"\n", 200, TimeSpan.FromMilliseconds(12.5));
        var body = metrics.ExportPrometheus();

        Assert.Contains("route=\"/items/{id}\\\\\\\"\\n\"", body);
        Assert.Contains("cloudswitch_http_request_duration_milliseconds_sum", body);
        Assert.Contains(" 12.5", body);
    }
}
