using Instaffo.Monitor;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Instaffo.Monitor.Tests;

public sealed class SalesFallbackTests
{
    [Theory]
    [InlineData("Berlin", "DE", null, WorkModes.Hybrid, 1, 0)]
    [InlineData("München", "de", null, WorkModes.Hybrid, 1, 1)]
    [InlineData("Munich", null, "Deutschland", WorkModes.OnSite, 2, 1)]
    [InlineData("Frankfurt", null, "Germany", WorkModes.OnSite, 2, 2)]
    [InlineData("Frankfurt am Main", "DE", null, WorkModes.Hybrid | WorkModes.OnSite, 1, 2)]
    [InlineData("Berlin", "US", "Germany", WorkModes.Hybrid, null, null)]
    [InlineData("Hamburg", "DE", null, WorkModes.Hybrid, null, null)]
    [InlineData("Frankfurt (Oder)", "DE", null, WorkModes.OnSite, null, null)]
    [InlineData("Berlin region", "DE", null, WorkModes.Hybrid, null, null)]
    [InlineData("Berlin", null, null, WorkModes.OnSite, null, null)]
    [InlineData("Berlin", "DE", null, WorkModes.None, null, null)]
    public void Sales_fallbacks_require_a_supported_arrangement_and_a_listed_German_city(
        string city, string? countryCode, string? country, WorkModes modes, int? arrangement, int? location)
    {
        var job = Sales(1, modes) with { SourceLocations = [new(city, countryCode, country)] };
        var priority = ClaimPolicy.Priority(job);
        Assert.Equal(arrangement, priority?.Arrangement);
        Assert.Equal(location, priority?.Location);
    }

    [Fact]
    public void Mai_style_sales_role_uses_best_listed_city_and_hybrid_option()
    {
        var job = Sales(1, WorkModes.Hybrid | WorkModes.OnSite) with
        {
            Title = "Sales Manager - Strategy, Experience & Technology (all genders)",
            SourceLocations = [new("Vienna", "AT", "Austria"), new("Munich", "DE", "Germany"),
                new("Berlin", null, "Deutschland"), new("Cologne", "DE", "Germany")],
            SourceLanguages = [new("English", true), new("German", true)]
        };
        Assert.Equal((1, 0, 1, 0, 0), ClaimPolicy.Priority(job));
        Assert.Equal(ClaimPolicy.Priority(job), ClaimPolicy.HeldPriority(job));
        Assert.Null(ClaimPolicy.Priority(job with { SourceCategories = ["software-engineering"] }));
        Assert.Equal((1, 0, 0, 0, 0), ClaimPolicy.Priority(job with { WorkModes = job.WorkModes | WorkModes.Remote }));
    }

    [Fact]
    public async Task Existing_jobs_follow_language_then_sales_then_arrangement_then_location_then_category()
    {
        using var db = new ClaimDatabase();
        var client = new FakeInstaffo();
        var onsiteEnglish = Sales(1, WorkModes.OnSite, english: true);
        var hybridMunich = Sales(2, WorkModes.Hybrid, english: true) with { SourceLocations = [new("München", "DE", "Deutschland")] };
        var hybridBerlin = Sales(3, WorkModes.Hybrid, english: true);
        var remoteGerman = Sales(4, WorkModes.Remote);
        var remoteEnglishDeveloper = ClaimFixtures.Job(5) with { SourceLanguages = [new("Englisch", true), new("Deutsch", false)] };
        var remoteEnglishSales = Sales(6, WorkModes.Remote, english: true);
        var snapshot = client.AddPool(remoteGerman, onsiteEnglish, hybridMunich, hybridBerlin, remoteEnglishDeveloper, remoteEnglishSales);
        db.Pool.Apply(snapshot, ClaimDatabase.Now);

        Assert.Equal(5, await db.Coordinator(client).FillSlotsAsync(snapshot, default));
        Assert.Equal(new[] { remoteEnglishSales.Id, hybridBerlin.Id, hybridMunich.Id, onsiteEnglish.Id, remoteEnglishDeveloper.Id }, client.Submissions);
        Assert.Equal(5, client.Assignments.Count);
    }

