namespace Instaffo.Monitor;

public sealed class InstaffoPollingState(TimeProvider? clock = null, InstaffoPollingState? shared = null) : IDisposable
{
    private readonly object sync = new();
    private DateTimeOffset notBefore;
    private Snapshot? fullPool;
    private DateTimeOffset fullPoolAt;
    private DateTimeOffset Now => (clock ?? TimeProvider.System).GetUtcNow();

    private readonly SemaphoreSlim ownGate = new(1);
    public SemaphoreSlim PoolWriteGate => shared?.PoolWriteGate ?? ownGate;
    internal DateTimeOffset FullPoolObservedAt { get { lock (sync) return fullPoolAt; } }

    internal async Task<Snapshot> RefreshFullPoolAsync(IJobSource source, CancellationToken ct)
    {
        try
        {
            var snapshot = await source.CheckAsync(ct);
            if (!snapshot.Complete || snapshot.RemoteOnly || snapshot.ClaimCandidatesOnly)
                throw new SourceException(snapshot.IncompleteReason ?? "complete_unfiltered_snapshot_required");
            PublishFullPool(snapshot);
            return snapshot;
        }
        catch
        {
            lock (sync) fullPool = null;
            throw;
        }
    }

    internal void PublishFullPool(Snapshot snapshot)
    {
        if (!snapshot.Complete || snapshot.RemoteOnly || snapshot.ClaimCandidatesOnly)
            throw new ArgumentException("A complete unfiltered snapshot is required.", nameof(snapshot));
        lock (sync)
        {
            fullPool = snapshot with { Jobs = snapshot.Jobs.ToArray() };
            fullPoolAt = Now;
        }
    }

    internal Snapshot? FreshFullPool(TimeSpan maxAge)
    {
        lock (sync) return Now - fullPoolAt < maxAge ? fullPool : null;
    }

    internal Snapshot MergeRemoteCandidates(Snapshot remote, TimeSpan maxAge)
    {
        var latest = FreshFullPool(maxAge);
        if (latest is null) return remote;
        var fallback = latest.Jobs.Where(job => !job.WorkModes.HasFlag(WorkModes.Remote) && ClaimPolicy.Priority(job).HasValue)
            .ExceptBy(remote.Jobs.Select(job => job.Id), job => job.Id).ToArray();
        return fallback.Length == 0 ? remote
            : new(remote.Jobs.Concat(fallback).ToArray(), true, ClaimCandidatesOnly: true);
    }

    public TimeSpan RemainingPause
    {
        get
        {
            if (shared is not null) return shared.RemainingPause;
            lock (sync)
            {
                var remaining = notBefore - Now;
                return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
            }
        }
    }

    public void Pause(TimeSpan delay)
    {
        if (shared is not null) { shared.Pause(delay); return; }
        lock (sync)
        {
            var until = Now + (delay > TimeSpan.Zero ? delay : TimeSpan.FromSeconds(1));
            if (until > notBefore) notBefore = until;
        }
    }

    public void Check()
    {
        var remaining = RemainingPause;
        if (remaining > TimeSpan.Zero) throw new SourceException("source_rate_limit_pause", remaining);
    }

    // A rate-limit exception escaping the source means it stopped before dispatch.
    // An actual 429 response to a mutation is returned as a definite rejection.
    public static bool BlockedBeforeSubmission(SourceException error) =>
        error is { Message: "source_rate_limited" or "source_rate_limit_pause", RetryAfter: not null };

    public void Dispose() => ownGate.Dispose();
}
