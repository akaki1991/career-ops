using System.Text.Json;
using System.Text.RegularExpressions;

namespace Instaffo.Monitor;

[Flags]
public enum WorkModes { None = 0, Remote = 1, Hybrid = 2, OnSite = 4 }
public sealed record JobLocation(string? City, string? CountryCode, string? Country);
public sealed record JobLanguage(string Name, bool? Required);
public sealed record SourceClaim(string ClaimId, Job Job, DateTimeOffset ClaimedAt, string? AffiliateUrl, string RemoteStatus);
public sealed record ClaimSnapshot(IReadOnlyList<SourceClaim> Claims, bool Complete, string? Reason = null);
public sealed record SourcingLink(string Code, string? JobId, string ShortUrl, string LongUrl, DateTimeOffset CreatedAt, Job? Job);
public sealed record LinkSnapshot(IReadOnlyList<SourcingLink> Links, bool Complete, string? Reason = null);
public enum ClaimOutcome { Confirmed, Rejected, Uncertain }
public sealed record ClaimResult(ClaimOutcome Outcome, SourceClaim? Claim = null, string? Code = null, TimeSpan? RetryAfter = null);
public sealed record ReleaseResult(ClaimOutcome Outcome, string? Code = null, TimeSpan? RetryAfter = null);
public enum ReplacementPhase { ReleasePending, Released, ClaimPending, RestoreNeeded, RestorePending, Succeeded, Failed }
public sealed record ClaimReplacement(string Id, string OldClaimId, string OldJobId, string CandidateJobId,
    ReplacementPhase Phase, string? AttemptId);
public sealed record ClaimedJob(string ClaimId, Job Job, string? AffiliateUrl, DateTimeOffset ClaimedAt,
    DateTimeOffset FirstObservedAt, DateTimeOffset LastConfirmedAt, bool Active,
    DateTimeOffset? InactiveSince, string Origin, string NotificationStatus, string AccountId = "primary");
public sealed record ClaimAttempt(string AttemptId, Job Job, DateTimeOffset CreatedAt, string Status, string? ErrorCode, string AccountId = "primary");
public sealed record ClaimNotice(string ClaimId, string? AffiliateUrl, DateTimeOffset? ClaimedAt, string Origin,
    string? AlertCode = null, string AccountId = "primary", string? AccountName = null);
public sealed record ClaimHistoryPage(IReadOnlyList<ClaimedJob> Jobs, int Total, int Page, int PageSize,
    int AllCount, int ActiveCount, int InactiveCount);
public sealed record ClaimSyncState(DateTimeOffset? LastSuccess, string? LastError, int? AssignmentCount,
    IReadOnlyList<ClaimAttempt> Unresolved, int PendingLinks, int ArchiveCandidates);

public interface IClaimClient
{
    Task<ClaimSnapshot> ReadClaimsAsync(CancellationToken cancellationToken);
    Task<LinkSnapshot> ReadSourcingLinksAsync(CancellationToken cancellationToken);
    Task<ClaimResult> ClaimAsync(string jobId, CancellationToken cancellationToken);
    Task<ReleaseResult> ReleaseAsync(string claimId, CancellationToken cancellationToken);
}

public static class ClaimPolicy
{
    public const int Capacity = 5;

    private const RegexOptions TitleOptions = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private static readonly Regex AiTitle = new(
        @"\b(?:AI|KI|machine[\s-]+learning|artificial[\s-]+intelligence|künstliche[\s-]+intelligenz|gen[\s-]*ai|LLMs?)\b", TitleOptions);
    private static readonly Regex SoftwareTitle = new(
        @"\b(?:(?:software|front[- ]?end|back[- ]?end|full[- ]?stack|mobile|embedded|web)[\s-]+(?:developer|engineer|entwickler(?:in)?|programmer)|softwareentwickl(?:er(?:in)?|ung)|programmierer(?:in)?)\b", TitleOptions);
    private static readonly Regex GenericDeveloperTitle = new(@"\b(?:developer|entwickler(?:in)?)\b", TitleOptions);
    private static readonly Regex QaOrManagementTitle = new(
        @"\b(?:QA|quality assurance|SDET|engineer in test|engineering manager|head of engineering|engineering director)\b", TitleOptions);
    private static readonly Regex SapSpecialization = new(
        @"\b(?:SAP(?:UI5)?|ABAP|Fiori|S[\s/-]*4[\s/-]*HANA)\b", TitleOptions);

