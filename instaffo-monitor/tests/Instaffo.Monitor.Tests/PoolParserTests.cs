using System.Text.Json;
using System.Text.Json.Nodes;
using Instaffo.Monitor;
using Xunit;

namespace Instaffo.Monitor.Tests;

public sealed class PoolParserTests
{
    internal const string Fixture = """
        {
          "jobs": [{
            "uuid":"00000000-0000-0000-0000-0123456789ab",
            "name":"Software Engineer", "slug":"software-engineer-0123456789ab",
            "remote":false, "onsite":false, "hybrid":true,
            "remoteType":null, "hybridType":"every_week", "showSalary":false,
            "salaryMin":50000, "salaryMax":60000, "currency":"EUR",
            "seniorities":["midlevel","senior"], "descriptionSnippet":"Build reliable software.",
            "company":{"name":"Example Company"},
            "locations":[{"city":"Berlin","country":"Deutschland","fullName":"Berlin, Deutschland"}],
            "languages":[{"title":"German","rating":"C1","mustHave":true}],
            "allSkills":[{"name":"C#","duration":3},{"name":"SQL","duration":null}],
            "requirements":[{"content":"Production .NET experience"}]
          }],
          "meta":{"page":1,"perPage":25,"totalPages":1,"totalResults":1}
        }
        """;

    [Fact]
    public void Maps_observed_api_schema_without_inventing_requirements()
    {
        var job = Assert.Single(PoolParser.Parse(Fixture).Jobs);
        Assert.Equal("00000000-0000-0000-0000-0123456789ab", job.Id);
        Assert.Equal("https://jobs.instaffo.com/de/job/software-engineer-0123456789ab", job.Url);
        Assert.Equal("Berlin, Deutschland", job.Location);
        Assert.Equal("Hybrid (every week)", job.WorkArrangement);
        Assert.Equal("50000 – 60000 EUR", job.Salary);
        Assert.Equal("midlevel; senior", job.Experience);
        Assert.Equal("C# (3 years); SQL", job.Skills);
        Assert.Equal("German C1 (required)", job.Languages);
        Assert.Equal("Production .NET experience", job.Requirements);
        Assert.True(job.SalaryPrivate);
    }

    [Fact]
    public void Pool_metadata_drives_ranking_and_ranking_changes_invalidate_page_verification()
    {
        var root = JsonNode.Parse(Fixture)!;
        var source = root["jobs"]![0]!;
        source["remote"] = true;
        source["remoteType"] = "eu_only";
        source["languages"] = JsonNode.Parse("[{\"title\":\"Englisch\",\"rating\":\"C1\",\"mustHave\":true}]");
        var first = PoolParser.Parse(root.ToJsonString());
        Assert.Equal((0, 1, 0, 0, 2), ClaimPolicy.Priority(Assert.Single(first.Jobs)));

        source["categories"] = new JsonArray("sales");
        var verification = PoolParser.Parse(root.ToJsonString());
        Assert.Equal((0, 0, 0, 0, 0), ClaimPolicy.Priority(Assert.Single(verification.Jobs)));
        Assert.Equal(first.Jobs[0].Fingerprint(), verification.Jobs[0].Fingerprint());
        Assert.False(PoolParser.Combine([first], verification).Complete);
    }

    [Fact]
    public void Remote_scan_checks_all_pages_and_rejects_nonremote_rows()
    {
        var remote = ClaimFixtures.Job(1);
        var first = new PoolPage([remote], new(1, 1, 2, 2));
        var second = new PoolPage([ClaimFixtures.Job(2, modes: WorkModes.Remote | WorkModes.Hybrid)], new(2, 1, 2, 2));
        var filtered = PoolParser.Combine([first, second], first, remoteOnly: true);
        Assert.True(filtered.Complete);
        Assert.True(filtered.RemoteOnly);
        Assert.Equal(2, filtered.Jobs.Count);
        Assert.False(PoolParser.Combine([first], first, remoteOnly: true).Complete);
        Assert.Equal("missing_verification_page", PoolParser.Combine([first, second], null, remoteOnly: true).IncompleteReason);
        var unexpected = second with { Jobs = [ClaimFixtures.Job(2, modes: WorkModes.Hybrid)] };
        Assert.Equal("remote_filter_returned_nonremote_job",
            PoolParser.Combine([first, unexpected], first, remoteOnly: true).IncompleteReason);
    }

    [Fact]
    public void Only_a_valid_single_page_remote_scan_can_omit_the_verification_request()
    {
        var job = ClaimFixtures.Job(1);
        var single = new PoolPage([job], new(1, 25, 1, 1));
        var remote = PoolParser.Combine([single], null, remoteOnly: true);
        Assert.True(remote.Complete);
        Assert.True(remote.RemoteOnly);
        Assert.Equal(job.Id, Assert.Single(remote.Jobs).Id);
        Assert.True(PoolParser.Combine([new PoolPage([], new(1, 25, 0, 0))], null, remoteOnly: true).Complete);
        Assert.Equal("missing_verification_page", PoolParser.Combine([single], null).IncompleteReason);
        Assert.Equal("duplicate_ids_or_total_mismatch",
            PoolParser.Combine([single with { Meta = new(1, 25, 1, 2), Jobs = [job, job] }], null, remoteOnly: true).IncompleteReason);
        Assert.Equal("duplicate_ids_or_total_mismatch",
            PoolParser.Combine([single with { Jobs = [] }], null, remoteOnly: true).IncompleteReason);
        Assert.Equal("remote_filter_returned_nonremote_job",
            PoolParser.Combine([single with { Jobs = [job with { WorkModes = WorkModes.Hybrid }] }], null, remoteOnly: true).IncompleteReason);
    }

