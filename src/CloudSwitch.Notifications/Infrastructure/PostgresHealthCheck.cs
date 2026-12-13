using CloudSwitch.Persistence;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace CloudSwitch.Notifications.Infrastructure;

public sealed class PostgresHealthCheck(DatabaseReadiness database) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context, CancellationToken cancellationToken = default)
        => await database.HasSchemaAsync(cancellationToken)
            ? HealthCheckResult.Healthy()
            : HealthCheckResult.Unhealthy("Database schema is missing; apply migrations before serving traffic.");
}
