using System.Text.Json;
using System.Text.Json.Nodes;
using Instaffo.Monitor;
using Xunit;

namespace Instaffo.Monitor.Tests;

public sealed class ClaimParserTests
{
    private static JsonObject Source()
    {
        var job = JsonNode.Parse(PoolParserTests.Fixture)!["jobs"]![0]!.DeepClone();
        return new() { ["uuid"] = "11111111-1111-1111-1111-111111111111", ["job"] = job,
            ["claimedAt"] = "2026-11-05T10:00:00Z", ["status"] = "active", ["sourcingLink"] = "https://app.instaffo.com/l/Exact?x=%2F&a=b+c#part" };
    }
    private static SourceClaim Parse(JsonObject source)
    {
        using var json = JsonDocument.Parse(source.ToJsonString()); return ClaimParser.Claim(json.RootElement);
    }

    [Fact]
    public void Claim_contract_preserves_source_url_and_claim_time()
    {
        var source = Source(); var claim = Parse(source);
        Assert.Equal(source["sourcingLink"]!.GetValue<string>(), claim.AffiliateUrl);
        Assert.Equal(new DateTimeOffset(2026, 11, 5, 10, 0, 0, TimeSpan.Zero), claim.ClaimedAt);
        Assert.Equal((2, 1, 1, 0, 2), ClaimPolicy.HeldPriority(claim.Job));
        Assert.Equal(WorkModes.Hybrid, claim.Job.WorkModes);
    }

    [Fact]
    public void Null_sourcing_link_is_pending_not_a_public_url_fallback()
    {
        var source = Source(); source["sourcingLink"] = null;
        Assert.Null(Parse(source).AffiliateUrl);
    }

    [Theory]
    [InlineData("http://app.instaffo.com/l/test")]
    [InlineData("https://evil.test/link")]
    [InlineData("https://app.instaffo.com.evil.test/link")]
    [InlineData("javascript:alert(1)")]
    public void Unsafe_source_urls_reject_the_assignment_snapshot(string url)
    {
        var source = Source(); source["sourcingLink"] = url;
        Assert.Throws<SourceException>(() => Parse(source));
    }

    [Fact]
    public void Claim_schema_missing_job_or_date_fails_closed()
    {
        var source = Source(); source.Remove("job"); Assert.Throws<KeyNotFoundException>(() => Parse(source));
        source = Source(); source["claimedAt"] = "not-a-date"; Assert.Throws<FormatException>(() => Parse(source));
    }

    [Fact]
    public void Pagination_requires_all_expected_rows_even_if_response_is_http_200()
    {
        using var json = JsonDocument.Parse("{\"meta\":{\"page\":1,\"perPage\":25,\"totalPages\":1,\"totalResults\":5}}");
        Assert.Throws<SourceException>(() => ClaimParser.Meta(json.RootElement, 4));
        Assert.Equal(5, ClaimParser.Meta(json.RootElement, 5).TotalResults);
    }

    [Fact]
    public void Structured_eligibility_data_does_not_change_existing_pool_fingerprints()
    {
        var job = ClaimFixtures.Job(1);
        Assert.Equal(job.Fingerprint(), (job with { SourceLocations = [], WorkModes = WorkModes.None }).Fingerprint());
    }

    [Fact]
    public void Archive_accepts_official_site_links_and_preserves_opaque_job_references_without_inventing_claims()
    {
        using var json = JsonDocument.Parse("""
            {"code":"general","jobUuid":"legacy-reference","shortUrl":"https://app.instaffo.com/l/general",
            "longUrl":"https://www.instaffo.com/?utm_source=referral","createdAt":"2026-11-01T12:00:00Z","job":null}
            """);
        var link = ClaimParser.Link(json.RootElement);
        Assert.Equal("legacy-reference", link.JobId); Assert.Null(link.Job);
        using var db = new ClaimDatabase(); db.Claims.SaveArchive(new([link], true), ClaimDatabase.Now);
        Assert.Single(db.Claims.RecoveryCandidates()); Assert.Empty(db.Claims.History().Jobs);
    }
}
