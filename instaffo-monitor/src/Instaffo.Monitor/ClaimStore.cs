using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Instaffo.Monitor;

public sealed partial class ClaimStore(string databasePath, string accountId = "primary", string? accountName = null)
{
    private SqliteConnection Open(bool readOnly = false)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.GetFullPath(databasePath), DefaultTimeout = 10,
            Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWrite
        }.ToString());
        connection.Open();
        if (!readOnly) Execute(connection, null, "PRAGMA synchronous=FULL; PRAGMA foreign_keys=ON;");
        return connection;
    }

    public void ApplyAssignments(ClaimSnapshot snapshot, DateTimeOffset now)
    {
        ClaimPolicy.Validate(snapshot);
        using var connection = Open();
        using var tx = connection.BeginTransaction(deferred: false);
        Execute(connection, tx, "CREATE TEMP TABLE current_claims(id TEXT PRIMARY KEY);");
        foreach (var claim in snapshot.Claims)
        {
            var pending = AttemptForJob(connection, tx, claim.Job.Id);
            SaveClaim(connection, tx, claim, pending is null ? "manual" : "reconciled", now);
            if (pending is not null) Execute(connection, tx,
                "UPDATE claim_outbox SET status='superseded' WHERE event_key=$key AND status='pending';", ("$key", $"attention:{pending}"));
            Execute(connection, tx, "INSERT INTO current_claims(id) VALUES($id);", ("$id", claim.ClaimId));
            Execute(connection, tx, """
                UPDATE claim_attempts SET status='confirmed',claim_id=$claim,error_code=NULL
                WHERE account_id=$account AND job_id=$job AND status IN ('in_flight','uncertain');
                """, ("$claim", claim.ClaimId), ("$job", claim.Job.Id));
        }
        Execute(connection, tx, """
            UPDATE claimed_jobs SET active=0,inactive_since=$now
            WHERE account_id=$account AND active=1 AND claim_id NOT IN (SELECT id FROM current_claims);
            DROP TABLE current_claims;
            """, ("$now", Stamp(now)));
        State(connection, tx, "assignments_last_success", Stamp(now));
        State(connection, tx, "assignments_last_error", "");
        State(connection, tx, "assignment_count", snapshot.Claims.Count.ToString(CultureInfo.InvariantCulture));
        tx.Commit();
    }

    private void SaveClaim(SqliteConnection connection, SqliteTransaction tx, SourceClaim claim, string origin, DateTimeOffset now)
    {
        Execute(connection, tx, """
            INSERT INTO claimed_jobs(account_id,claim_id,job_id,details_json,title,company,location,work_arrangement,
                affiliate_url,claimed_at,first_observed_at,last_confirmed_at,active,origin)
            VALUES($account,$id,$job,$json,$title,$company,$location,$mode,$url,$date,$now,$now,1,$origin)
            ON CONFLICT(claim_id) DO UPDATE SET last_confirmed_at=excluded.last_confirmed_at,active=1,
                inactive_since=NULL,affiliate_url=COALESCE(claimed_jobs.affiliate_url,excluded.affiliate_url)
            WHERE claimed_jobs.account_id=excluded.account_id;
            """, ("$id", claim.ClaimId), ("$job", claim.Job.Id), ("$json", JsonSerializer.Serialize(claim.Job)),
            ("$title", claim.Job.Title), ("$company", claim.Job.Company), ("$location", Db(claim.Job.Location)),
            ("$mode", Db(claim.Job.WorkArrangement)), ("$url", Db(claim.AffiliateUrl)), ("$date", Stamp(claim.ClaimedAt)),
            ("$now", Stamp(now)), ("$origin", origin));
        // Queue from the immutable saved snapshot and original URL, never the live pool URL.
        using var read = connection.CreateCommand();
        read.Transaction = tx;
        read.CommandText = "SELECT details_json,affiliate_url,claimed_at,origin FROM claimed_jobs WHERE claim_id=$id AND account_id=$account;";
        read.Parameters.AddWithValue("$account", accountId);
        read.Parameters.AddWithValue("$id", claim.ClaimId);
        Job savedJob;
        string? url;
        DateTimeOffset date;
        string savedOrigin;
        using (var r = read.ExecuteReader())
        {
            r.Read(); savedJob = JsonSerializer.Deserialize<Job>(r.GetString(0))!;
            url = r.IsDBNull(1) ? null : r.GetString(1); date = Parse(r.GetString(2)); savedOrigin = r.GetString(3);
        }
        if (url is null) return;
        var inserted = Enqueue(connection, tx, $"claim:{claim.ClaimId}", NotificationKind.ClaimSaved, savedJob,
            new(claim.ClaimId, url, date, savedOrigin), now);
        if (inserted > 0) Execute(connection, tx,
            "UPDATE claimed_jobs SET notification_status='pending' WHERE claim_id=$id;", ("$id", claim.ClaimId));
    }

    public ClaimAttempt BeginAttempt(Job job, DateTimeOffset now, ClaimReplacement? replacement = null)
    {
        using var connection = Open();
        using var tx = connection.BeginTransaction(deferred: false);
        using var check = connection.CreateCommand();
        check.Transaction = tx;
        check.CommandText = "SELECT COUNT(*) FROM claim_attempts WHERE status IN ('in_flight','uncertain');";
        if (Convert.ToInt64(check.ExecuteScalar()) > 0) throw new InvalidOperationException("An unresolved claim attempt blocks new submissions.");
        var attempt = new ClaimAttempt(Guid.NewGuid().ToString("D"), job, now, "in_flight", null, accountId);
        Execute(connection, tx, """
            INSERT INTO claim_attempts(account_id,attempt_id,job_id,details_json,created_at,status)
            VALUES($account,$id,$job,$json,$now,'in_flight');
            """, ("$id", attempt.AttemptId), ("$job", job.Id), ("$json", JsonSerializer.Serialize(job)), ("$now", Stamp(now)));
        if (replacement is not null)
        {
            var restoring = replacement.Phase == ReplacementPhase.RestoreNeeded && job.Id == replacement.OldJobId;
            if (!restoring && (replacement.Phase != ReplacementPhase.Released || job.Id != replacement.CandidateJobId))
                throw new InvalidOperationException("Invalid replacement submission.");
            var column = restoring ? "restore_attempt_id" : "claim_attempt_id";
            var phase = restoring ? ReplacementPhase.RestorePending : ReplacementPhase.ClaimPending;
            if (Execute(connection, tx, $"""
                UPDATE claim_replacements SET {column}=$attempt,phase=$phase,updated_at=$now
                WHERE account_id=$account AND replacement_id=$id AND phase=$expected AND completed_at IS NULL AND {column} IS NULL;
                """, ("$attempt", attempt.AttemptId), ("$phase", phase.ToString()), ("$now", Stamp(now)),
                ("$id", replacement.Id), ("$expected", replacement.Phase.ToString())) != 1)
                throw new InvalidOperationException("Replacement phase changed before submission.");
        }
        tx.Commit();
        return attempt;
    }

    public void Confirm(ClaimAttempt attempt, SourceClaim claim, DateTimeOffset now)
    {
        ClaimPolicy.Validate(new([claim], true));
        if (claim.Job.Id != attempt.Job.Id) throw new SourceException("claim_job_mismatch");
        using var connection = Open();
        using var tx = connection.BeginTransaction(deferred: false);
        SaveClaim(connection, tx, claim, "automatic", now);
        Execute(connection, tx, "UPDATE claim_outbox SET status='superseded' WHERE event_key=$key AND status='pending';",
            ("$key", $"attention:{attempt.AttemptId}"));
        Execute(connection, tx, "UPDATE claim_attempts SET status='confirmed',claim_id=$claim,error_code=NULL WHERE attempt_id=$id AND account_id=$account;",
            ("$claim", claim.ClaimId), ("$id", attempt.AttemptId));
        tx.Commit();
    }

    public void Reject(ClaimAttempt attempt, string code)
    {
        using var connection = Open();
        Execute(connection, null, "UPDATE claim_attempts SET status='rejected',error_code=$code WHERE attempt_id=$id AND account_id=$account;",
            ("$id", attempt.AttemptId), ("$code", code));
    }

    public void Uncertain(ClaimAttempt attempt, string code, DateTimeOffset now)
    {
        using var connection = Open();
        using var tx = connection.BeginTransaction();
        Execute(connection, tx, """
            UPDATE claim_attempts SET status='uncertain',error_code=$code
            WHERE account_id=$account AND attempt_id=$id AND status IN ('in_flight','uncertain');
            """, ("$id", attempt.AttemptId), ("$code", code));
        var inserted = Enqueue(connection, tx, $"attention:{attempt.AttemptId}", NotificationKind.ClaimAttention,
            attempt.Job, new(attempt.AttemptId, null, null, "uncertain", code), now);
        if (inserted > 0) Execute(connection, tx, "UPDATE claim_outbox SET next_attempt=$after WHERE event_key=$key;",
            ("$after", Stamp(attempt.CreatedAt.AddMinutes(2))), ("$key", $"attention:{attempt.AttemptId}"));
        tx.Commit();
    }

    // This operation is deliberately only exposed through an explicit operator CLI command.
    public bool ResolveNotApplied(string attemptId)
    {
        using var connection = Open();
        using var tx = connection.BeginTransaction();
        var changed = Execute(connection, tx, """
            UPDATE claim_attempts SET status='resolved_not_applied',error_code='operator_confirmed_not_applied'
            WHERE account_id=$account AND attempt_id=$id AND status IN ('in_flight','uncertain');
            """, ("$id", attemptId)) == 1;
        if (changed) Execute(connection, tx, "UPDATE claim_outbox SET status='superseded' WHERE event_key=$key AND status='pending';",
            ("$key", $"attention:{attemptId}"));
        tx.Commit();
        return changed;
    }

    public IReadOnlyList<ClaimAttempt> Unresolved(bool allAccounts = false)
    {
        using var connection = Open(true);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT attempt_id,details_json,created_at,status,error_code,account_id FROM claim_attempts WHERE ($account='all' OR account_id=$account) AND status IN ('in_flight','uncertain') ORDER BY created_at;";
        command.Parameters.AddWithValue("$account", allAccounts ? "all" : accountId);
        using var r = command.ExecuteReader();
        var rows = new List<ClaimAttempt>();
        while (r.Read()) rows.Add(new(r.GetString(0), JsonSerializer.Deserialize<Job>(r.GetString(1))!, Parse(r.GetString(2)), r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4), r.GetString(5)));
        return rows;
    }

    public HashSet<string> EverClaimed()
    {
        using var connection = Open(true);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT DISTINCT job_id FROM claimed_jobs;";
        using var r = command.ExecuteReader();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        while (r.Read()) ids.Add(r.GetString(0));
        return ids;
    }

    public ClaimHistoryPage History(string status = "all", string? search = null, int page = 1, int pageSize = 25, bool allAccounts = false)
    {
        if (status is not ("all" or "active" or "inactive")) status = "all";
        pageSize = Math.Clamp(pageSize, 1, 100);
        using var connection = Open(true);
        using var counts = connection.CreateCommand();
        counts.CommandText = "SELECT COUNT(*),COALESCE(SUM(active),0) FROM claimed_jobs WHERE $account='all' OR account_id=$account;";
        counts.Parameters.AddWithValue("$account", allAccounts ? "all" : accountId);
        int all, active;
        using (var r = counts.ExecuteReader()) { r.Read(); all = r.GetInt32(0); active = r.GetInt32(1); }
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT claim_id,details_json,affiliate_url,claimed_at,first_observed_at,last_confirmed_at,
                active,inactive_since,origin,notification_status,account_id FROM claimed_jobs
            WHERE ($account='all' OR account_id=$account) AND ($status='all' OR active=$active) ORDER BY claimed_at DESC,claim_id;
            """;
        command.Parameters.AddWithValue("$status", status);
        command.Parameters.AddWithValue("$account", allAccounts ? "all" : accountId);
        command.Parameters.AddWithValue("$active", status == "active" ? 1 : 0);
        using var reader = command.ExecuteReader();
        var rows = new List<ClaimedJob>();
        var query = search?.Trim() ?? "";
        if (query.Length > 256) query = query[..256];
        while (reader.Read())
        {
            var job = JsonSerializer.Deserialize<Job>(reader.GetString(1))!;
            if (query.Length > 0 && !job.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
                && !job.Company.Contains(query, StringComparison.OrdinalIgnoreCase)) continue;
            rows.Add(new(reader.GetString(0), job, reader.IsDBNull(2) ? null : reader.GetString(2), Parse(reader.GetString(3)),
                Parse(reader.GetString(4)), Parse(reader.GetString(5)), reader.GetBoolean(6), reader.IsDBNull(7) ? null : Parse(reader.GetString(7)),
                reader.GetString(8), reader.GetString(9), reader.GetString(10)));
        }
        page = Math.Clamp(page, 1, Math.Max(1, (rows.Count + pageSize - 1) / pageSize));
        return new(rows.Skip((page - 1) * pageSize).Take(pageSize).ToArray(), rows.Count, page, pageSize, all, active, all - active);
    }

    public ClaimSyncState SyncState()
    {
        using var connection = Open(true);
        var last = GetState(connection, "assignments_last_success");
        var error = GetState(connection, "assignments_last_error");
        var count = GetState(connection, "assignment_count");
        using var pending = connection.CreateCommand();
        pending.CommandText = "SELECT COUNT(*) FROM claimed_jobs WHERE affiliate_url IS NULL AND account_id=$account;";
        pending.Parameters.AddWithValue("$account", accountId);
        var pendingLinks = Convert.ToInt32(pending.ExecuteScalar());
        return new(last is null ? null : Parse(last), string.IsNullOrEmpty(error) ? null : error,
            int.TryParse(count, out var value) ? value : null, Unresolved(), pendingLinks, RecoveryCandidates().Count);
    }

    public void SyncFailed(string code)
    {
        using var connection = Open();
        State(connection, null, "assignments_last_error", code);
    }

    public void SaveArchive(LinkSnapshot snapshot, DateTimeOffset now)
    {
        if (!snapshot.Complete) throw new SourceException(snapshot.Reason ?? "incomplete_link_archive");
        if (snapshot.Links.Any(l => !ClaimPolicy.ValidAffiliateUrl(l.ShortUrl) || !ClaimPolicy.ValidAffiliateUrl(l.LongUrl))
            || snapshot.Links.Select(l => l.Code).Distinct(StringComparer.Ordinal).Count() != snapshot.Links.Count)
            throw new SourceException("invalid_link_archive");
        using var connection = Open();
        using var tx = connection.BeginTransaction();
        foreach (var link in snapshot.Links) Execute(connection, tx, """
            INSERT INTO sourcing_link_archive(account_id,code,job_id,short_url,long_url,created_at,details_json,first_observed_at)
            VALUES($account,$code,$job,$short,$long,$created,$json,$now) ON CONFLICT(account_id,code) DO NOTHING;
            """, ("$code", link.Code), ("$job", Db(link.JobId)), ("$short", link.ShortUrl), ("$long", link.LongUrl),
            ("$created", Stamp(link.CreatedAt)), ("$json", link.Job is null ? DBNull.Value : JsonSerializer.Serialize(link.Job)), ("$now", Stamp(now)));
        State(connection, tx, "archive_last_success", Stamp(now));
        tx.Commit();
    }

    public DateTimeOffset? LastArchiveSync()
    {
        using var connection = Open(true);
        var value = GetState(connection, "archive_last_success");
        return value is null ? null : Parse(value);
    }

    public IReadOnlyList<SourcingLink> RecoveryCandidates()
    {
        using var connection = Open(true);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT code,job_id,short_url,long_url,created_at,details_json FROM sourcing_link_archive a
            WHERE a.account_id=$account AND NOT EXISTS(SELECT 1 FROM claimed_jobs c WHERE c.affiliate_url=a.short_url OR c.affiliate_url=a.long_url)
            ORDER BY created_at DESC;
            """;
        command.Parameters.AddWithValue("$account", accountId);
        using var r = command.ExecuteReader();
        var rows = new List<SourcingLink>();
        while (r.Read()) rows.Add(new(r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1), r.GetString(2), r.GetString(3),
            Parse(r.GetString(4)), r.IsDBNull(5) ? null : JsonSerializer.Deserialize<Job>(r.GetString(5))));
        return rows;
    }

    public IReadOnlyList<PendingNotification> Due(DateTimeOffset now, int limit)
    {
        using var connection = Open(true);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id,job_id,kind,details_json,notice_json,attempts,next_attempt FROM claim_outbox
            WHERE account_id=$account AND status='pending' AND next_attempt <= $now ORDER BY id LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$now", Stamp(now)); command.Parameters.AddWithValue("$limit", limit);
        command.Parameters.AddWithValue("$account", accountId);
        using var r = command.ExecuteReader();
        var rows = new List<PendingNotification>();
        while (r.Read()) rows.Add(new(r.GetInt64(0), r.GetString(1), 1, Enum.Parse<NotificationKind>(r.GetString(2)),
            JsonSerializer.Deserialize<Job>(r.GetString(3))!, r.GetInt32(5), Parse(r.GetString(6)), "claim",
            JsonSerializer.Deserialize<ClaimNotice>(r.GetString(4))! with { AccountId = accountId, AccountName = accountName }, accountId));
        return rows;
    }

    public void MarkSent(PendingNotification item, string? messageId, DateTimeOffset now)
    {
        using var connection = Open();
        using var tx = connection.BeginTransaction();
        Execute(connection, tx, """
            UPDATE claim_outbox SET status='sent',attempts=attempts+1,sent_at=$now,discord_message_id=$message,last_error_code=NULL
            WHERE account_id=$account AND id=$id AND status='pending';
            """, ("$id", item.Id), ("$now", Stamp(now)), ("$message", Db(messageId)));
        if (item.Kind == NotificationKind.ClaimSaved) Execute(connection, tx,
            "UPDATE claimed_jobs SET notification_status='sent' WHERE claim_id=$id AND account_id=$account;", ("$id", item.Claim!.ClaimId));
        tx.Commit();
    }

    public void Retry(PendingNotification item, DateTimeOffset next, string code)
    {
        using var connection = Open();
        Execute(connection, null, "UPDATE claim_outbox SET attempts=attempts+1,next_attempt=$next,last_error_code=$code WHERE id=$id AND account_id=$account AND status='pending';",
            ("$id", item.Id), ("$next", Stamp(next)), ("$code", code));
    }

    private int Enqueue(SqliteConnection c, SqliteTransaction tx, string key, NotificationKind kind, Job job, ClaimNotice notice, DateTimeOffset now) =>
        Execute(c, tx, """
            INSERT OR IGNORE INTO claim_outbox(account_id,event_key,job_id,kind,details_json,notice_json,created_at,next_attempt)
            VALUES($account,$key,$job,$kind,$json,$notice,$now,$now);
            """, ("$key", key), ("$job", job.Id), ("$kind", kind.ToString()), ("$json", JsonSerializer.Serialize(job)),
            ("$notice", JsonSerializer.Serialize(notice with { AccountId = accountId, AccountName = accountName })), ("$now", Stamp(now)));

    private string? AttemptForJob(SqliteConnection c, SqliteTransaction tx, string jobId)
    {
        using var command = c.CreateCommand(); command.Transaction = tx;
        command.CommandText = "SELECT attempt_id FROM claim_attempts WHERE account_id=$account AND job_id=$job AND status IN ('in_flight','uncertain') LIMIT 1;";
        command.Parameters.AddWithValue("$account", accountId);
        command.Parameters.AddWithValue("$job", jobId); return command.ExecuteScalar() as string;
    }
    private string? GetState(SqliteConnection c, string key)
    {
        using var command = c.CreateCommand(); command.CommandText = "SELECT value FROM runtime_state WHERE key=$key;";
        command.Parameters.AddWithValue("$key", StateKey(key)); return command.ExecuteScalar() as string;
    }
    private string StateKey(string key) => accountId == "primary" ? key : accountId + ":" + key;
    private void State(SqliteConnection c, SqliteTransaction? tx, string key, string value) => Execute(c, tx,
        "INSERT INTO runtime_state(key,value) VALUES($key,$value) ON CONFLICT(key) DO UPDATE SET value=excluded.value;", ("$key", StateKey(key)), ("$value", value));
    private int Execute(SqliteConnection c, SqliteTransaction? tx, string sql, params (string Key, object Value)[] parameters)
    {
        using var command = c.CreateCommand(); command.Transaction = tx; command.CommandText = sql;
        if (sql.Contains("$account", StringComparison.Ordinal)) command.Parameters.AddWithValue("$account", accountId);
        foreach (var (key, value) in parameters) command.Parameters.AddWithValue(key, value);
        return command.ExecuteNonQuery();
    }
    private static object Db(string? value) => (object?)value ?? DBNull.Value;
    private static string Stamp(DateTimeOffset value) => value.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
    private static DateTimeOffset Parse(string value) => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture);
}

public sealed class CombinedNotificationStore(JobStore pool, ClaimStore claims) : INotificationStore
{
    public IReadOnlyList<PendingNotification> Due(DateTimeOffset now, int limit = 25) =>
        claims.Due(now, limit).Concat(pool.Due(now, limit)).Take(limit).ToArray();
    public void MarkSent(PendingNotification item, string? messageId, DateTimeOffset now)
    { if (item.Queue == "claim") claims.MarkSent(item, messageId, now); else pool.MarkSent(item, messageId, now); }
    public void Retry(PendingNotification item, DateTimeOffset next, string code)
    { if (item.Queue == "claim") claims.Retry(item, next, code); else pool.Retry(item, next, code); }
    public DateTimeOffset DeliveryNotBefore() => pool.DeliveryNotBefore();
    public void DelayDeliveryUntil(DateTimeOffset next) => pool.DelayDeliveryUntil(next);
}
