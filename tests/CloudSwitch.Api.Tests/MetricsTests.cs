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
