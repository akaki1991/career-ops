using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Instaffo.Monitor;

public sealed record PoolExportVacancy(Job Job, DateTimeOffset FirstSeen, DateTimeOffset LastSeen);
public sealed record PoolExportRow(PoolExportVacancy Vacancy, int Attempts, string? Description = null, string? DetailStatus = null);
public sealed record PoolExport(Guid Id, DateTimeOffset StartedAt, string Status, DateTimeOffset NextRequestAt,
    int Total, int Processed, int FullDescriptions)
{
    public bool Active => Status == "running";
    public string FileName => $"instaffo-pool-{StartedAt:yyyy-MM-dd-HHmm}-{Id.ToString("N")[..8]}.xlsx";
}

public sealed class PoolExportStore(Settings settings)
{
    private const string Summary = """
        SELECT e.id,e.started_at,e.status,e.next_request_at,
               COUNT(v.job_id),COUNT(v.detail_status),
               COUNT(CASE WHEN v.detail_status='Full description' THEN 1 END)
        FROM exports e LEFT JOIN export_vacancies v ON v.export_id=e.id
        """;

    private readonly string connectionString = new SqliteConnectionStringBuilder
    {
        DataSource = Path.GetFullPath(settings.DatabasePath + (settings.AccountId == "primary" ? ".exports.db" : $".exports-{settings.AccountId}.db")),
        DefaultTimeout = 5, ForeignKeys = true
    }.ToString();

    private SqliteConnection Open()
    {
        var db = new SqliteConnection(connectionString);
        try
        {
            db.Open();
            using var schema = db.CreateCommand();
            schema.CommandText = """
                CREATE TABLE IF NOT EXISTS exports (
                    id TEXT PRIMARY KEY, started_at TEXT NOT NULL, status TEXT NOT NULL, next_request_at TEXT NOT NULL
                );
                CREATE UNIQUE INDEX IF NOT EXISTS one_active_export ON exports(status) WHERE status='running';
                CREATE TABLE IF NOT EXISTS export_vacancies (
                    export_id TEXT NOT NULL REFERENCES exports(id), job_id TEXT NOT NULL, position INTEGER NOT NULL,
                    vacancy_json TEXT NOT NULL, attempts INTEGER NOT NULL DEFAULT 0, description TEXT, detail_status TEXT,
                    PRIMARY KEY(export_id, job_id)
                );
                CREATE INDEX IF NOT EXISTS export_pending ON export_vacancies(export_id, position) WHERE detail_status IS NULL;
                """;
            schema.ExecuteNonQuery();
            return db;
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    public Guid Start(JobStore pool, DateTimeOffset now)
    {
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: false);
        using var existing = Command(db, tx, "SELECT id FROM exports WHERE status='running';");
        if (existing.ExecuteScalar() is string active) return Guid.Parse(active);

        var vacancies = pool.ReadExportSnapshot();
        var id = Guid.NewGuid();
        Execute(db, tx, "INSERT INTO exports VALUES($id,$now,'running',$now);", ("$id", id.ToString()), ("$now", Stamp(now)));
        using var insert = Command(db, tx, """
            INSERT INTO export_vacancies(export_id,job_id,position,vacancy_json) VALUES($id,$job,$position,$json);
            """, ("$id", id.ToString()), ("$job", ""), ("$position", 0), ("$json", ""));
        for (var i = 0; i < vacancies.Count; i++)
        {
            var vacancy = vacancies[i];
            insert.Parameters["$job"].Value = vacancy.Job.Id;
            insert.Parameters["$position"].Value = i;
            insert.Parameters["$json"].Value = JsonSerializer.Serialize(vacancy);
            insert.ExecuteNonQuery();
        }
        tx.Commit();
        return id;
    }

    public PoolExport? Active() => ReadSummary("WHERE e.status='running'");
    public PoolExport? Latest() => ReadSummary("");
    public PoolExport? Find(Guid id) => ReadSummary("WHERE e.id=$id", ("$id", id.ToString()));

    private PoolExport? ReadSummary(string filter, params (string, object)[] args)
    {
        using var db = Open();
        using var command = Command(db, null, $"{Summary}\n{filter} GROUP BY e.id ORDER BY e.started_at DESC LIMIT 1;", args);
        using var reader = command.ExecuteReader();
        return reader.Read() ? new(Guid.Parse(reader.GetString(0)), Parse(reader.GetString(1)), reader.GetString(2),
            Parse(reader.GetString(3)), reader.GetInt32(4), reader.GetInt32(5), reader.GetInt32(6)) : null;
    }

    public PoolExportRow? Next(Guid id)
    {
        using var db = Open();
        using var command = Command(db, null, """
            SELECT vacancy_json,attempts,description,detail_status FROM export_vacancies
            WHERE export_id=$id AND detail_status IS NULL ORDER BY position LIMIT 1;
            """, ("$id", id.ToString()));
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadRow(reader) : null;
    }

    public IReadOnlyList<PoolExportRow> Rows(Guid id)
    {
        using var db = Open();
        using var command = Command(db, null, """
            SELECT vacancy_json,attempts,description,detail_status FROM export_vacancies
            WHERE export_id=$id ORDER BY position;
            """, ("$id", id.ToString()));
        using var reader = command.ExecuteReader();
        var rows = new List<PoolExportRow>();
        while (reader.Read()) rows.Add(ReadRow(reader));
        return rows;
    }

    public void Record(Guid id, PoolExportRow row, PoolDescriptionResult result, DateTimeOffset nextRequestAt)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        var retry = result.RetryAfter.HasValue && row.Attempts < 2;
        Execute(db, tx, """
            UPDATE export_vacancies SET attempts=attempts+1,description=$description,detail_status=$status
            WHERE export_id=$id AND job_id=$job AND detail_status IS NULL;
            """, ("$id", id.ToString()), ("$job", row.Vacancy.Job.Id),
            ("$description", (object?)result.Description ?? DBNull.Value), ("$status", retry ? DBNull.Value : result.Status));
        Execute(db, tx, "UPDATE exports SET next_request_at=$next WHERE id=$id;",
            ("$id", id.ToString()), ("$next", Stamp(nextRequestAt)));
        tx.Commit();
    }

    public void SetStatus(Guid id, string status)
    {
        using var db = Open();
        Execute(db, null, "UPDATE exports SET status=$status WHERE id=$id AND status='running';",
            ("$id", id.ToString()), ("$status", status));
    }

    private static PoolExportRow ReadRow(SqliteDataReader reader) =>
        new(JsonSerializer.Deserialize<PoolExportVacancy>(reader.GetString(0))!, reader.GetInt32(1),
            reader.IsDBNull(2) ? null : reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3));

    private static void Execute(SqliteConnection db, SqliteTransaction? tx, string sql, params (string, object)[] args)
    {
        using var command = Command(db, tx, sql, args);
        command.ExecuteNonQuery();
    }

    private static SqliteCommand Command(SqliteConnection db, SqliteTransaction? tx, string sql, params (string, object)[] args)
    {
        var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        foreach (var (name, value) in args) command.Parameters.AddWithValue(name, value);
        return command;
    }

    private static string Stamp(DateTimeOffset value) => value.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
    private static DateTimeOffset Parse(string value) => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture);
}
