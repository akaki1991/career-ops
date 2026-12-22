using Microsoft.Data.Sqlite;

namespace Instaffo.Monitor;

internal static class AccountMigrations
{
    internal static void Apply(SqliteConnection connection)
    {
        using var version = connection.CreateCommand();
        version.CommandText = "PRAGMA user_version;";
        if (Convert.ToInt32(version.ExecuteScalar()) >= 4) return;
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA foreign_keys=OFF;";
        command.ExecuteNonQuery();
        try
        {
            using var transaction = connection.BeginTransaction();
            command.Transaction = transaction;
            foreach (var table in new[] { "claimed_jobs", "claim_attempts", "claim_outbox", "claim_replacements", "rate_limit_events" })
            {
                command.CommandText = $"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name='account_id';";
                if (Convert.ToInt32(command.ExecuteScalar()) == 0)
                {
                    command.CommandText = $"ALTER TABLE {table} ADD COLUMN account_id TEXT NOT NULL DEFAULT 'primary';";
                    command.ExecuteNonQuery();
                }
            }
            command.CommandText = "SELECT COUNT(*) FROM pragma_table_info('jobs') WHERE name='account_id';";
            if (Convert.ToInt32(command.ExecuteScalar()) == 0)
            {
                command.CommandText = """
                    CREATE TABLE jobs_accounts (
                        account_id TEXT NOT NULL DEFAULT 'primary', id TEXT NOT NULL, details_json TEXT NOT NULL,
                        fingerprint TEXT NOT NULL, first_seen TEXT NOT NULL, last_seen TEXT NOT NULL, available INTEGER NOT NULL,
                        revision INTEGER NOT NULL, notification_status TEXT NOT NULL,last_notified_at TEXT,
                        PRIMARY KEY(account_id,id));
                    INSERT INTO jobs_accounts SELECT 'primary',* FROM jobs;
                    CREATE TABLE outbox_accounts (
                        id INTEGER PRIMARY KEY AUTOINCREMENT,account_id TEXT NOT NULL DEFAULT 'primary',job_id TEXT NOT NULL,
                        revision INTEGER NOT NULL,kind TEXT NOT NULL,details_json TEXT NOT NULL,created_at TEXT NOT NULL,
                        status TEXT NOT NULL DEFAULT 'pending',attempts INTEGER NOT NULL DEFAULT 0,next_attempt TEXT NOT NULL,
                        last_error_code TEXT,sent_at TEXT,discord_message_id TEXT,
                        FOREIGN KEY(account_id,job_id) REFERENCES jobs_accounts(account_id,id),UNIQUE(job_id,revision));
                    INSERT INTO outbox_accounts SELECT id,'primary',job_id,revision,kind,details_json,created_at,status,
                        attempts,next_attempt,last_error_code,sent_at,discord_message_id FROM outbox;
                    DROP TABLE outbox;
                    DROP TABLE jobs;
                    ALTER TABLE jobs_accounts RENAME TO jobs;
                    ALTER TABLE outbox_accounts RENAME TO outbox;
                    CREATE INDEX ix_outbox_due ON outbox(status,next_attempt);
                    """;
                command.ExecuteNonQuery();
            }
            command.CommandText = "SELECT COUNT(*) FROM pragma_table_info('sourcing_link_archive') WHERE name='account_id';";
            if (Convert.ToInt32(command.ExecuteScalar()) == 0)
            {
                command.CommandText = """
                    CREATE TABLE sourcing_accounts (
                        account_id TEXT NOT NULL DEFAULT 'primary',code TEXT NOT NULL,job_id TEXT,short_url TEXT NOT NULL,
                        long_url TEXT NOT NULL,created_at TEXT NOT NULL,details_json TEXT,first_observed_at TEXT NOT NULL,
                        PRIMARY KEY(account_id,code));
                    INSERT INTO sourcing_accounts SELECT 'primary',* FROM sourcing_link_archive;
                    DROP TABLE sourcing_link_archive;
                    ALTER TABLE sourcing_accounts RENAME TO sourcing_link_archive;
                    """;
                command.ExecuteNonQuery();
            }
            command.CommandText = """
                CREATE TABLE IF NOT EXISTS pool_notification_state (
                    job_id TEXT PRIMARY KEY,fingerprint TEXT NOT NULL,available INTEGER NOT NULL,revision INTEGER NOT NULL);
                INSERT OR IGNORE INTO pool_notification_state SELECT id,fingerprint,available,revision FROM jobs;
                CREATE INDEX IF NOT EXISTS ix_claim_account ON claimed_jobs(account_id,active,claimed_at);
                CREATE INDEX IF NOT EXISTS ix_attempt_account ON claim_attempts(account_id,status);
                PRAGMA user_version=4;
                """;
            command.ExecuteNonQuery();
            transaction.Commit();
        }
        finally
        {
            command.Transaction = null;
            command.CommandText = "PRAGMA foreign_keys=ON;";
            command.ExecuteNonQuery();
        }
    }
}
