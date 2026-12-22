using Instaffo.Monitor;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Instaffo.Monitor.Tests;

public sealed class SapExclusionTests
{
    [Theory]
    [InlineData(WorkModes.Remote)]
    [InlineData(WorkModes.Hybrid)]
    [InlineData(WorkModes.OnSite)]
    public void English_sales_roles_are_excluded_by_sap_category_or_title_in_every_arrangement(WorkModes modes)
    {
        var sales = SalesFallbackTests.Sales(1, modes, english: true);
        Assert.NotNull(ClaimPolicy.Priority(sales));
        Assert.Null(ClaimPolicy.Priority(sales with { SourceCategories = ["sales", "sap-consulting"] }));
        Assert.Null(ClaimPolicy.Priority(sales with { Title = "Account Manager S4HANA" }));
        Assert.Null(ClaimPolicy.Priority(sales with { Title = "Account Manager SAP" }));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Automatic_sap_claim_is_replaced_by_eligible_sales_and_is_never_restored(bool candidateTaken)
    {
        using var db = new ClaimDatabase();
        var backend = new FakeInstaffo();
        var oldJob = ClaimFixtures.Job(1) with { Title = "SAP Consultant", SourceLanguages = [new("English", true)] };
        const string originalUrl = "https://app.instaffo.com/l/OriginalSap?x=a%2Fb&y=a+b#saved";
        var oldClaim = ClaimFixtures.Claim(oldJob, originalUrl);
        db.Claims.Confirm(db.Claims.BeginAttempt(oldJob, ClaimDatabase.Now), oldClaim, ClaimDatabase.Now);
        backend.Assignments.Add(oldClaim);
        backend.Assignments.AddRange(Enumerable.Range(100, 4).Select(n => ClaimFixtures.Claim(ClaimFixtures.Job(n))));
        var candidate = SalesFallbackTests.Sales(2, WorkModes.Hybrid);
        backend.AddPool(oldJob, candidate);
        backend.Submit = id =>
        {
            Assert.Equal(candidate.Id, id);
            if (candidateTaken) return Task.FromResult(new ClaimResult(ClaimOutcome.Rejected, Code: "claim_http_409"));
            var claim = ClaimFixtures.Claim(candidate);
            backend.Assignments.Add(claim);
            return Task.FromResult(new ClaimResult(ClaimOutcome.Confirmed, claim));
        };
        var coordinator = new ClaimCoordinator(backend, db.Claims, new() { AutoClaimEnabled = true, AutoReplaceEnabled = true },
            NullLogger<ClaimCoordinator>.Instance);

        Assert.Equal(candidateTaken ? 0 : 1,
            await coordinator.FillSlotsAsync(await backend.ReadPoolAsync(default), default, backend.ReadPoolAsync));
        Assert.Equal(oldClaim.ClaimId, Assert.Single(backend.Releases));
        Assert.Equal(candidate.Id, Assert.Single(backend.Submissions));
        Assert.Equal(candidateTaken ? 4 : 5, backend.Assignments.Count);
        Assert.Equal(originalUrl, Assert.Single(db.Claims.History("inactive", oldJob.Company).Jobs).AffiliateUrl);
        Assert.Null(db.Claims.PendingReplacement());
        if (candidateTaken)
            Assert.Contains((oldJob.Id, candidate.Id), db.Claims.RecentFailedReplacements(DateTimeOffset.UtcNow));
    }

    [Fact]
    public async Task Manually_claimed_sap_remains_protected_from_automatic_release()
    {
        using var db = new ClaimDatabase();
        var backend = new FakeInstaffo();
        backend.Assignments.Add(ClaimFixtures.Claim(ClaimFixtures.Job(1) with { Title = "SAP Consultant" }));
        backend.Assignments.AddRange(Enumerable.Range(100, 4).Select(n => ClaimFixtures.Claim(ClaimFixtures.Job(n))));
        var candidate = SalesFallbackTests.Sales(2, WorkModes.Remote, english: true);
        var snapshot = backend.AddPool(candidate);
        var coordinator = new ClaimCoordinator(backend, db.Claims, new() { AutoClaimEnabled = true, AutoReplaceEnabled = true },
            NullLogger<ClaimCoordinator>.Instance);
        Assert.Equal(0, await coordinator.FillSlotsAsync(snapshot, default, backend.ReadPoolAsync));
        Assert.Empty(backend.Releases);
        Assert.Empty(backend.Submissions);
    }
}