    internal static bool IsSap(Job job) => SapSpecialization.IsMatch(job.Title)
        || job.SourceCategories.Any(SapSpecialization.IsMatch);

    public static (int Language, int SalesPreference, int Arrangement, int Location, int Category)? Priority(Job job)
    {
        if (IsSap(job)) return null;
        var englishFirst = job.SourceLanguages.Any(IsEnglish)
            && !job.SourceLanguages.Any(language => !IsEnglish(language) && language.Required != false);
        var language = englishFirst ? 0 : 1;
        var category = CategoryPriority(job) ?? 3;
        var salesPreference = category == 0 ? 0 : 1;
        if (job.WorkModes.HasFlag(WorkModes.Remote)) return (language, salesPreference, 0, 0, category);
        if (category != 0 || !job.WorkModes.HasFlag(WorkModes.Hybrid) && !job.WorkModes.HasFlag(WorkModes.OnSite))
            return null;
        var city = CityPriority(job);
        return city < 3 ? (language, salesPreference, job.WorkModes.HasFlag(WorkModes.Hybrid) ? 1 : 2, city, category) : null;
    }

    public static (int Language, int SalesPreference, int Arrangement, int Location, int Category)? HeldPriority(Job job)
    {
        if (Priority(job) is { } priority) return priority;
        if (IsSap(job))
        {
            var arrangement = job.WorkModes.HasFlag(WorkModes.Remote) ? 0
                : job.WorkModes.HasFlag(WorkModes.Hybrid) ? 1 : job.WorkModes.HasFlag(WorkModes.OnSite) ? 2 : 3;
            var category = CategoryPriority(job) ?? 3;
            return arrangement < 3 ? (3, category == 0 ? 0 : 1, arrangement, 0, category) : null;
        }
        // Previously eligible claims remain comparable so a qualifying remote job can upgrade them.
        if (!job.WorkModes.HasFlag(WorkModes.Hybrid)) return null;
        var city = CityPriority(job);
        return city < 3 ? (2, 1, 1, city, CategoryPriority(job) ?? 3) : null;
    }

    private static int CityPriority(Job job) =>
        job.SourceLocations.Where(InGermany).Select(location => location.City?.Trim().ToUpperInvariant() switch
        {
            "BERLIN" => 0,
            "MUNICH" or "MÜNCHEN" => 1,
            "FRANKFURT" or "FRANKFURT AM MAIN" => 2,
            _ => 3
        }).DefaultIfEmpty(3).Min();

    private static int? CategoryPriority(Job job)
    {
        if (job.SourceCategories.Any(category => Matches(category, "sales"))) return 0;
        if (AiTitle.IsMatch(job.Title)) return 1;
        if (QaOrManagementTitle.IsMatch(job.Title)) return null;
        if (SoftwareTitle.IsMatch(job.Title) || (GenericDeveloperTitle.IsMatch(job.Title)
            && job.SourceCategories.Any(category => Matches(category, "software-engineering")))) return 2;
        return null;
    }

    private static bool InGermany(JobLocation location) => Matches(location.CountryCode, "DE")
        || (string.IsNullOrWhiteSpace(location.CountryCode)
            && (Matches(location.Country, "Germany") || Matches(location.Country, "Deutschland")));

    private static bool IsEnglish(JobLanguage language) => Matches(language.Name, "English") || Matches(language.Name, "Englisch");

