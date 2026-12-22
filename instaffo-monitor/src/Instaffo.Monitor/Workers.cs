using System.Diagnostics;

namespace Instaffo.Monitor;

public sealed class PollingWorker([FromKeyedServices("full-pool")] IJobSource source, JobStore store, Settings settings,
    ILogger<PollingWorker> logger, ClaimCoordinator coordinator, InstaffoPollingState polling,
    [FromKeyedServices("full-pool")] IClaimClient archiveClient) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) => PollingSchedule.RunAsync(
        "Full pool", new(settings.PollSeconds), settings, polling, logger, async ct =>
        {
            var started = Stopwatch.StartNew();
            var (jobs, events) = await RunCycleAsync(ct);
            logger.LogInformation("Complete check: {Count} jobs, {Events} events queued, {DurationMs}ms",
                jobs, events, started.ElapsedMilliseconds);
        }, stoppingToken);

    public async Task<(int Jobs, int Events)> RunCycleAsync(CancellationToken ct)
    {
        polling.Check();
        var full = await polling.RefreshFullPoolAsync(source, ct);
        int events;
        await polling.PoolWriteGate.WaitAsync(ct);
        try
        {
            polling.Check();
            if (polling.FreshFullPool(TimeSpan.FromSeconds(settings.PollSeconds * 2d)) is { } candidates)
            {
                try
                {
                    await coordinator.FillSlotsAsync(candidates, ct,
                        token => polling.RefreshFullPoolAsync(source, token),
                        token => polling.RefreshFullPoolAsync(source, token));
                }
                catch (SourceException error) when (error.RetryAfter is null)
                {
                    logger.LogWarning("Claim processing paused for this cycle ({Code})", error.Message);
                }
            }
            events = store.Apply(full, DateTimeOffset.UtcNow);
        }
        finally { polling.PoolWriteGate.Release(); }
        await coordinator.SynchronizeArchiveAsync(archiveClient, ct);
        return (full.Jobs.Count, events);
    }
}

public sealed class RemoteClaimWorker(IJobSource source, ClaimStore claims, Settings settings,
    ILogger<RemoteClaimWorker> logger, ClaimCoordinator coordinator, InstaffoPollingState polling,
    TimeProvider? timeProvider = null) : BackgroundService
{
    private DateTimeOffset nextAssignmentSync;
    private DateTimeOffset nextFullFallback;
    private DateTimeOffset Now => (timeProvider ?? TimeProvider.System).GetUtcNow();
    private bool CanClaim => settings.AutoClaimEnabled && !settings.DryRun;

    protected override Task ExecuteAsync(CancellationToken stoppingToken) => PollingSchedule.RunAsync(
        "Remote claims", CanClaim ? new(settings.RemotePollSeconds, settings.RemoteNightPollSeconds) : new(settings.PollSeconds),
        settings, polling, logger, RunCycleAsync, stoppingToken, timeProvider);

    public async Task RunCycleAsync(CancellationToken ct)
    {
        polling.Check();
        var started = Stopwatch.StartNew();
        var scanCandidates = CanClaim || claims.PendingReplacement() is not null;
        if (!scanCandidates && Now < nextAssignmentSync) return;

        // The full worker can fetch concurrently, but cannot persist a new candidate during this check.
        await polling.PoolWriteGate.WaitAsync(ct);
        try
        {
            polling.Check();
            var snapshot = scanCandidates ? await ReadCandidatesAsync(ct) : null;
            if (Now >= nextAssignmentSync)
            {
                nextAssignmentSync = Now.AddSeconds(settings.PollSeconds);
                if (!await coordinator.SynchronizeAsync(ct)) return;
            }
            if (snapshot is not { Complete: true }) return;
            if (snapshot.RemoteOnly || snapshot.ClaimCandidatesOnly)
                logger.LogInformation("Remote claim input ready: {Count} candidates in {DurationMs}ms",
                    snapshot.Jobs.Count, started.ElapsedMilliseconds);
            try
            {
                await coordinator.FillSlotsAsync(snapshot, ct, RefreshCandidatesAsync, RefreshCandidatesAsync);
            }
            catch (SourceException error) when (error.RetryAfter is null)
            {
                logger.LogWarning("Claim processing paused for this cycle ({Code})", error.Message);
            }
        }
        finally { polling.PoolWriteGate.Release(); }
    }

    private async Task<Snapshot> RefreshCandidatesAsync(CancellationToken ct) =>
        await polling.RefreshFullPoolAsync(source, ct);

    private async Task<Snapshot?> ReadCandidatesAsync(CancellationToken ct)
    {
        var remote = await TryReadRemoteAsync(ct);
        if (remote is not null)
            return polling.MergeRemoteCandidates(remote, TimeSpan.FromSeconds(settings.PollSeconds * 2d));
        if (Now < nextFullFallback) return null;
        nextFullFallback = Now.AddSeconds(Math.Max(20, settings.PollSeconds));
        try { return await polling.RefreshFullPoolAsync(source, ct); }
        catch (SourceException error) when (error.RetryAfter is null)
        {
            logger.LogWarning("Full-pool fallback unavailable ({Code})", error.Message);
            return null;
        }
    }

    private async Task<Snapshot?> TryReadRemoteAsync(CancellationToken ct)
    {
        string reason;
        try
        {
            var snapshot = await source.CheckRemoteAsync(ct);
            if (snapshot.Complete && snapshot.RemoteOnly && !snapshot.ClaimCandidatesOnly) return snapshot;
            reason = snapshot.IncompleteReason ?? "invalid_remote_snapshot";
        }
        catch (Exception error) when (!ct.IsCancellationRequested
            && (error is SourceException { RetryAfter: null } or Microsoft.Playwright.PlaywrightException or TimeoutException))
        {
            reason = error is SourceException ? error.Message : error.GetType().Name;
        }
        logger.LogWarning("Remote claim scan failed ({Code}); full-pool fallback runs at most every {Seconds}s",
            reason, Math.Max(20, settings.PollSeconds));
        return null;
    }
}

