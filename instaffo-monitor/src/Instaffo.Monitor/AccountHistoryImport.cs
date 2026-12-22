using Microsoft.Data.Sqlite;

namespace Instaffo.Monitor;

internal static class AccountHistoryImport
{
    internal static void Apply(string databasePath, AccountSettings account)
    {
        if (string.IsNullOrWhiteSpace(account.HistoryDatabasePath)) return;
        var sourcePath = Path.GetFullPath(account.HistoryDatabasePath);
        if (sourcePath.Equals(Path.GetFullPath(databasePath), StringComparison.OrdinalIgnoreCase))
            throw new SourceException("history_source_must_be_a_different_database");
        using var source = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = sourcePath, Mode = SqliteOpenMode.ReadOnly }.ToString());
        source.Open();
        using (var schema = source.CreateCommand())
        {
            schema.CommandText = "SELECT COUNT(*) FROM pragma_table_info('claimed_jobs') WHERE name='account_id';";
            if (Convert.ToInt32(schema.ExecuteScalar()) > 0)
            {
                schema.CommandText = "SELECT COUNT(DISTINCT account_id) FROM claimed_jobs;";
                if (Convert.ToInt32(schema.ExecuteScalar()) > 1)
                    throw new SourceException("history_source_must_contain_one_account");
            }
        }
        using var target = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = Path.GetFullPath(databasePath), Mode = SqliteOpenMode.ReadWrite, ForeignKeys = true }.ToString());
        target.Open();
        using var transaction = target.BeginTransaction();
        Copy("claimed_jobs", "claim_id,job_id,details_json,title,company,location,work_arrangement,affiliate_url,claimed_at,first_observed_at,last_confirmed_at,active,inactive_since,origin,notification_status");
        Copy("claim_attempts", "attempt_id,job_id,details_json,created_at,status,claim_id,error_code");
        Copy("claim_outbox", "event_key,job_id,kind,details_json,notice_json,created_at,status,attempts,next_attempt,last_error_code,sent_at,discord_message_id");
        Copy("sourcing_link_archive", "code,job_id,short_url,long_url,created_at,details_json,first_observed_at");
        Copy("claim_replacements", "replacement_id,old_claim_id,old_job_id,candidate_job_id,phase,claim_attempt_id,restore_attempt_id,created_at,updated_at,completed_at");
        transaction.Commit();

        void Copy(string table, string columns)
        {
            using var read = source.CreateCommand();
            read.CommandText = $"SELECT {columns} FROM {table};";
            using var rows = read.ExecuteReader();
            using var write = target.CreateCommand();
            write.Transaction = transaction;
            var names = columns.Split(',');
            write.CommandText = $"INSERT OR IGNORE INTO {table}(account_id,{columns}) VALUES($account,{string.Join(',', names.Select((_, i) => "$p" + i))});";
            write.Parameters.AddWithValue("$account", account.Id);
            for (var i = 0; i < names.Length; i++) write.Parameters.Add(new SqliteParameter("$p" + i, DBNull.Value));
            while (rows.Read())
            {
                if (table == "claimed_jobs")
                {
                    using var ownership = target.CreateCommand();
                    ownership.Transaction = transaction;
                    ownership.CommandText = "SELECT account_id FROM claimed_jobs WHERE claim_id=$id;";
                    ownership.Parameters.AddWithValue("$id", rows.GetString(0));
                    if (ownership.ExecuteScalar() is string owner && owner != account.Id)
                        throw new SourceException("historical_claim_belongs_to_another_account");
                }
                for (var i = 0; i < names.Length; i++) write.Parameters["$p" + i].Value = rows.GetValue(i);
                write.ExecuteNonQuery();
            }
        }
    }
}
