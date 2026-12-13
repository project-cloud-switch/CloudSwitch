using System.Diagnostics;
using CloudSwitch.Persistence.Diagnostics;
using Microsoft.AspNetCore.Routing;

namespace CloudSwitch.Notifications.Infrastructure;

public sealed class HttpMetricsMiddleware(RequestDelegate next, CloudSwitchMetrics metrics)
{
    public async Task InvokeAsync(HttpContext context)
    {
        var started = Stopwatch.GetTimestamp();
        var statusCode = StatusCodes.Status500InternalServerError;
        try
        {
            await next(context);
            statusCode = context.Response.StatusCode;
        }
        finally
        {
            var route = (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText ?? "unmatched";
            metrics.ObserveHttpRequest(context.Request.Method, route, statusCode, Stopwatch.GetElapsedTime(started));
        }
    }
}
