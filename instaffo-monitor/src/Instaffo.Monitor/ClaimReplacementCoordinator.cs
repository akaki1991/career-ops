namespace Instaffo.Monitor;

public sealed partial class ClaimCoordinator
{
    private (SourceClaim Target, Job Candidate)? SelectReplacement(Snapshot poolSnapshot, ClaimSnapshot assignments)
    {
        var candidate = RankCandidates(poolSnapshot).FirstOrDefault();
        if (candidate.Priority is null) return null;
        var replaceable = claims.ReplaceableClaimIds();
        var target = assignments.Claims.Where(held => replaceable.Contains(held.ClaimId))
            .Select(held => (Claim: held, Priority: ClaimPolicy.HeldPriority(held.Job)))
            .Where(held => held.Priority.HasValue)
            .OrderByDescending(held => held.Priority)
            .ThenByDescending(held => held.Claim.ClaimedAt)
            .ThenBy(held => held.Claim.ClaimId, StringComparer.Ordinal)
            .FirstOrDefault();
        if (target.Priority is null || candidate.Priority.Value.CompareTo(target.Priority.Value) >= 0
            || claims.RecentFailedReplacements(Now).Contains((target.Claim.Job.Id, candidate.Job.Id)))
            return null;
        return (target.Claim, candidate.Job);
    }

    private async Task<int> TryReplaceAsync(Snapshot snapshot, ClaimSnapshot assignments,
        Func<CancellationToken, Task<Snapshot>> refreshPool,
        Func<CancellationToken, Task<Snapshot>> refreshRestorePool, CancellationToken ct)
    {
        if (SelectReplacement(snapshot, assignments) is not { } proposed) return 0;
        var freshPool = await refreshPool(ct);
        if (!freshPool.Complete || freshPool.RemoteOnly || freshPool.ClaimCandidatesOnly) return 0;
        var freshAssignments = await ReadAssignmentsAsync(ct);
        if (freshAssignments is null || claims.Unresolved().Count > 0) return 0;
        if (freshAssignments.Claims.Count < ClaimPolicy.Capacity)
            return (await FillOpenSlotsAsync(freshPool, ct)).Filled;
        if (freshAssignments.Claims.Count != ClaimPolicy.Capacity
            || SelectReplacement(freshPool, freshAssignments) is not { } fresh
            || fresh.Target.ClaimId != proposed.Target.ClaimId || fresh.Candidate.Id != proposed.Candidate.Id)
            return 0;

        ct.ThrowIfCancellationRequested();
        var operation = claims.BeginReplacement(fresh.Target, fresh.Candidate, Now);
        ReleaseResult result;
        try { result = await client.ReleaseAsync(fresh.Target.ClaimId, ct); }
        catch (SourceException error) when (InstaffoPollingState.BlockedBeforeSubmission(error))
        {
            claims.AdvanceReplacement(operation, ReplacementPhase.Failed, Now);
            throw;
        }
        catch (Exception error)
        {
            logger.LogWarning("Replacement {Reference}: release outcome needs reconciliation ({Code})", operation.Id, Code(error));
            ct.ThrowIfCancellationRequested();
            result = new(ClaimOutcome.Uncertain);
        }
        if (result.Outcome == ClaimOutcome.Rejected)
        {
            claims.AdvanceReplacement(operation, ReplacementPhase.Failed, Now);
            throw new SourceException(result.Code ?? "release_rejected", result.RetryAfter);
        }
        return await ContinueReplacementAsync(operation, freshPool, refreshRestorePool, ct);
    }

