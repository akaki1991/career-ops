using Instaffo.Monitor;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Instaffo.Monitor.Tests;

public sealed class SalesPriorityTests
{
    [Theory]
    [InlineData(false, WorkModes.Hybrid, "AI Engineer")]
    [InlineData(false, WorkModes.Hybrid, "Software Engineer")]
    [InlineData(false, WorkModes.Hybrid, "UX Designer")]
    [InlineData(false, WorkModes.OnSite, "AI Engineer")]
    [InlineData(false, WorkModes.OnSite, "Software Engineer")]
    [InlineData(false, WorkModes.OnSite, "UX Designer")]
    [InlineData(true, WorkModes.Hybrid, "AI Engineer")]
    [InlineData(true, WorkModes.Hybrid, "Software Engineer")]
    [InlineData(true, WorkModes.Hybrid, "UX Designer")]
    [InlineData(true, WorkModes.OnSite, "AI Engineer")]
    [InlineData(true, WorkModes.OnSite, "Software Engineer")]
    [InlineData(true, WorkModes.OnSite, "UX Designer")]
    public async Task Sales_beats_every_remote_non_sales_category_in_the_same_language_group(
        bool english, WorkModes mode, string remoteTitle)
    {
        using var db = new ClaimDatabase();
        var client = new FakeInstaffo();
        client.Assignments.AddRange(Enumerable.Range(100, 4).Select(n => ClaimFixtures.Claim(ClaimFixtures.Job(n))));
        var sales = SalesFallbackTests.Sales(2, mode, english) with
        { SourceLocations = [new("Frankfurt am Main", "DE", "Deutschland")] };
        var remote = ClaimFixtures.Job(1) with { Title = remoteTitle, SourceLanguages = sales.SourceLanguages };
        var snapshot = client.AddPool(remote, sales);
        Assert.Equal(1, await db.Coordinator(client).FillSlotsAsync(snapshot, default));
        Assert.Equal(sales.Id, Assert.Single(client.Submissions));
        Assert.Equal(5, client.Assignments.Count);
    }

    [Theory]
    [InlineData(WorkModes.Remote)]
    [InlineData(WorkModes.Hybrid)]
    [InlineData(WorkModes.OnSite)]
    public async Task English_non_sales_beats_bilingual_sales_regardless_of_arrangement(WorkModes mode)
    {
        using var db = new ClaimDatabase();
        var client = new FakeInstaffo();
        client.Assignments.AddRange(Enumerable.Range(100, 4).Select(n => ClaimFixtures.Claim(ClaimFixtures.Job(n))));
        var sales = SalesFallbackTests.Sales(1, mode) with
        { SourceLanguages = [new("English", true), new("Deutsch", true)] };
        var remote = ClaimFixtures.Job(2) with
        { Title = "UX Designer", SourceLanguages = [new("Englisch", true), new("German", false)] };
        Assert.Equal(1, await db.Coordinator(client).FillSlotsAsync(client.AddPool(sales, remote), default));
        Assert.Equal(remote.Id, Assert.Single(client.Submissions));
    }

    [Fact]
    public void Sales_arrangements_then_cities_precede_non_sales_category_preferences()
    {
        var ordered = new[]
        {
            SalesFallbackTests.Sales(10, WorkModes.Remote),
            SalesFallbackTests.Sales(9, WorkModes.Hybrid),
            SalesFallbackTests.Sales(8, WorkModes.Hybrid) with { SourceLocations = [new("München", "DE", null)] },
            SalesFallbackTests.Sales(7, WorkModes.Hybrid) with { SourceLocations = [new("Frankfurt", null, "Germany")] },
            SalesFallbackTests.Sales(6, WorkModes.OnSite),
            SalesFallbackTests.Sales(5, WorkModes.OnSite) with { SourceLocations = [new("Munich", null, "Deutschland")] },
            SalesFallbackTests.Sales(4, WorkModes.OnSite) with { SourceLocations = [new("Frankfurt am Main", "DE", null)] },
            ClaimFixtures.Job(3) with { Title = "AI Engineer" },
            ClaimFixtures.Job(2),
            ClaimFixtures.Job(1) with { Title = "UX Designer" }
        };
        Assert.Equal(ordered.Select(j => j.Id), ordered.Reverse().OrderBy(ClaimPolicy.Priority).Select(j => j.Id));
    }

    [Theory]
    [InlineData(WorkModes.Hybrid, true)]
    [InlineData(WorkModes.OnSite, true)]
    [InlineData(WorkModes.Hybrid, false)]
    [InlineData(WorkModes.OnSite, false)]
    public async Task Sales_can_replace_automatic_remote_non_sales_but_the_reverse_cannot(
        WorkModes mode, bool salesIsCandidate)
    {
        using var db = new ClaimDatabase();
        var client = new FakeInstaffo();
        var sales = SalesFallbackTests.Sales(2, mode, english: true);
        var remote = ClaimFixtures.Job(1) with { SourceLanguages = [new("English", true)] };
        var original = salesIsCandidate ? remote : sales;
        var candidate = salesIsCandidate ? sales : remote;
        const string exact = "https://app.instaffo.com/l/SalesPriorityOriginal?x=a%2Fb&y=a+b#original";
        var held = ClaimFixtures.Claim(original, exact);
        db.Claims.Confirm(db.Claims.BeginAttempt(original, ClaimDatabase.Now), held, ClaimDatabase.Now);
        client.Assignments.Add(held);
        client.Assignments.AddRange(Enumerable.Range(100, 4).Select(n => ClaimFixtures.Claim(ClaimFixtures.Job(n))));
        var snapshot = client.AddPool(original, candidate);
        var coordinator = new ClaimCoordinator(client, db.Claims,
            new() { AutoClaimEnabled = true, AutoReplaceEnabled = true }, NullLogger<ClaimCoordinator>.Instance);

        Assert.Equal(salesIsCandidate ? 1 : 0,
            await coordinator.FillSlotsAsync(snapshot, default, client.ReadPoolAsync));
        Assert.Equal(salesIsCandidate ? new[] { held.ClaimId } : [], client.Releases);
        Assert.Equal(salesIsCandidate ? new[] { candidate.Id } : [], client.Submissions);
        Assert.Equal(5, client.Assignments.Count);
        var saved = Assert.Single(db.Claims.History().Jobs, j => j.ClaimId == held.ClaimId);
        Assert.Equal(exact, saved.AffiliateUrl);
        Assert.Equal(!salesIsCandidate, saved.Active);
        if (salesIsCandidate)
        {
            Assert.Equal(exact, Assert.Single(db.Claims.History("inactive", original.Company).Jobs).AffiliateUrl);
            var newClaim = Assert.Single(client.Assignments, c => c.Job.Id == candidate.Id);
            Assert.Equal(newClaim.AffiliateUrl,
                Assert.Single(db.Claims.Due(DateTimeOffset.UtcNow, 25), n => n.JobId == candidate.Id).Claim!.AffiliateUrl);
        }
    }
}