    [Theory]
    [InlineData(WorkModes.OnSite, WorkModes.Hybrid, false, false)]
    [InlineData(WorkModes.Hybrid, WorkModes.Remote, false, false)]
    [InlineData(WorkModes.Remote, WorkModes.OnSite, false, true)]
    public async Task Fills_free_slot_then_upgrades_automatic_claim_and_retains_both_exact_links(
        WorkModes originalMode, WorkModes upgradeMode, bool originalEnglish, bool upgradeEnglish)
    {
        using var db = new ClaimDatabase();
        var client = new FakeInstaffo();
        client.Assignments.AddRange(Enumerable.Range(100, 4).Select(n => ClaimFixtures.Claim(ClaimFixtures.Job(n))));
        var original = Sales(1, originalMode, originalEnglish);
        var upgrade = Sales(2, upgradeMode, upgradeEnglish);
        const string originalUrl = "https://app.instaffo.com/l/OriginalFallback?x=a%2Fb&y=a+b#saved";
        const string newUrl = "https://app.instaffo.com/l/NewUpgrade?x=c%2Fd&y=c+d#saved";
        client.Submit = id =>
        {
            var claim = ClaimFixtures.Claim(client.Pool[id], id == original.Id ? originalUrl : newUrl);
            client.Assignments.Add(claim);
            return Task.FromResult(new ClaimResult(ClaimOutcome.Confirmed, claim));
        };
        var coordinator = new ClaimCoordinator(client, db.Claims, new() { AutoClaimEnabled = true, AutoReplaceEnabled = true },
            NullLogger<ClaimCoordinator>.Instance);
        var first = client.AddPool(original);
        db.Pool.Apply(first, ClaimDatabase.Now);
        Assert.Equal(1, await coordinator.FillSlotsAsync(first, default));
        var oldClaim = Assert.Single(client.Assignments, c => c.Job.Id == original.Id);
        var both = client.AddPool(upgrade);
        db.Pool.Apply(both, ClaimDatabase.Now.AddMinutes(1));

        Assert.Equal(1, await coordinator.FillSlotsAsync(await client.ReadPoolAsync(default), default, client.ReadPoolAsync));
        Assert.Equal(oldClaim.ClaimId, Assert.Single(client.Releases));
        Assert.Equal(new[] { original.Id, upgrade.Id }, client.Submissions);
        Assert.Equal(5, client.Assignments.Count);
        Assert.Equal(originalUrl, Assert.Single(db.Claims.History("inactive", original.Company).Jobs).AffiliateUrl);
        Assert.Equal(newUrl, Assert.Single(db.Claims.History("active", upgrade.Company).Jobs).AffiliateUrl);
        Assert.Equal(newUrl, Assert.Single(db.Claims.Due(DateTimeOffset.UtcNow, 25), n => n.JobId == upgrade.Id).Claim!.AffiliateUrl);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Previously_claimed_sales_are_excluded_whether_manual_or_automatic(bool automatic)
    {
        using var db = new ClaimDatabase();
        var client = new FakeInstaffo();
        var job = Sales(1, WorkModes.OnSite);
        var claim = ClaimFixtures.Claim(job);
        if (automatic) db.Claims.Confirm(db.Claims.BeginAttempt(job, ClaimDatabase.Now), claim, ClaimDatabase.Now);
        else db.Claims.ApplyAssignments(new([claim], true), ClaimDatabase.Now);
        db.Claims.ApplyAssignments(new([], true), ClaimDatabase.Now.AddMinutes(1));
        var snapshot = client.AddPool(job);
        db.Pool.Apply(snapshot, ClaimDatabase.Now);
        Assert.Equal(0, await db.Coordinator(client).FillSlotsAsync(snapshot, default));
        Assert.Empty(client.Submissions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Restart_after_release_refreshes_hybrid_candidate_and_rechecks_a_manually_filled_slot(bool manualFill)
    {
        using var db = new ClaimDatabase();
        var client = new FakeInstaffo();
        var old = ClaimFixtures.Claim(Sales(1, WorkModes.OnSite));
        db.Claims.Confirm(db.Claims.BeginAttempt(old.Job, ClaimDatabase.Now), old, ClaimDatabase.Now);
        var candidate = Sales(2, WorkModes.Hybrid, english: true);
        client.AddPool(old.Job, candidate);
        client.Assignments.AddRange(Enumerable.Range(100, 4).Select(n => ClaimFixtures.Claim(ClaimFixtures.Job(n))));
        var journal = db.Claims.BeginReplacement(old, candidate, ClaimDatabase.Now);
        db.Claims.AdvanceReplacement(journal, ReplacementPhase.Released, ClaimDatabase.Now);
        var coordinator = new ClaimCoordinator(client, db.Claims, new() { AutoClaimEnabled = true, AutoReplaceEnabled = true },
            NullLogger<ClaimCoordinator>.Instance);
        var refreshed = false;
        await coordinator.FillSlotsAsync(new([], true, RemoteOnly: true), default, async ct =>
        {
            refreshed = true;
            if (manualFill) client.Assignments.Add(ClaimFixtures.Claim(ClaimFixtures.Job(200)));
            return await client.ReadPoolAsync(ct);
        });
        Assert.True(refreshed);
        Assert.Empty(client.Releases);
        Assert.Equal(manualFill ? 0 : 1, client.Submissions.Count);
        if (!manualFill) Assert.Equal(candidate.Id, Assert.Single(client.Submissions));
        Assert.Equal(5, client.Assignments.Count);
        Assert.Null(db.Claims.PendingReplacement());
    }

    internal static Job Sales(int id, WorkModes modes, bool english = false) => ClaimFixtures.Job(id, modes: modes) with
    {
        Title = "Account Manager", SourceCategories = ["sales"],
        SourceLanguages = english ? [new("English", true)] : [new("German", true)]
    };
}
