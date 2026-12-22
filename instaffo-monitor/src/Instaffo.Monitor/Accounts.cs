namespace Instaffo.Monitor;

public sealed class AccountRuntime(Settings settings, JobStore pool, ClaimStore claims, IJobSource remoteSource,
    IJobSource fullSource, IClaimClient client, InstaffoPollingState polling, ILogger<ClaimCoordinator> logger,
    TimeProvider? clock = null) : IAsyncDisposable
{
    public Settings Settings { get; } = settings;
    public JobStore Pool { get; } = pool;
    public ClaimStore Claims { get; } = claims;
    public IJobSource RemoteSource { get; } = remoteSource;
    public IJobSource FullSource { get; } = fullSource;
    public InstaffoPollingState Polling { get; } = polling;
    public ClaimCoordinator Coordinator { get; } = new(client, claims, settings, logger, clock);
    public PoolExportStore Exports { get; } = new(settings);
    private Snapshot? remote;
    private DateTimeOffset remoteAt;
    private DateTimeOffset nextFullFallback;
    private DateTimeOffset Now => (clock ?? TimeProvider.System).GetUtcNow();

    internal Snapshot? Candidates()
    {
        var full = Polling.FreshFullPool(TimeSpan.FromSeconds(Settings.PollSeconds * 2d));
        if (remote is not null && Now - remoteAt < TimeSpan.FromSeconds(Math.Max(Settings.RemotePollSeconds, Settings.RemoteNightPollSeconds) * 2d)
            && (full is null || remoteAt >= Polling.FullPoolObservedAt))
            return Polling.MergeRemoteCandidates(remote, TimeSpan.FromSeconds(Settings.PollSeconds * 2d));
        return full;
    }

    internal async Task ReadRemoteAsync(CancellationToken ct)
    {
        try
        {
            var snapshot = await RemoteSource.CheckRemoteAsync(ct);
            if (!snapshot.Complete || !snapshot.RemoteOnly || snapshot.ClaimCandidatesOnly)
                throw new SourceException("incomplete_remote_pool");
            remote = snapshot;
            remoteAt = Now;
            return;
        }
        catch (Exception error) when (!ct.IsCancellationRequested &&
            error is SourceException { RetryAfter: null } or Microsoft.Playwright.PlaywrightException or TimeoutException)
        {
            remote = null;
        }
        if (Now < nextFullFallback) return;
        nextFullFallback = Now.AddSeconds(Math.Max(20, Settings.PollSeconds));
        await RefreshAsync(ct);
    }

    internal Task<Snapshot> RefreshAsync(CancellationToken ct) => Polling.RefreshFullPoolAsync(RemoteSource, ct);

    public async ValueTask DisposeAsync()
    {
        await RemoteSource.DisposeAsync();
        if (!ReferenceEquals(FullSource, RemoteSource)) await FullSource.DisposeAsync();
        if (Settings.AccountId != "primary") Polling.Dispose();
    }
}

public sealed class AccountRegistry : IAsyncDisposable
{
    public IReadOnlyList<AccountRuntime> Accounts { get; }
    public AccountRegistry(Settings settings, JobStore primaryPool,
        ILoggerFactory logs, InstaffoPollingState shared)
    {
        Accounts = settings.ConfiguredAccounts().Select(account =>
        {
            var configured = settings.ForAccount(account);
            var pool = account.Id == "primary" ? primaryPool : new JobStore(settings.DatabasePath, account.Id);
            var claims = new ClaimStore(settings.DatabasePath, account.Id, account.Name);
            var polling = account.Id == "primary" ? shared : new InstaffoPollingState(shared: shared);
            var recorder = new RateLimitRecorder(pool, logs.CreateLogger<RateLimitRecorder>());
            var remote = new PlaywrightJobSource(configured, logs.CreateLogger<PlaywrightJobSource>(), polling, recorder);
            var full = new PlaywrightJobSource(configured, logs.CreateLogger<PlaywrightJobSource>(), polling, recorder);
            return new AccountRuntime(configured, pool, claims, remote, full, remote, polling, logs.CreateLogger<ClaimCoordinator>());
        }).ToArray();
    }

    internal AccountRegistry(IReadOnlyList<AccountRuntime> accounts) => Accounts = accounts;
    public AccountRuntime Get(string? id) => Accounts.SingleOrDefault(a => a.Settings.AccountId == (id ?? "primary"))
        ?? throw new SourceException("unknown_account");
    public string Name(string id) => Accounts.FirstOrDefault(a => a.Settings.AccountId == id)?.Settings.AccountName ?? id;
    public async ValueTask DisposeAsync()
    {
        foreach (var account in Accounts) await account.DisposeAsync();
    }
}

public sealed class AccountCoordinator(AccountRegistry registry, Settings settings, ILogger<AccountCoordinator> logger)
{
    private readonly SemaphoreSlim routeGate = new(1, 1);
    internal bool PrimaryFull => registry.Accounts[0].Coordinator.LastAssignments?.Claims.Count >= ClaimPolicy.Capacity;

