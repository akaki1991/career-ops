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
    // Structured source data is separate from the original display-field fingerprint.
    public IReadOnlyList<JobLocation> SourceLocations { get; init; } = [];
    public WorkModes WorkModes { get; init; }
    public string? SourceRemoteType { get; init; }
    public IReadOnlyList<JobLanguage> SourceLanguages { get; init; } = [];
    public IReadOnlyList<string> SourceCategories { get; init; } = [];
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

    internal Job NotificationForm()
    {
        if (SourceLocations is not { Count: > 0 }) return this;
        var locations = SourceLocations.Select(location =>
        {
            var country = (location.CountryCode ?? location.Country ?? "").Trim().ToUpperInvariant() switch
            {
                "GERMANY" or "DEUTSCHLAND" => "DE",
                "AUSTRIA" or "ÖSTERREICH" => "AT",
                "SWITZERLAND" or "SCHWEIZ" => "CH",
                "ITALY" or "ITALIEN" or "ITALIA" => "IT",
                var code => code
            };
            var city = (location.City ?? "").Trim().ToUpperInvariant() switch
            {
                "MÜNCHEN" => "MUNICH", "HANNOVER" => "HANOVER", "KÖLN" => "COLOGNE",
                "FRANKFURT AM MAIN" => "FRANKFURT", "NÜRNBERG" => "NUREMBERG",
                "GARCHING BEI MÜNCHEN" => "GARCHING", "VERDEN (ALLER)" => "VERDEN",
                "LUDWIGSHAFEN AM RHEIN" => "LUDWIGSHAFEN", "KEMPTEN (ALLGÄU)" => "KEMPTEN",
                "OLDENBURG (OLDB)" => "OLDENBURG", "HOFHEIM AM TAUNUS" => "HOFHEIM",
                "BAD HOMBURG VOR DER HÖHE" => "BAD HOMBURG", "SINGEN (HOHENTWIEL)" => "SINGEN",
                "SCHWAIG BEI NÜRNBERG" => "SCHWAIG", "WIEN" => "VIENNA",
                "FRANKENBURG AM HAUSRUCK" when country == "AT" => "FRANKENBURG",
                var name => name
            };
            return city + "," + country;
        }).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
        return this with { Location = string.Join(";", locations) };
    }

    private static string Clean(string? s) => Regex.Replace(s ?? "", @"\s+", " ").Trim();
}

public enum NotificationKind { New, Changed, Reappeared, ClaimSaved, ClaimAttention }
public sealed record StoredJob(Job Job, string Fingerprint, DateTimeOffset FirstSeen,
    DateTimeOffset LastSeen, bool Available, long Revision, string NotificationStatus);
public sealed record PendingNotification(long Id, string JobId, long Revision,
    NotificationKind Kind, Job Job, int Attempts, DateTimeOffset NextAttempt,
    string Queue = "pool", ClaimNotice? Claim = null, string AccountId = "primary");
public sealed record Snapshot(IReadOnlyList<Job> Jobs, bool Complete, string? IncompleteReason = null,
    bool RemoteOnly = false, bool ClaimCandidatesOnly = false);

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
    Task<Snapshot> CheckRemoteAsync(CancellationToken cancellationToken);
}

public interface INotificationStore
{
    IReadOnlyList<PendingNotification> Due(DateTimeOffset now, int limit = 25);
    void MarkSent(PendingNotification item, string? messageId, DateTimeOffset now);
    void Retry(PendingNotification item, DateTimeOffset next, string code);
    DateTimeOffset DeliveryNotBefore();
    void DelayDeliveryUntil(DateTimeOffset next);
}

public sealed class SourceException(string code, TimeSpan? retryAfter = null) : Exception(code)
{
    public TimeSpan? RetryAfter { get; } = retryAfter;
}
