using CloudSwitch.Persistence.Diagnostics;
using CloudSwitch.Worker.Orchestration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CloudSwitch.Worker.Recovery;

public sealed class JobRecoveryService(IJobLeaseStore store, IMigrationOrchestrator orchestrator,
    IOptions<WorkerOptions> options, ILogger<JobRecoveryService> logger, CloudSwitchMetrics? metrics = null) : BackgroundService
{
    public async Task RecoverStaleJobsAsync(CancellationToken cancellationToken = default)
    {
        var requests = await store.FindStaleJobsAsync(DateTimeOffset.UtcNow, 100, cancellationToken);
        if (requests.Count == 0)
            return;

        var maxConcurrency = Math.Max(1, options.Value.MaxConcurrentRecoveries);
        using var semaphore = new SemaphoreSlim(maxConcurrency, maxConcurrency);
        var tasks = requests.Select(async request =>
        {
            await semaphore.WaitAsync(cancellationToken);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                metrics?.ObserveRecoveryAttempt();
                await orchestrator.ExecuteMigrationAsync(request, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception error)
            {
                logger.LogError(
                    "Isolated recovery failure for JobId={JobId} CorrelationId={CorrelationId} Category={Category}. Continuing recovery scan.",
                    request.JobId, request.CorrelationId, SafeDiagnostics.Categorize(error));
            }
            finally
            {
                semaphore.Release();
            }
        });
        await Task.WhenAll(tasks);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(options.Value.RecoveryIntervalSeconds));
        do
        {
            try
            {
                await RecoverStaleJobsAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception error)
            {
                logger.LogError(
                    "Stale job recovery scan failed; it will retry on the next scan. category={Category}.",
                    SafeDiagnostics.Categorize(error));
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