    internal async Task<bool> SynchronizeAsync(CancellationToken ct)
    {
        var complete = true;
        foreach (var account in registry.Accounts)
        {
            using var scope = logger.BeginScope("Account {Account}", account.Settings.AccountName);
            complete &= await account.Coordinator.SynchronizeAsync(ct);
        }
        return complete;
    }

    internal async Task<int> RouteAsync(CancellationToken ct, bool assignmentsFresh = false)
    {
        await routeGate.WaitAsync(ct);
        try { return await RouteCoreAsync(ct, assignmentsFresh); }
        finally { routeGate.Release(); }
    }

    private async Task<int> RouteCoreAsync(CancellationToken ct, bool assignmentsFresh)
    {
        if (!assignmentsFresh && !await SynchronizeAsync(ct)) return 0;
        var pending = registry.Accounts.FirstOrDefault(a => a.Claims.PendingReplacement() is not null);
        if (pending is not null)
        {
            var snapshot = pending.Candidates() ?? await pending.RefreshAsync(ct);
            return await pending.Coordinator.FillSlotsAsync(snapshot, ct, pending.RefreshAsync);
        }
        if (!settings.AutoClaimEnabled || settings.DryRun || registry.Accounts[0].Claims.Unresolved(allAccounts: true).Count > 0) return 0;
        var total = 0;
        foreach (var account in registry.Accounts)
        {
            using var scope = logger.BeginScope("Account {Account}", account.Settings.AccountName);
            while (account.Coordinator.LastAssignments!.Claims.Count < ClaimPolicy.Capacity)
            {
                if (account.Settings.AccountId != "primary"
                    && (!await registry.Accounts[0].Coordinator.SynchronizeAsync(ct) || !PrimaryFull)) return total;
                var snapshot = account.Candidates();
                if (snapshot is null) return total;
                var added = await account.Coordinator.FillSlotsAsync(snapshot, ct, allowReplacement: false, maxClaims: 1);
                total += added;
                if (added == 0) return total;
                if (!await SynchronizeAsync(ct) || registry.Accounts[0].Claims.Unresolved(allAccounts: true).Count > 0) return total;
                if (account.Settings.AccountId != "primary" && !PrimaryFull) return total;
            }
        }
        if (!settings.CanReplaceClaims) return total;
        var best = BestReplacement();
        if (best is null) return total;
        using (logger.BeginScope("Account {Account}", best.Account.Settings.AccountName))
            total += await best.Account.Coordinator.FillSlotsAsync(best.Snapshot, ct,
                async token =>
                {
                    var refreshed = await best.Account.RefreshAsync(token);
                    if (!await SynchronizeAsync(token) || registry.Accounts.Any(a =>
                        a.Settings.AccountId != best.Account.Settings.AccountId && a.Coordinator.LastAssignments!.Claims.Count < ClaimPolicy.Capacity))
                        return new([], false, "free_slot_or_incomplete_account_sync");
                    var currentBest = BestReplacement();
                    if (currentBest?.Account != best.Account || currentBest.Target.ClaimId != best.Target.ClaimId)
                        return new([], false, "replacement_order_changed");
                    return refreshed;
                }, best.Account.RefreshAsync, maxClaims: 0);
        return total;
    }

    private sealed record ReplacementChoice(AccountRuntime Account, Snapshot Snapshot, SourceClaim Target, int Order);

    private ReplacementChoice? BestReplacement()
    {
        var choices = new List<ReplacementChoice>();
        for (var index = 0; index < registry.Accounts.Count; index++)
        {
            var account = registry.Accounts[index];
            var snapshot = account.Candidates();
            if (snapshot is not null && account.Coordinator.ReplacementOffer(snapshot) is { } offer)
                choices.Add(new(account, snapshot, offer.Target, index));
        }
        return choices.OrderByDescending(c => ClaimPolicy.HeldPriority(c.Target.Job))
            .ThenByDescending(c => c.Target.ClaimedAt).ThenBy(c => c.Order)
            .ThenBy(c => c.Target.ClaimId, StringComparer.Ordinal).FirstOrDefault();
    }
}

public sealed class AccountNotificationStore(AccountRegistry registry) : INotificationStore
{
    public IReadOnlyList<PendingNotification> Due(DateTimeOffset now, int limit = 25) =>
        registry.Accounts.SelectMany(a => a.Claims.Due(now, limit)).Concat(registry.Accounts.SelectMany(a => a.Pool.Due(now, limit)))
            .Take(limit).ToArray();
    public void MarkSent(PendingNotification item, string? messageId, DateTimeOffset now)
    {
        var account = registry.Get(item.AccountId);
        if (item.Queue == "claim") account.Claims.MarkSent(item, messageId, now); else account.Pool.MarkSent(item, messageId, now);
    }
    public void Retry(PendingNotification item, DateTimeOffset next, string code)
    {
        var account = registry.Get(item.AccountId);
        if (item.Queue == "claim") account.Claims.Retry(item, next, code); else account.Pool.Retry(item, next, code);
    }
    public DateTimeOffset DeliveryNotBefore() => registry.Get("primary").Pool.DeliveryNotBefore();
    public void DelayDeliveryUntil(DateTimeOffset next) => registry.Get("primary").Pool.DelayDeliveryUntil(next);
}