internal static class PollingSchedule
{
    public static async Task RunAsync(string name, PollingCadence cadence, Settings settings, InstaffoPollingState polling,
        ILogger logger, Func<CancellationToken, Task> cycle, CancellationToken stoppingToken, TimeProvider? timeProvider = null)
    {
        var clock = timeProvider ?? TimeProvider.System;
        var failures = 0;
        int? reportedInterval = null;
        while (!stoppingToken.IsCancellationRequested)
        {
            TimeSpan delay;
            try
            {
                // Both loops stop initiating requests during the same server cooldown.
                for (var pause = polling.RemainingPause; pause > TimeSpan.Zero; pause = polling.RemainingPause)
                    await Task.Delay(pause, clock, stoppingToken);
                var (pollSeconds, _) = cadence.At(clock.GetUtcNow());
                if (cadence.NightSeconds.HasValue && reportedInterval != pollSeconds)
                {
                    logger.LogInformation("{Worker} polling interval: {Seconds}s (UTC schedule)", name, pollSeconds);
                    reportedInterval = pollSeconds;
                }
                var started = clock.GetTimestamp();
                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken))
                {
                    timeout.CancelAfter(TimeSpan.FromSeconds(settings.CheckTimeoutSeconds));
                    await cycle(timeout.Token);
                }
                failures = 0;
                var finished = clock.GetTimestamp();
                // A slow cycle never starts a burst to catch up.
                var anchor = clock.GetElapsedTime(started, finished) < TimeSpan.FromSeconds(pollSeconds) ? started : finished;
                for (var wait = cadence.UntilNextCheck(clock.GetUtcNow(), clock.GetElapsedTime(anchor)); wait > TimeSpan.Zero;
                    wait = cadence.UntilNextCheck(clock.GetUtcNow(), clock.GetElapsedTime(anchor)))
                    await Task.Delay(wait, clock, stoppingToken);
                continue;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception error)
            {
                failures++;
                var (pollSeconds, _) = cadence.At(clock.GetUtcNow());
                delay = TimeSpan.FromSeconds(Math.Min(settings.MaxBackoffSeconds,
                    pollSeconds * Math.Pow(2, Math.Min(failures - 1, 10))));
                if (error is SourceException { RetryAfter: { } serverDelay } && serverDelay > delay) delay = serverDelay;
                var code = error is SourceException sourceError ? sourceError.Message : error.GetType().Name;
                logger.LogWarning("{Worker} cycle failed ({Code}); retry in {Seconds}s", name, code, delay.TotalSeconds);
            }
            try { await Task.Delay(delay, clock, stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
        logger.LogInformation("{Worker} polling stopped", name);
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
