using System.Diagnostics;

namespace Instaffo.Monitor;

public sealed class PollingWorker(IJobSource source, JobStore store, Settings settings, ILogger<PollingWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var failures = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            var started = Stopwatch.StartNew();
            var delay = TimeSpan.FromSeconds(settings.PollSeconds);
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(settings.CheckTimeoutSeconds));
                // Single awaited loop: no timer callback can start another check while this one is running.
                var snapshot = await source.CheckAsync(timeout.Token);
                if (!snapshot.Complete) throw new SourceException(snapshot.IncompleteReason ?? "incomplete_snapshot");
                var events = store.Apply(snapshot, DateTimeOffset.UtcNow);
                logger.LogInformation("Complete check: {Count} jobs, {Events} events queued, {DurationMs}ms", snapshot.Jobs.Count, events, started.ElapsedMilliseconds);
                failures = 0;
                // No catch-up bursts when a full traversal takes longer than the configured cadence.
                delay = TimeSpan.FromMilliseconds(Math.Max(1000, settings.PollSeconds * 1000 - started.ElapsedMilliseconds));
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception error)
            {
                failures++;
                delay = TimeSpan.FromSeconds(Math.Min(settings.MaxBackoffSeconds,
                    settings.PollSeconds * Math.Pow(2, Math.Min(failures - 1, 10))));
                if (error is SourceException { RetryAfter: { } serverDelay } && serverDelay > delay) delay = serverDelay;
                var code = error is SourceException sourceError ? sourceError.Message : error.GetType().Name;
                logger.LogWarning("Check failed ({Code}); history unchanged; retry in {Seconds}s", code, delay.TotalSeconds);
            }
            try { await Task.Delay(delay, stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
        logger.LogInformation("Polling stopped");
    }
}

public sealed class NotificationWorker(OutboxDispatcher dispatcher, Settings settings, ILogger<NotificationWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (settings.DryRun)
        {
            logger.LogWarning("Dry run: Discord delivery disabled; outbox events remain pending");
            return;
        }
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await dispatcher.DrainAsync(DateTimeOffset.UtcNow, stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception error) { logger.LogWarning("Outbox pass failed ({Type}); pending events retained", error.GetType().Name); }
            try { await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }
}
