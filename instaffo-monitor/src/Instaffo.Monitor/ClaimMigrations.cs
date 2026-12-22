using Microsoft.Data.Sqlite;

namespace Instaffo.Monitor;

internal static class ClaimMigrations
{
    public static void Apply(SqliteConnection connection)
    {
        using var version = connection.CreateCommand();
        version.CommandText = "PRAGMA user_version;";
        var current = Convert.ToInt32(version.ExecuteScalar());
        if (current > 4) throw new InvalidOperationException("Database schema is newer than this application.");
        if (current >= 3) return;
        using var tx = connection.BeginTransaction(deferred: false);
        using var command = connection.CreateCommand();
        command.Transaction = tx;
        if (current < 2)
        {
            command.CommandText = """
            CREATE TABLE claimed_jobs (
                claim_id TEXT PRIMARY KEY, job_id TEXT NOT NULL, details_json TEXT NOT NULL,
                title TEXT NOT NULL, company TEXT NOT NULL, location TEXT, work_arrangement TEXT,
                affiliate_url TEXT, claimed_at TEXT NOT NULL, first_observed_at TEXT NOT NULL,
                last_confirmed_at TEXT NOT NULL, active INTEGER NOT NULL CHECK(active IN (0,1)),
                inactive_since TEXT, origin TEXT NOT NULL, notification_status TEXT NOT NULL DEFAULT 'pending_link'
            );
            CREATE INDEX ix_claimed_job_id ON claimed_jobs(job_id);
            CREATE INDEX ix_claimed_active_date ON claimed_jobs(active,claimed_at);
            CREATE TABLE claim_attempts (
                attempt_id TEXT PRIMARY KEY, job_id TEXT NOT NULL, details_json TEXT NOT NULL,
                created_at TEXT NOT NULL, status TEXT NOT NULL, claim_id TEXT, error_code TEXT
            );
            CREATE INDEX ix_claim_attempt_status ON claim_attempts(status);
            CREATE TABLE claim_outbox (
                id INTEGER PRIMARY KEY AUTOINCREMENT, event_key TEXT NOT NULL UNIQUE,
                job_id TEXT NOT NULL, kind TEXT NOT NULL, details_json TEXT NOT NULL, notice_json TEXT NOT NULL,
                created_at TEXT NOT NULL, status TEXT NOT NULL DEFAULT 'pending', attempts INTEGER NOT NULL DEFAULT 0,
                next_attempt TEXT NOT NULL, last_error_code TEXT, sent_at TEXT, discord_message_id TEXT
            );
            CREATE INDEX ix_claim_outbox_due ON claim_outbox(status,next_attempt);
            CREATE TABLE sourcing_link_archive (
                code TEXT PRIMARY KEY, job_id TEXT, short_url TEXT NOT NULL, long_url TEXT NOT NULL,
                created_at TEXT NOT NULL, details_json TEXT, first_observed_at TEXT NOT NULL
            );
            """;
            command.ExecuteNonQuery();
        }
        command.CommandText = """
            CREATE TABLE claim_replacements (
                replacement_id TEXT PRIMARY KEY, old_claim_id TEXT NOT NULL REFERENCES claimed_jobs(claim_id),
                old_job_id TEXT NOT NULL, candidate_job_id TEXT NOT NULL, phase TEXT NOT NULL,
                claim_attempt_id TEXT REFERENCES claim_attempts(attempt_id),
                restore_attempt_id TEXT REFERENCES claim_attempts(attempt_id),
                created_at TEXT NOT NULL, updated_at TEXT NOT NULL, completed_at TEXT
            );
            CREATE UNIQUE INDEX ix_one_pending_replacement ON claim_replacements((1)) WHERE completed_at IS NULL;
            CREATE INDEX ix_replacement_pair ON claim_replacements(old_job_id,candidate_job_id,completed_at);
            PRAGMA user_version=3;
            """;
        command.ExecuteNonQuery();
        tx.Commit();
    }
}
