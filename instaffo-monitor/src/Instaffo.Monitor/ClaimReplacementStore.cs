namespace Instaffo.Monitor;

public sealed partial class ClaimStore
{
    public ClaimReplacement? PendingReplacement()
    {
        using var connection = Open(true);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT replacement_id,old_claim_id,old_job_id,candidate_job_id,phase,
                CASE WHEN phase='RestorePending' THEN restore_attempt_id ELSE claim_attempt_id END
            FROM claim_replacements WHERE completed_at IS NULL AND account_id=$account;
            """;
        command.Parameters.AddWithValue("$account", accountId);
        using var row = command.ExecuteReader();
        return row.Read() ? new(row.GetString(0), row.GetString(1), row.GetString(2), row.GetString(3),
            Enum.Parse<ReplacementPhase>(row.GetString(4)), row.IsDBNull(5) ? null : row.GetString(5)) : null;
    }

    public HashSet<(string OldJobId, string CandidateJobId)> RecentFailedReplacements(DateTimeOffset now)
    {
        using var connection = Open(true);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT old_job_id,candidate_job_id FROM claim_replacements
            WHERE account_id=$account AND phase='Failed' AND completed_at > $cutoff;
            """;
        command.Parameters.AddWithValue("$cutoff", Stamp(now.AddMinutes(-15)));
        command.Parameters.AddWithValue("$account", accountId);
        using var rows = command.ExecuteReader();
        var pairs = new HashSet<(string, string)>();
        while (rows.Read()) pairs.Add((rows.GetString(0), rows.GetString(1)));
        return pairs;
    }

    public ClaimReplacement BeginReplacement(SourceClaim target, Job candidate, DateTimeOffset now)
    {
        using var connection = Open();
        var replacement = new ClaimReplacement(Guid.NewGuid().ToString("D"), target.ClaimId, target.Job.Id,
            candidate.Id, ReplacementPhase.ReleasePending, null);
        if (Execute(connection, null, """
            INSERT INTO claim_replacements(account_id,replacement_id,old_claim_id,old_job_id,candidate_job_id,phase,created_at,updated_at)
            SELECT $account,$id,claim_id,job_id,$candidate,'ReleasePending',$now,$now
            FROM claimed_jobs WHERE account_id=$account AND claim_id=$old AND job_id=$job AND active=1 AND origin='automatic' AND affiliate_url IS NOT NULL;
            """, ("$id", replacement.Id), ("$old", target.ClaimId), ("$job", target.Job.Id),
            ("$candidate", candidate.Id), ("$now", Stamp(now))) != 1)
            throw new InvalidOperationException("Replacement target is no longer an active automatic claim.");
        return replacement;
    }

    public ClaimReplacement AdvanceReplacement(ClaimReplacement replacement, ReplacementPhase next, DateTimeOffset now)
    {
        using var connection = Open();
        var terminal = next is ReplacementPhase.Succeeded or ReplacementPhase.Failed;
        if (Execute(connection, null, """
            UPDATE claim_replacements SET phase=$next,updated_at=$now,completed_at=$completed
            WHERE account_id=$account AND replacement_id=$id AND phase=$expected AND completed_at IS NULL;
            """, ("$next", next.ToString()), ("$now", Stamp(now)), ("$completed", Db(terminal ? Stamp(now) : null)),
            ("$id", replacement.Id), ("$expected", replacement.Phase.ToString())) != 1)
            throw new InvalidOperationException("Replacement phase changed before reconciliation.");
        return replacement with { Phase = next, AttemptId = null };
    }

    public string? ReplacementAttemptStatus(string attemptId)
    {
        using var connection = Open(true);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT status FROM claim_attempts WHERE account_id=$account AND attempt_id=$id;";
        command.Parameters.AddWithValue("$account", accountId);
        command.Parameters.AddWithValue("$id", attemptId);
        return command.ExecuteScalar() as string;
    }

    public bool ResolveReleaseNotApplied(string id, DateTimeOffset now)
    {
        using var connection = Open();
        return Execute(connection, null, """
            UPDATE claim_replacements SET phase='Failed',updated_at=$now,completed_at=$now
            WHERE account_id=$account AND replacement_id=$id AND phase='ReleasePending' AND completed_at IS NULL;
            """, ("$id", id), ("$now", Stamp(now))) == 1;
    }

    public HashSet<string> ReplaceableClaimIds()
    {
        using var connection = Open(true);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT claim_id FROM claimed_jobs WHERE account_id=$account AND active=1 AND origin='automatic' AND affiliate_url IS NOT NULL;";
        command.Parameters.AddWithValue("$account", accountId);
        using var rows = command.ExecuteReader();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        while (rows.Read()) ids.Add(rows.GetString(0));
        return ids;
    }
}
