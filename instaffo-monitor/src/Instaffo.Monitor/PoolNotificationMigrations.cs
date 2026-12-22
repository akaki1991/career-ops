using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Instaffo.Monitor;

internal static class PoolNotificationMigrations
{
    internal static void Apply(SqliteConnection connection, string databasePath)
    {
        using var marker = connection.CreateCommand();
        marker.CommandText = "SELECT value FROM runtime_state WHERE key='localized_pool_fingerprint_v1';";
        if (marker.ExecuteScalar() is not null) return;
        using var transaction = connection.BeginTransaction();
        var normalized = new Dictionary<string, string>(StringComparer.Ordinal);
        using (var read = connection.CreateCommand())
        {
            read.Transaction = transaction;
            read.CommandText = "SELECT id,details_json FROM jobs ORDER BY account_id='primary' DESC;";
            using var rows = read.ExecuteReader();
            while (rows.Read()) normalized.TryAdd(rows.GetString(0), Hash(rows.GetString(1)));
        }
        using var write = connection.CreateCommand();
        write.Transaction = transaction;
        write.CommandText = """
            UPDATE pool_notification_state SET fingerprint=$hash,
                revision=MAX(revision,COALESCE((SELECT MAX(revision) FROM outbox WHERE outbox.job_id=$job),revision))
            WHERE job_id=$job;
            """;
        write.Parameters.AddWithValue("$job", ""); write.Parameters.AddWithValue("$hash", "");
        foreach (var (job, hash) in normalized)
        {
            write.Parameters["$job"].Value = job; write.Parameters["$hash"].Value = hash;
            write.ExecuteNonQuery();
        }

        var superseded = 0;
        var alreadySent = 0;
        var backupPath = Path.GetFullPath(databasePath) + ".pre-accounts.db";
        if (File.Exists(backupPath))
        {
            using var backup = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = backupPath, Mode = SqliteOpenMode.ReadOnly }.ToString());
            backup.Open();
            using var prior = backup.CreateCommand();
            prior.CommandText = "SELECT COALESCE(MAX(id),0) FROM outbox;";
            var lastOriginal = Convert.ToInt64(prior.ExecuteScalar());
            var baseline = new Dictionary<string, string>(StringComparer.Ordinal);
            prior.CommandText = "SELECT id,details_json FROM jobs;";
            using (var rows = prior.ExecuteReader())
                while (rows.Read()) baseline.TryAdd(rows.GetString(0), Hash(rows.GetString(1)));
            var falseEvents = new List<long>();
            using (var events = connection.CreateCommand())
            {
                events.Transaction = transaction;
                events.CommandText = "SELECT id,job_id,details_json,status FROM outbox WHERE id>$last AND kind='Changed' AND status IN ('pending','sent');";
                events.Parameters.AddWithValue("$last", lastOriginal);
                using var rows = events.ExecuteReader();
                while (rows.Read())
                {
                    if (!baseline.TryGetValue(rows.GetString(1), out var before) || before != Hash(rows.GetString(2))) continue;
                    if (rows.GetString(3) == "pending") falseEvents.Add(rows.GetInt64(0)); else alreadySent++;
                }
            }
            using var cancel = connection.CreateCommand();
            cancel.Transaction = transaction;
            cancel.CommandText = "UPDATE outbox SET status='superseded',last_error_code='account_localization_only' WHERE id=$id AND status='pending';";
            cancel.Parameters.AddWithValue("$id", 0L);
            foreach (var id in falseEvents)
            {
                cancel.Parameters["$id"].Value = id;
                superseded += cancel.ExecuteNonQuery();
            }
        }
        using var state = connection.CreateCommand();
        state.Transaction = transaction;
        state.CommandText = """
            INSERT INTO runtime_state(key,value) VALUES('localized_pool_fingerprint_v1','true') ON CONFLICT(key) DO UPDATE SET value=excluded.value;
            INSERT INTO runtime_state(key,value) VALUES('localization_alerts_superseded',$superseded) ON CONFLICT(key) DO UPDATE SET value=excluded.value;
            INSERT INTO runtime_state(key,value) VALUES('localization_alerts_already_sent',$sent) ON CONFLICT(key) DO UPDATE SET value=excluded.value;
            """;
        state.Parameters.AddWithValue("$superseded", superseded.ToString(System.Globalization.CultureInfo.InvariantCulture));
        state.Parameters.AddWithValue("$sent", alreadySent.ToString(System.Globalization.CultureInfo.InvariantCulture));
        state.ExecuteNonQuery();
        transaction.Commit();
    }

    private static string Hash(string json) => JsonSerializer.Deserialize<Job>(json)!.NotificationForm().Fingerprint();
}
