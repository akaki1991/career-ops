using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Instaffo.Monitor;

public sealed record PoolMeta(int Page, int PerPage, int TotalPages, int TotalResults);
public sealed record PoolPage(IReadOnlyList<Job> Jobs, PoolMeta Meta);

public static class PoolParser
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        RespectRequiredConstructorParameters = true
    };

    public static PoolPage Parse(string json)
    {
        var payload = JsonSerializer.Deserialize<PoolPayload>(json, Options) ?? throw new JsonException();
        var meta = payload.Meta;
        if (payload.Jobs is null || meta is null || meta.Page < 1 || meta.PerPage < 1 || meta.TotalResults < 0
            || meta.TotalPages < 0 || (meta.TotalPages != Math.Max(1, (int)Math.Ceiling(meta.TotalResults / (double)meta.PerPage))
                && !(meta.TotalResults == 0 && meta.TotalPages == 0)))
            throw new SourceException("invalid_pagination_metadata");
        if (meta.Page > Math.Max(1, meta.TotalPages)) throw new SourceException("page_out_of_range");
        var expected = Math.Min(meta.PerPage, Math.Max(0, meta.TotalResults - (meta.Page - 1) * meta.PerPage));
        if (payload.Jobs.Count != expected) throw new SourceException("incomplete_page");
        return new(payload.Jobs.Select(ParseJob).ToArray(), meta);
    }

    public static Job ParseJobJson(JsonElement json) => ParseJob(
        JsonSerializer.Deserialize<ApiJob>(json.GetRawText(), Options) ?? throw new JsonException());

    public static Snapshot Combine(IReadOnlyList<PoolPage> pages, PoolPage? verification, bool remoteOnly = false)
    {
        if (pages.Count == 0) return new([], false, "no_pages");
        var first = pages[0];
        if (first.Meta.Page != 1 || pages.Count != Math.Max(1, first.Meta.TotalPages)) return new([], false, "missing_pages");
        for (var i = 0; i < pages.Count; i++)
        {
            if (pages[i].Meta != first.Meta with { Page = i + 1 }) return new([], false, "pagination_changed");
        }
        if (verification is null && (!remoteOnly || first.Meta.TotalPages > 1))
            return new([], false, "missing_verification_page");
        if (verification is not null && (verification.Meta != first.Meta || !verification.Jobs.Select(ScanSignature)
            .SequenceEqual(first.Jobs.Select(ScanSignature))))
            return new([], false, "pool_changed_during_scan");
        var jobs = pages.SelectMany(p => p.Jobs).ToArray();
        if (jobs.Length != first.Meta.TotalResults || jobs.Select(j => j.Id).Distinct(StringComparer.Ordinal).Count() != jobs.Length)
            return new([], false, "duplicate_ids_or_total_mismatch");
        if (remoteOnly && jobs.Any(job => !job.WorkModes.HasFlag(WorkModes.Remote)))
            return new([], false, "remote_filter_returned_nonremote_job");
        return new(jobs, true, RemoteOnly: remoteOnly);
    }

    private static (string Id, string Fingerprint, (int Language, int SalesPreference, int Arrangement, int Location, int Category)? Priority)
        ScanSignature(Job job) => (job.Id, job.Fingerprint(), ClaimPolicy.Priority(job));

    private static Job ParseJob(ApiJob job)
    {
        if (!Guid.TryParse(job.Uuid, out var uuid) || string.IsNullOrWhiteSpace(job.Name)
            || string.IsNullOrWhiteSpace(job.Company?.Name) || !Regex.IsMatch(job.Slug ?? "", @"^[a-zA-Z0-9_-]+$")
            || job.Locations is null || job.Seniorities is null || job.AllSkills is null || job.Languages is null || job.Requirements is null)
            throw new SourceException("incomplete_job_schema");
        var arrangement = new List<string>();
        if (job.Remote) arrangement.Add(WithType("Remote", job.RemoteType));
        if (job.Hybrid) arrangement.Add(WithType("Hybrid", job.HybridType));
        if (job.Onsite) arrangement.Add("On-site");
        var url = $"https://jobs.instaffo.com/de/job/{job.Slug}";
        return new Job(uuid.ToString("D"), url, job.Name, job.Company!.Name!,
            Join(job.Locations.Select(l => l.FullName ?? l.Name ?? Join(new[] { l.City, l.Country }))),
            Join(arrangement), Salary(job.SalaryMin, job.SalaryMax, job.Currency), Join(job.Seniorities),
            Join(job.AllSkills.Select(s => string.IsNullOrWhiteSpace(s.Name) ? throw new SourceException("invalid_skill")
                : s.Name + (s.Duration is > 0 ? $" ({s.Duration.Value.ToString(CultureInfo.InvariantCulture)} years)" : ""))),
            Join(job.Languages.Select(l => string.IsNullOrWhiteSpace(l.Title) ? throw new SourceException("invalid_language")
                : string.Join(" ", new[] { l.Title, l.Rating }.Where(s => !string.IsNullOrWhiteSpace(s))) + (l.MustHave is true ? " (required)" : ""))),
            job.DescriptionSnippet, Join(job.Requirements.Select(r => r.Content ?? throw new SourceException("invalid_requirement"))),
            job.ShowSalary is false)
        {
            SourceLocations = job.Locations.Select(l => new JobLocation(l.City, l.CountryCode, l.Country)).ToArray(),
            SourceRemoteType = job.RemoteType,
            SourceLanguages = job.Languages.Select(l => new JobLanguage(l.Title!, l.MustHave)).ToArray(),
            SourceCategories = job.Categories ?? [],
            WorkModes = (job.Remote ? WorkModes.Remote : WorkModes.None)
                | (job.Hybrid ? WorkModes.Hybrid : WorkModes.None) | (job.Onsite ? WorkModes.OnSite : WorkModes.None)
        }.Normalize();
    }

    private static string WithType(string label, string? type) => string.IsNullOrWhiteSpace(type) ? label : $"{label} ({type.Replace('_', ' ')})";
    private static string? Join(IEnumerable<string?> values)
    {
        var list = values.Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v!.Trim()).Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal).ToArray();
        return list.Length == 0 ? null : string.Join("; ", list);
    }
    private static string? Salary(decimal? min, decimal? max, string? currency)
    {
        var values = new[] { min, max }.Where(n => n is > 0).Select(n => n!.Value).Distinct().Order().ToArray();
        if (values.Length == 0) return null;
        return string.Join(" – ", values.Select(n => n.ToString("0.##", CultureInfo.InvariantCulture)))
            + (string.IsNullOrWhiteSpace(currency) ? "" : " " + currency);
    }

    private sealed record PoolPayload(List<ApiJob>? Jobs, PoolMeta? Meta);
    // Required constructor parameters reject schema drift instead of silently erasing fields.
    private sealed record ApiJob(
        string Uuid, string Name, string Slug, bool Remote, bool Onsite, bool Hybrid,
        string? RemoteType, string? HybridType, bool? ShowSalary, decimal? SalaryMin, decimal? SalaryMax,
        string? Currency, List<string>? Seniorities, string? DescriptionSnippet, Company? Company,
        List<Location>? Locations, List<Language>? Languages, List<Skill>? AllSkills, List<Requirement>? Requirements,
        List<string>? Categories = null);
    private sealed record Company(string? Name);
    private sealed record Location(string? FullName = null, string? Name = null, string? City = null, string? Country = null, string? CountryCode = null);
    private sealed record Language(string? Title, string? Rating, bool? MustHave);
    private sealed record Skill(string? Name, decimal? Duration);
    private sealed record Requirement(string? Content);
}
