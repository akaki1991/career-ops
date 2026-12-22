using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Instaffo.Monitor;

public sealed class JobStore(string databasePath, string accountId = "primary") : INotificationStore
{
    private SqliteConnection Open(int timeoutSeconds = 10)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.GetFullPath(databasePath), Mode = SqliteOpenMode.ReadWriteCreate,
            DefaultTimeout = timeoutSeconds
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA foreign_keys=ON; PRAGMA busy_timeout={timeoutSeconds * 1000}; PRAGMA synchronous=FULL;";
        command.ExecuteNonQuery();
        return connection;
    }

    public void Initialize()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(databasePath))!);
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS jobs (
                id TEXT PRIMARY KEY, details_json TEXT NOT NULL, fingerprint TEXT NOT NULL,
                first_seen TEXT NOT NULL, last_seen TEXT NOT NULL, available INTEGER NOT NULL,
                revision INTEGER NOT NULL, notification_status TEXT NOT NULL,
                last_notified_at TEXT NULL
            );
            CREATE TABLE IF NOT EXISTS outbox (
                id INTEGER PRIMARY KEY AUTOINCREMENT, job_id TEXT NOT NULL REFERENCES jobs(id),
                revision INTEGER NOT NULL, kind TEXT NOT NULL, details_json TEXT NOT NULL,
                created_at TEXT NOT NULL, status TEXT NOT NULL DEFAULT 'pending',
                attempts INTEGER NOT NULL DEFAULT 0, next_attempt TEXT NOT NULL,
                last_error_code TEXT NULL, sent_at TEXT NULL, discord_message_id TEXT NULL,
                UNIQUE(job_id, revision)
            );
            CREATE INDEX IF NOT EXISTS ix_outbox_due ON outbox(status, next_attempt);
            CREATE TABLE IF NOT EXISTS runtime_state (key TEXT PRIMARY KEY, value TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS rate_limit_events (
                id INTEGER PRIMARY KEY, observed_at_utc TEXT NOT NULL,
                service TEXT NOT NULL, operation TEXT NOT NULL,
                http_status INTEGER NOT NULL CHECK(http_status = 429),
                response_headers_json TEXT NOT NULL, body_retry_after_seconds REAL NULL,
                discord_global INTEGER NULL, retry_delay_seconds REAL NOT NULL,
                used_fallback INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_rate_limit_events_service_time ON rate_limit_events(service, observed_at_utc);
            """;
        command.ExecuteNonQuery();
        using (var version = connection.CreateCommand())
        {
            version.CommandText = "PRAGMA user_version;";
            var current = Convert.ToInt32(version.ExecuteScalar());
            var backup = Path.GetFullPath(databasePath) + ".pre-accounts.db";
            if (current is > 0 and < 4 && !File.Exists(backup))
            {
                using var destination = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = backup }.ToString());
                destination.Open();
                connection.BackupDatabase(destination);
            }
        }
        ClaimMigrations.Apply(connection);
        AccountMigrations.Apply(connection);
        PoolNotificationMigrations.Apply(connection, databasePath);
    }

    internal void SaveRateLimit(RateLimitEvent observation, string? observedAccountId = null)
    {
        using var connection = Open(timeoutSeconds: 1);
        Execute(connection, null, """
            INSERT INTO rate_limit_events(account_id,observed_at_utc, service, operation, http_status, response_headers_json,
                body_retry_after_seconds, discord_global, retry_delay_seconds, used_fallback)
            VALUES($account,$observed_at, $service, $operation, 429, $headers, $body_retry, $global, $delay, $fallback);
            """, ("$account", observedAccountId ?? accountId), ("$observed_at", Stamp(observation.ObservedAt)), ("$service", observation.Service),
            ("$operation", observation.Operation), ("$headers", JsonSerializer.Serialize(observation.ResponseHeaders)),
            ("$body_retry", (object?)observation.BodyRetryAfterSeconds ?? DBNull.Value),
            ("$global", (object?)observation.DiscordGlobal ?? DBNull.Value),
            ("$delay", observation.RetryDelay.TotalSeconds), ("$fallback", observation.UsedFallback));
    }

    public int Apply(Snapshot snapshot, DateTimeOffset now)
    {
        // Only a complete unfiltered pool can establish availability and the initial baseline.
        if (!snapshot.Complete || snapshot.RemoteOnly || snapshot.ClaimCandidatesOnly) return 0;
        var jobs = snapshot.Jobs.Select(j => j.Normalize()).ToArray();
        if (jobs.Any(j => string.IsNullOrWhiteSpace(j.Id) || string.IsNullOrWhiteSpace(j.Title)
            || string.IsNullOrWhiteSpace(j.Company) || !Uri.TryCreate(j.Url, UriKind.Absolute, out var url)
            || url.Scheme != "https" || (url.Host != "jobs.instaffo.com" && url.Host != "app.instaffo.com")))
            throw new InvalidOperationException("Snapshot contains an invalid job.");
        if (jobs.Select(j => j.Id).Distinct(StringComparer.Ordinal).Count() != jobs.Length)
            throw new InvalidOperationException("Snapshot contains duplicate job IDs.");

        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        Execute(connection, transaction, "CREATE TEMP TABLE seen (id TEXT PRIMARY KEY);");
        var notifications = 0;
        foreach (var job in jobs)
        {
            // SELECT occurs before INSERT. Existing identities keep their original first_seen.
            var previous = Find(connection, transaction, job.Id);
            var notificationJob = job.NotificationForm();
            var global = NotificationState(connection, transaction, notificationJob, now);
            var kind = JobClassifier.Classify(global, notificationJob);
            var sourceChanged = previous is not null && previous.Fingerprint != job.Fingerprint();
            if (global is { Available: true } && !sourceChanged) kind = null;
            var revision = (global?.Revision ?? 0) + (kind.HasValue ? 1 : 0);
            var json = JsonSerializer.Serialize(job);
            if (previous is null)
                Execute(connection, transaction, """
                    INSERT INTO jobs(account_id,id, details_json, fingerprint, first_seen, last_seen, available, revision, notification_status)
                    VALUES($account,$id, $json, $hash, $now, $now, 1, $revision, $status);
                    """, ("$account", accountId), ("$status", kind.HasValue ? "pending" : "shared"),
                    ("$id", job.Id), ("$json", json), ("$hash", job.Fingerprint()),
                    ("$now", Stamp(now)), ("$revision", revision));
            else
                Execute(connection, transaction, """
                    UPDATE jobs SET details_json=$json, fingerprint=$hash, last_seen=$now, available=1,
                        revision=$revision, notification_status=CASE WHEN $changed=1 THEN 'pending' ELSE notification_status END
                    WHERE id=$id AND account_id=$account;
                    """, ("$account", accountId), ("$id", job.Id), ("$json", json), ("$hash", job.Fingerprint()),
                    ("$now", Stamp(now)), ("$revision", revision), ("$changed", kind.HasValue ? 1 : 0));
            Execute(connection, transaction, "INSERT INTO seen(id) VALUES($id);", ("$id", job.Id));
            Execute(connection, transaction, """
                INSERT INTO pool_notification_state(job_id,fingerprint,available,revision) VALUES($id,$hash,1,$revision)
                ON CONFLICT(job_id) DO UPDATE SET fingerprint=CASE WHEN $accept_hash=1 THEN excluded.fingerprint
                    ELSE pool_notification_state.fingerprint END,available=1,revision=excluded.revision;
                """, ("$id", job.Id), ("$hash", notificationJob.Fingerprint()), ("$revision", revision),
                ("$accept_hash", kind.HasValue || global is null || global.Fingerprint == notificationJob.Fingerprint() ? 1 : 0));
            if (!kind.HasValue) continue;
            Execute(connection, transaction, """
                INSERT INTO outbox(account_id,job_id, revision, kind, details_json, created_at, next_attempt)
                VALUES($account,$id, $revision, $kind, $json, $now, $now);
                """, ("$account", accountId), ("$id", job.Id), ("$revision", revision), ("$kind", kind.Value.ToString()),
                ("$json", json), ("$now", Stamp(now)));
            notifications++;
        }
        Execute(connection, transaction, "UPDATE jobs SET available=0 WHERE account_id=$account AND id NOT IN (SELECT id FROM seen);", ("$account", accountId));
        Execute(connection, transaction, "UPDATE pool_notification_state SET available=0 WHERE NOT EXISTS(SELECT 1 FROM jobs WHERE jobs.id=job_id AND jobs.available=1);");
        Execute(connection, transaction, "DROP TABLE seen;");
        Execute(connection, transaction, """
            INSERT OR IGNORE INTO runtime_state(key,value) VALUES('new_remote_claim_baseline',$now);
            """, ("$now", Stamp(now)));
        transaction.Commit();
        return notifications;
    }

    public DateTimeOffset? ClaimBaseline()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM runtime_state WHERE key='new_remote_claim_baseline';";
        return command.ExecuteScalar() is string value ? Parse(value) : null;
    }

    public StoredJob? Find(string id)
    {
        using var connection = Open();
        return Find(connection, null, id);
    }

    public IReadOnlyList<PoolExportVacancy> ReadExportSnapshot()
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.GetFullPath(databasePath), Mode = SqliteOpenMode.ReadOnly, DefaultTimeout = 10
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT details_json, first_seen, last_seen FROM jobs
            WHERE available = 1 AND account_id=$account ORDER BY first_seen, id;
            """;
        command.Parameters.AddWithValue("$account", accountId);
        using var reader = command.ExecuteReader();
        var vacancies = new List<PoolExportVacancy>();
        while (reader.Read())
            vacancies.Add(new(JsonSerializer.Deserialize<Job>(reader.GetString(0))!,
                Parse(reader.GetString(1)), Parse(reader.GetString(2))));
        return vacancies;
    }

    private StoredJob? Find(SqliteConnection connection, SqliteTransaction? transaction, string id)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT details_json,fingerprint,first_seen,last_seen,available,revision,notification_status FROM jobs WHERE id=$id AND account_id=$account;";
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$account", accountId);
        using var reader = command.ExecuteReader();
        return !reader.Read() ? null : new StoredJob(JsonSerializer.Deserialize<Job>(reader.GetString(0))!,
            reader.GetString(1), Parse(reader.GetString(2)), Parse(reader.GetString(3)), reader.GetBoolean(4),
            reader.GetInt64(5), reader.GetString(6));
    }

    public IReadOnlyList<PendingNotification> Due(DateTimeOffset now, int limit = 25)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT o.id,o.job_id,o.revision,o.kind,o.details_json,o.attempts,o.next_attempt FROM outbox o
            WHERE o.account_id=$account AND o.status='pending' AND o.next_attempt <= $now
              AND NOT EXISTS (SELECT 1 FROM outbox older WHERE older.job_id=o.job_id AND older.id<o.id AND older.status='pending')
            ORDER BY o.id LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$now", Stamp(now));
        command.Parameters.AddWithValue("$account", accountId);
        command.Parameters.AddWithValue("$limit", limit);
        using var reader = command.ExecuteReader();
        var result = new List<PendingNotification>();
        while (reader.Read()) result.Add(new(reader.GetInt64(0), reader.GetString(1), reader.GetInt64(2),
            Enum.Parse<NotificationKind>(reader.GetString(3)), JsonSerializer.Deserialize<Job>(reader.GetString(4))!,
            reader.GetInt32(5), Parse(reader.GetString(6)), AccountId: accountId));
        return result;
    }

    public void MarkSent(PendingNotification item, string? messageId, DateTimeOffset now)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        Execute(connection, transaction, """
            UPDATE outbox SET status='sent',sent_at=$now,discord_message_id=$message,attempts=attempts+1,last_error_code=NULL
            WHERE id=$id AND account_id=$account AND status='pending';
            """, ("$account", accountId), ("$now", Stamp(now)), ("$message", (object?)messageId ?? DBNull.Value), ("$id", item.Id));
        Execute(connection, transaction, """
            UPDATE jobs SET notification_status='sent',last_notified_at=$now WHERE id=$job AND account_id=$account AND revision=$revision;
            """, ("$account", accountId), ("$now", Stamp(now)), ("$job", item.JobId), ("$revision", item.Revision));
        transaction.Commit();
    }

    public void Retry(PendingNotification item, DateTimeOffset next, string code)
    {
        using var connection = Open();
        Execute(connection, null, """
            UPDATE outbox SET attempts=attempts+1,next_attempt=$next,last_error_code=$code WHERE id=$id AND account_id=$account AND status='pending';
            """, ("$account", accountId), ("$next", Stamp(next)), ("$code", code), ("$id", item.Id));
    }

    public DateTimeOffset DeliveryNotBefore()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM runtime_state WHERE key='discord_not_before';";
        return command.ExecuteScalar() is string value ? Parse(value) : DateTimeOffset.MinValue;
    }

    public void DelayDeliveryUntil(DateTimeOffset next)
    {
        using var connection = Open();
        Execute(connection, null, """
            INSERT INTO runtime_state(key,value) VALUES('discord_not_before',$next)
            ON CONFLICT(key) DO UPDATE SET value=MAX(value,excluded.value);
            """, ("$next", Stamp(next)));
    }

    private static StoredJob? NotificationState(SqliteConnection connection, SqliteTransaction transaction, Job job, DateTimeOffset now)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT fingerprint,available,revision FROM pool_notification_state WHERE job_id=$id;";
        command.Parameters.AddWithValue("$id", job.Id);
        using var row = command.ExecuteReader();
        return row.Read() ? new(job, row.GetString(0), now, now, row.GetBoolean(1), row.GetInt64(2), "") : null;
    }

    private static void Execute(SqliteConnection connection, SqliteTransaction? transaction, string sql,
        params (string Key, object Value)[] parameters)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (key, value) in parameters) command.Parameters.AddWithValue(key, value);
        command.ExecuteNonQuery();
    }
    private static string Stamp(DateTimeOffset value) => value.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
    private static DateTimeOffset Parse(string value) => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture);
}