    [Fact]
    public void Missing_values_are_omitted_when_source_explicitly_returns_null_or_empty()
    {
        var root = JsonNode.Parse(Fixture)!;
        var job = root["jobs"]![0]!;
        foreach (var key in new[] { "salaryMin", "salaryMax", "currency", "descriptionSnippet", "remoteType", "hybridType" }) job[key] = null;
        foreach (var key in new[] { "allSkills", "languages", "requirements", "locations", "seniorities" }) job[key] = new JsonArray();
        job["hybrid"] = false;
        var result = Assert.Single(PoolParser.Parse(root.ToJsonString()).Jobs);
        Assert.True(string.IsNullOrEmpty(result.Salary));
        Assert.True(string.IsNullOrEmpty(result.Location));
        Assert.True(string.IsNullOrEmpty(result.WorkArrangement));
        Assert.True(string.IsNullOrEmpty(result.Languages));
    }

    [Theory]
    [InlineData("uuid")]
    [InlineData("name")]
    [InlineData("slug")]
    [InlineData("company")]
    [InlineData("allSkills")]
    [InlineData("requirements")]
    [InlineData("languages")]
    [InlineData("locations")]
    public void Missing_fields_reject_schema_drift_instead_of_erasing_stored_details(string key)
    {
        var root = JsonNode.Parse(Fixture)!;
        root["jobs"]![0]!.AsObject().Remove(key);
        Assert.Throws<JsonException>(() => PoolParser.Parse(root.ToJsonString()));
    }

    [Fact]
    public void Missing_pagination_metadata_cannot_be_a_successful_empty_pool()
    {
        Assert.Throws<JsonException>(() => PoolParser.Parse("{\"jobs\":[]}"));
        Assert.Throws<JsonException>(() => PoolParser.Parse("{\"jobs\":[],\"meta\":{\"page\":1}}"));
    }

    [Fact]
    public void Verified_zero_count_is_a_complete_empty_snapshot()
    {
        var page = PoolParser.Parse("{\"jobs\":[],\"meta\":{\"page\":1,\"perPage\":25,\"totalPages\":0,\"totalResults\":0}}");
        Assert.True(PoolParser.Combine([page], page).Complete);
    }

    [Fact]
    public void Truncated_page_cannot_remove_any_jobs()
    {
        var root = JsonNode.Parse(Fixture)!;
        root["meta"]!["totalResults"] = 2;
        Assert.Throws<SourceException>(() => PoolParser.Parse(root.ToJsonString()));
    }

    [Fact]
    public void Same_job_in_multiple_pages_is_incomplete()
    {
        var job = PoolParser.Parse(Fixture).Jobs[0];
        var first = new PoolPage([job], new(1, 1, 2, 2));
        var second = new PoolPage([job], first.Meta with { Page = 2 });
        Assert.False(PoolParser.Combine([first, second], first).Complete);
        Assert.False(PoolParser.Combine([first], first).Complete);
    }

    [Fact]
    public void Metadata_or_first_page_change_during_traversal_is_incomplete()
    {
        var first = PoolParser.Parse(Fixture);
        Assert.False(PoolParser.Combine([first], first with { Meta = first.Meta with { TotalResults = 2 } }).Complete);
        Assert.False(PoolParser.Combine([first], first with { Jobs = [first.Jobs[0] with { Title = "Changed" }] }).Complete);
    }

    [Fact]
    public void Reordered_skills_do_not_generate_false_change_events()
    {
        var root = JsonNode.Parse(Fixture)!;
        var skills = root["jobs"]![0]!["allSkills"]!.AsArray();
        var skill = skills[0];
        skills.RemoveAt(0);
        skills.Add(skill);
        Assert.Equal(PoolParser.Parse(Fixture).Jobs[0].Fingerprint(), PoolParser.Parse(root.ToJsonString()).Jobs[0].Fingerprint());
    }

    [Fact]
    public void Uuid_identity_survives_title_and_slug_changes()
    {
        var root = JsonNode.Parse(Fixture)!;
        root["jobs"]![0]!["slug"] = "new-title-0123456789ab";
        root["jobs"]![0]!["name"] = "New title";
        Assert.Equal(PoolParser.Parse(Fixture).Jobs[0].Id, PoolParser.Parse(root.ToJsonString()).Jobs[0].Id);
    }

    [Fact]
    public void Api_429_honors_server_backoff()
    {
        var error = Assert.Throws<SourceException>(() => PlaywrightJobSource.CheckStatus(429,
            new Dictionary<string, string> { ["Retry-After"] = "90" }));
        Assert.Equal(TimeSpan.FromSeconds(90), error.RetryAfter);
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(302)]
    [InlineData(500)]
    public void Session_errors_and_server_errors_fail_the_check(int status) =>
        Assert.Throws<SourceException>(() => PlaywrightJobSource.CheckStatus(status));
}
