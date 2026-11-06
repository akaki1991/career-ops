using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Instaffo.Monitor;

public sealed record Job(
    string Id, string Url, string Title, string Company,
    string? Location = null, string? WorkArrangement = null, string? Salary = null,
    string? Experience = null, string? Skills = null, string? Languages = null,
    string? Description = null, string? Requirements = null, bool SalaryPrivate = false)
{
    public Job Normalize() => this with
    {
        Id = Clean(Id), Url = Clean(Url), Title = Clean(Title), Company = Clean(Company),
        Location = Clean(Location), WorkArrangement = Clean(WorkArrangement), Salary = Clean(Salary),
        Experience = Clean(Experience), Skills = Clean(Skills), Languages = Clean(Languages),
        Description = Clean(Description), Requirements = Clean(Requirements)
    };

    public string Fingerprint()
    {
        var j = Normalize();
        // Links can acquire tracking parameters. Identity and timestamps are not material content.
        var content = JsonSerializer.Serialize(new { j.Title, j.Company, j.Location, j.WorkArrangement,
            j.Salary, j.Experience, j.Skills, j.Languages, j.Description, j.Requirements, j.SalaryPrivate });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content)));
    }

    private static string Clean(string? s) => Regex.Replace(s ?? "", @"\s+", " ").Trim();
}

public enum NotificationKind { New, Changed, Reappeared }
public sealed record StoredJob(Job Job, string Fingerprint, DateTimeOffset FirstSeen,
    DateTimeOffset LastSeen, bool Available, long Revision, string NotificationStatus);
public sealed record PendingNotification(long Id, string JobId, long Revision,
    NotificationKind Kind, Job Job, int Attempts, DateTimeOffset NextAttempt);
public sealed record Snapshot(IReadOnlyList<Job> Jobs, bool Complete, string? IncompleteReason = null);

public static class JobClassifier
{
    public static NotificationKind? Classify(StoredJob? previous, Job current) => previous switch
    {
        null => NotificationKind.New,
        { Available: false } => NotificationKind.Reappeared,
        _ when previous.Fingerprint != current.Fingerprint() => NotificationKind.Changed,
        _ => null
    };
}

public interface IJobSource : IAsyncDisposable
{
    Task<Snapshot> CheckAsync(CancellationToken cancellationToken);
}

public sealed class SourceException(string code, TimeSpan? retryAfter = null) : Exception(code)
{
    public TimeSpan? RetryAfter { get; } = retryAfter;
}
