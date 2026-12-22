namespace Instaffo.Monitor;

public sealed class AccountRemoteWorker(AccountRegistry registry, AccountCoordinator coordinator, Settings settings,
    InstaffoPollingState shared, ILogger<AccountRemoteWorker> logger) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) => PollingSchedule.RunAsync("Remote claims",
        settings.AutoClaimEnabled && !settings.DryRun ? new(settings.RemotePollSeconds, settings.RemoteNightPollSeconds) : new(settings.PollSeconds),
        settings, shared, logger, RunCycleAsync, stoppingToken);

    internal async Task RunCycleAsync(CancellationToken ct)
    {
        shared.Check();
        await shared.PoolWriteGate.WaitAsync(ct);
        try
        {
            shared.Check();
        if (!await coordinator.SynchronizeAsync(ct)) return;
            if (settings.AutoClaimEnabled && !settings.DryRun || registry.Accounts.Any(a => a.Claims.PendingReplacement() is not null))
            {
                foreach (var account in registry.Accounts)
                {
                    if (account.Settings.AccountId != "primary" && !coordinator.PrimaryFull) break;
                    using var scope = logger.BeginScope("Account {Account}", account.Settings.AccountName);
                    var started = System.Diagnostics.Stopwatch.StartNew();
                    await account.ReadRemoteAsync(ct);
                    logger.LogInformation("Remote claim input ready: account {AccountId}, {Count} candidates in {DurationMs}ms",
                        account.Settings.AccountId, account.Candidates()?.Jobs.Count ?? 0, started.ElapsedMilliseconds);
                }
                await coordinator.RouteAsync(ct, assignmentsFresh: true);
            }
        }
        finally { shared.PoolWriteGate.Release(); }
    }
}

public sealed class AccountFullWorker(AccountRegistry registry, AccountCoordinator coordinator, Settings settings,
    InstaffoPollingState shared, ILogger<AccountFullWorker> logger) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) => PollingSchedule.RunAsync("Full pool",
        new(settings.PollSeconds), settings, shared, logger, RunCycleAsync, stoppingToken);

    internal async Task RunCycleAsync(CancellationToken ct)
    {
        shared.Check();
        var scanned = registry.Accounts.Where(a => a.Settings.AccountId == "primary" || coordinator.PrimaryFull
            || a.Claims.PendingReplacement() is not null).ToArray();
        var snapshots = await Task.WhenAll(scanned.Select(async account =>
        {
            using var scope = logger.BeginScope("Account {Account}", account.Settings.AccountName);
            try { return await account.Polling.RefreshFullPoolAsync(account.FullSource, ct); }
            catch (Exception error) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning("Full pool unavailable for account {AccountId} ({Code})", account.Settings.AccountId,
                    error is SourceException ? error.Message : error.GetType().Name);
                return null;
            }
        }));
        await shared.PoolWriteGate.WaitAsync(ct);
        try
        {
            shared.Check();
            try { await coordinator.RouteAsync(ct); }
            catch (SourceException error) when (error.RetryAfter is null)
            { logger.LogWarning("Claim processing paused ({Code})", error.Message); }
            for (var index = 0; index < scanned.Length; index++)
            {
                if (snapshots[index] is not { } snapshot) continue;
                var account = scanned[index];
                var events = account.Pool.Apply(snapshot, DateTimeOffset.UtcNow);
                logger.LogInformation("Complete check: account {AccountId}, {Count} jobs, {Events} events queued",
                    account.Settings.AccountId, snapshot.Jobs.Count, events);
            }
        }
        finally { shared.PoolWriteGate.Release(); }
        foreach (var account in scanned)
            if (account.FullSource is IClaimClient archive)
                await account.Coordinator.SynchronizeArchiveAsync(archive, ct);
    }
}

public sealed class AccountExportWorker(AccountRegistry registry, IHttpClientFactory clients,
    ILoggerFactory logs) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var http = registry.Accounts.Select(_ => clients.CreateClient("pool-descriptions")).ToArray();
        var workers = registry.Accounts.Select((a, i) => new PoolExportWorker(a.Exports,
            new PoolDescriptionSource(http[i], new(a.Pool, logs.CreateLogger<RateLimitRecorder>())), a.Settings,
            logs.CreateLogger<PoolExportWorker>())).ToArray();
        try
        {
            foreach (var worker in workers) await worker.StartAsync(stoppingToken);
            await Task.Delay(Timeout.InfiniteTimeSpan, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally
        {
            foreach (var worker in workers)
            {
                await worker.StopAsync(CancellationToken.None);
                worker.Dispose();
            }
            foreach (var client in http) client.Dispose();
        }
    }
}
