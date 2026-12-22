namespace Instaffo.Monitor;

public sealed partial class ClaimCoordinator(IClaimClient client, ClaimStore claims, Settings settings,
    ILogger<ClaimCoordinator> logger, TimeProvider? timeProvider = null)
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private DateTimeOffset Now => (timeProvider ?? TimeProvider.System).GetUtcNow();
    internal ClaimSnapshot? LastAssignments { get; private set; }

    public async Task<bool> SynchronizeAsync(CancellationToken ct) => await ReadAssignmentsAsync(ct) is not null;

    private async Task<ClaimSnapshot?> ReadAssignmentsAsync(CancellationToken ct)
    {
        try
        {
            var snapshot = await client.ReadClaimsAsync(ct);
            ClaimPolicy.Validate(snapshot);
            LastAssignments = snapshot;
            claims.ApplyAssignments(snapshot, Now);
            foreach (var attempt in claims.Unresolved()) claims.Uncertain(attempt, attempt.ErrorCode ?? "submission_interrupted", Now);
            logger.LogInformation("Assignments synchronized: {Count}/{Capacity}; {Unresolved} unresolved attempts; account {AccountId}",
                snapshot.Claims.Count, ClaimPolicy.Capacity, claims.Unresolved().Count, settings.AccountId);
            return snapshot;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            LastAssignments = null;
            var code = Code(error);
            claims.SyncFailed(code);
            logger.LogWarning("Assignment sync failed ({Code}); claimed status retained; automatic claiming paused", code);
            if (error is SourceException { RetryAfter: not null }) throw;
            return null;
        }
    }

    public async Task SynchronizeArchiveAsync(IClaimClient archiveClient, CancellationToken ct)
    {
        if (claims.LastArchiveSync() is { } last && Now - last < TimeSpan.FromMinutes(15)) return;
        try
        {
            var snapshot = await archiveClient.ReadSourcingLinksAsync(ct);
            claims.SaveArchive(snapshot, Now);
            logger.LogInformation("Saved sourcing-link archive: {Count} records; unassociated links are not treated as historical claims", snapshot.Links.Count);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            logger.LogWarning("Sourcing-link archive unavailable ({Code}); saved claim links retained", Code(error));
            if (error is SourceException { RetryAfter: not null }) throw;
        }
    }

    public async Task<int> FillSlotsAsync(Snapshot snapshot, CancellationToken ct,
        Func<CancellationToken, Task<Snapshot>>? refreshPool = null,
        Func<CancellationToken, Task<Snapshot>>? refreshRestorePool = null, bool allowReplacement = true,
        int maxClaims = ClaimPolicy.Capacity)
    {
        if (!snapshot.Complete) return 0;
        if (!await gate.WaitAsync(0, ct)) return 0;
        try
        {
            if (claims.PendingReplacement() is { } pending)
                return await ContinueReplacementAsync(pending, snapshot, refreshRestorePool ?? refreshPool, ct);
            if (!settings.AutoClaimEnabled || settings.DryRun || claims.Unresolved(allAccounts: true).Count > 0) return 0;
            var (filled, assignments) = maxClaims == 0 ? (0, LastAssignments) : await FillOpenSlotsAsync(snapshot, ct, maxClaims);
            if (allowReplacement && settings.CanReplaceClaims && refreshPool is not null && assignments?.Claims.Count == ClaimPolicy.Capacity
                && claims.Unresolved().Count == 0)
                filled += await TryReplaceAsync(snapshot, assignments, refreshPool, refreshRestorePool ?? refreshPool, ct);
            return filled;
        }
        finally { gate.Release(); }
    }

    internal (SourceClaim Target, Job Candidate)? ReplacementOffer(Snapshot snapshot) =>
        LastAssignments is null ? null : SelectReplacement(snapshot, LastAssignments);

    private IEnumerable<(Job Job, (int Language, int SalesPreference, int Arrangement, int Location, int Category)? Priority)> RankCandidates(Snapshot snapshot)
    {
        var previouslyClaimed = claims.EverClaimed();
        return snapshot.Jobs.Where(job => !previouslyClaimed.Contains(job.Id))
            .Select(job => (Job: job, Priority: ClaimPolicy.Priority(job)))
            .Where(candidate => candidate.Priority.HasValue)
            .OrderBy(candidate => candidate.Priority)
            .ThenBy(candidate => candidate.Job.Id, StringComparer.Ordinal);
    }

    private async Task<(int Filled, ClaimSnapshot? Assignments)> FillOpenSlotsAsync(Snapshot snapshot, CancellationToken ct,
        int maxClaims = ClaimPolicy.Capacity)
    {
        var filled = 0;
        ClaimSnapshot? assignments = null;
        foreach (var (job, _) in RankCandidates(snapshot))
        {
            ct.ThrowIfCancellationRequested();
            // Include manual assignments and recheck capacity immediately before every submission.
            assignments = await ReadAssignmentsAsync(ct);
            if (assignments is null || assignments.Claims.Count >= ClaimPolicy.Capacity || claims.Unresolved().Count > 0) break;
            if (claims.EverClaimed().Contains(job.Id)) continue;
            var result = await SubmitAsync(job, ct);
            if (result.Outcome == ClaimOutcome.Confirmed)
            {
                filled++;
                if (filled >= maxClaims) break;
                continue;
            }
            if (result.Outcome == ClaimOutcome.Rejected)
            {
                if (result.Code is not ("claim_http_409" or "claim_http_404"))
                    throw new SourceException(result.Code ?? "claim_rejected", result.RetryAfter);
                continue;
            }
            // A read-after-timeout can recover success. Absence never licenses resubmission.
            await SynchronizeAsync(ct);
            return (filled, null);
        }
        if (filled > 0 && assignments is not null) assignments = await ReadAssignmentsAsync(ct);
        return (filled, assignments);
    }

    private async Task<ClaimResult> SubmitAsync(Job job, CancellationToken ct, ClaimReplacement? replacement = null)
    {
        ct.ThrowIfCancellationRequested();
        var attempt = claims.BeginAttempt(job, Now, replacement);
        ClaimResult result;
        try { result = await client.ClaimAsync(job.Id, ct); }
        catch (SourceException error) when (InstaffoPollingState.BlockedBeforeSubmission(error))
        {
            claims.Reject(attempt, error.Message);
            throw;
        }
        catch (Exception error)
        {
            claims.Uncertain(attempt, Code(error), Now);
            if (ct.IsCancellationRequested) throw;
            return new(ClaimOutcome.Uncertain, Code: Code(error));
        }
        if (result.Outcome == ClaimOutcome.Confirmed && result.Claim is not null)
        {
            claims.Confirm(attempt, result.Claim, Now);
            logger.LogInformation("Saved automatic claim {ClaimId}; account {AccountId}", result.Claim.ClaimId, settings.AccountId);
            return result;
        }
        if (result.Outcome == ClaimOutcome.Rejected) claims.Reject(attempt, result.Code ?? "claim_rejected");
        else
        {
            claims.Uncertain(attempt, result.Code ?? "claim_unconfirmed", Now);
            result = result with { Outcome = ClaimOutcome.Uncertain };
        }
        ct.ThrowIfCancellationRequested();
        return result;
    }

    private static string Code(Exception error) => error is SourceException ? error.Message : error.GetType().Name;
}