    private static bool Matches(string? value, string expected) => string.Equals(value?.Trim(), expected, StringComparison.OrdinalIgnoreCase);

    public static bool ValidAffiliateUrl(string? value) => !string.IsNullOrWhiteSpace(value) && value == value.Trim()
        && Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == "https" && uri.Port == 443
        && string.IsNullOrEmpty(uri.UserInfo) && uri.Host is "app.instaffo.com" or "jobs.instaffo.com" or "instaffo.com" or "www.instaffo.com";

    public static void Validate(ClaimSnapshot snapshot)
    {
        if (!snapshot.Complete) throw new SourceException(snapshot.Reason ?? "incomplete_assignments");
        if (snapshot.Claims.Select(c => c.ClaimId).Distinct(StringComparer.Ordinal).Count() != snapshot.Claims.Count)
            throw new SourceException("duplicate_assignment_ids");
        if (snapshot.Claims.Any(c => !Guid.TryParse(c.ClaimId, out _) || !Guid.TryParse(c.Job.Id, out _)
            || string.IsNullOrWhiteSpace(c.Job.Title) || string.IsNullOrWhiteSpace(c.Job.Company)
            || c.ClaimedAt == default || (c.AffiliateUrl is not null && !ValidAffiliateUrl(c.AffiliateUrl))))
            throw new SourceException("invalid_assignment");
    }
}

public static class ClaimParser
{
    public static SourceClaim Claim(JsonElement json)
    {
        var claim = new SourceClaim(Required(json, "uuid"), PoolParser.ParseJobJson(json.GetProperty("job")),
            json.GetProperty("claimedAt").GetDateTimeOffset(), Optional(json, "sourcingLink"), Required(json, "status"));
        ClaimPolicy.Validate(new([claim], true));
        return claim;
    }

    public static SourcingLink Link(JsonElement json)
    {
        var jobId = Optional(json, "jobUuid");
        var shortUrl = Required(json, "shortUrl");
        var longUrl = Required(json, "longUrl");
        if (!ClaimPolicy.ValidAffiliateUrl(shortUrl)) throw new SourceException("invalid_sourcing_link_short_url");
        if (!ClaimPolicy.ValidAffiliateUrl(longUrl)) throw new SourceException("invalid_sourcing_link_long_url");
        // Archive job references are nullable opaque strings in the source contract.
        // They never qualify a job for claiming or establish historical claim evidence.
        var job = json.GetProperty("job");
        return new(Required(json, "code"), jobId, shortUrl, longUrl, json.GetProperty("createdAt").GetDateTimeOffset(),
            job.ValueKind == JsonValueKind.Null ? null : PoolParser.ParseJobJson(job));
    }

    public static PoolMeta Meta(JsonElement root, int length)
    {
        var m = root.GetProperty("meta");
        var meta = new PoolMeta(m.GetProperty("page").GetInt32(), m.GetProperty("perPage").GetInt32(),
            m.GetProperty("totalPages").GetInt32(), m.GetProperty("totalResults").GetInt32());
        if (meta.Page < 1 || meta.PerPage < 1 || meta.TotalResults < 0 || meta.TotalPages < 0
            || (meta.TotalPages != Math.Max(1, (int)Math.Ceiling(meta.TotalResults / (double)meta.PerPage))
                && !(meta.TotalResults == 0 && meta.TotalPages == 0)) || meta.Page > Math.Max(1, meta.TotalPages)
            || length != Math.Min(meta.PerPage, Math.Max(0, meta.TotalResults - (meta.Page - 1) * meta.PerPage)))
            throw new SourceException("incomplete_assignment_or_link_page");
        return meta;
    }
    private static string Required(JsonElement e, string name) => e.GetProperty(name).GetString() is { Length: > 0 } text ? text : throw new JsonException();
    private static string? Optional(JsonElement e, string name) => e.GetProperty(name).ValueKind == JsonValueKind.Null ? null : e.GetProperty(name).GetString();
}