    private async Task<int> ContinueReplacementAsync(ClaimReplacement operation, Snapshot snapshot,
        Func<CancellationToken, Task<Snapshot>>? refreshPool, CancellationToken ct)
    {
        var assignments = await ReadAssignmentsAsync(ct);
        if (assignments is null) return 0;

        if (operation.Phase == ReplacementPhase.ReleasePending)
        {
            if (assignments.Claims.Any(held => held.ClaimId == operation.OldClaimId)) return 0;
            operation = claims.AdvanceReplacement(operation, ReplacementPhase.Released, Now);
        }

        if (operation.Phase == ReplacementPhase.ClaimPending)
        {
            var phase = SubmissionPhase(operation, ReplacementPhase.Succeeded, ReplacementPhase.RestoreNeeded);
            if (phase is null) return 0;
            operation = claims.AdvanceReplacement(operation, phase.Value, Now);
            if (phase == ReplacementPhase.Succeeded) return 1;
        }

        if (operation.Phase == ReplacementPhase.Released)
        {
            if (snapshot.RemoteOnly || snapshot.ClaimCandidatesOnly)
            {
                if (refreshPool is null) return 0;
                snapshot = await refreshPool(ct);
                if (!snapshot.Complete || snapshot.RemoteOnly || snapshot.ClaimCandidatesOnly) return 0;
                assignments = await ReadAssignmentsAsync(ct);
                if (assignments is null) return 0;
            }
            if (assignments.Claims.Any(held => held.Job.Id == operation.CandidateJobId))
            {
                claims.AdvanceReplacement(operation, ReplacementPhase.Succeeded, Now);
                return 0;
            }
            if (assignments.Claims.Count >= ClaimPolicy.Capacity || assignments.Claims.Any(held => held.Job.Id == operation.OldJobId))
            {
                claims.AdvanceReplacement(operation, ReplacementPhase.Failed, Now);
                return 0;
            }
            var candidate = RankCandidates(snapshot).FirstOrDefault(item => item.Job.Id == operation.CandidateJobId).Job;
            if (candidate is not null)
            {
                if (!settings.CanReplaceClaims || claims.Unresolved().Count > 0) return 0;
                var result = await SubmitAsync(candidate, ct, operation);
                operation = claims.PendingReplacement()!;
                var phase = await ReconcileSubmissionAsync(operation, result, ReplacementPhase.Succeeded, ReplacementPhase.RestoreNeeded, ct);
                if (phase is null) return 0;
                operation = claims.AdvanceReplacement(operation, phase.Value, Now);
                if (phase == ReplacementPhase.Succeeded)
                {
                    if (result.Outcome == ClaimOutcome.Confirmed) await ReadAssignmentsAsync(ct);
                    return 1;
                }
            }
            else operation = claims.AdvanceReplacement(operation, ReplacementPhase.RestoreNeeded, Now);
        }

        if (operation.Phase == ReplacementPhase.RestorePending)
        {
            // Restoring frees no additional slot, so any settled restoration ends the failed upgrade.
            if (SubmissionPhase(operation, ReplacementPhase.Failed, ReplacementPhase.Failed) is not null)
                claims.AdvanceReplacement(operation, ReplacementPhase.Failed, Now);
            return 0;
        }

        if (operation.Phase != ReplacementPhase.RestoreNeeded || !settings.CanReplaceClaims || refreshPool is null
            || claims.Unresolved().Count > 0) return 0;
        var freshPool = await refreshPool(ct);
        if (!freshPool.Complete || freshPool.RemoteOnly || freshPool.ClaimCandidatesOnly) return 0;
        var restore = freshPool.Jobs.FirstOrDefault(job => job.Id == operation.OldJobId);
        var current = await ReadAssignmentsAsync(ct);
        if (current is null || claims.Unresolved().Count > 0) return 0;
        if (current.Claims.Any(held => held.Job.Id == operation.CandidateJobId))
            claims.AdvanceReplacement(operation, ReplacementPhase.Succeeded, Now);
        else if (restore is null || ClaimPolicy.IsSap(restore) || current.Claims.Count >= ClaimPolicy.Capacity
            || current.Claims.Any(held => held.Job.Id == operation.OldJobId))
            claims.AdvanceReplacement(operation, ReplacementPhase.Failed, Now);
        else
        {
            var result = await SubmitAsync(restore, ct, operation);
            operation = claims.PendingReplacement()!;
            var phase = await ReconcileSubmissionAsync(operation, result, ReplacementPhase.Failed, ReplacementPhase.Failed, ct);
            if (phase is not null) claims.AdvanceReplacement(operation, phase.Value, Now);
            if (result.Outcome == ClaimOutcome.Confirmed) await ReadAssignmentsAsync(ct);
        }
        return 0;
    }

    private ReplacementPhase? SubmissionPhase(ClaimReplacement operation, ReplacementPhase confirmed, ReplacementPhase rejected) =>
        claims.ReplacementAttemptStatus(operation.AttemptId!) switch
        {
            "confirmed" => confirmed,
            "rejected" or "resolved_not_applied" => rejected,
            _ => null
        };

    private async Task<ReplacementPhase?> ReconcileSubmissionAsync(ClaimReplacement operation, ClaimResult result,
        ReplacementPhase confirmed, ReplacementPhase rejected, CancellationToken ct)
    {
        if (result.Outcome == ClaimOutcome.Rejected && result.Code is not ("claim_http_404" or "claim_http_409"))
            throw new SourceException(result.Code ?? "replacement_claim_rejected", result.RetryAfter);
        if (result.Outcome == ClaimOutcome.Uncertain && await ReadAssignmentsAsync(ct) is null) return null;
        return SubmissionPhase(operation, confirmed, rejected);
    }
}
