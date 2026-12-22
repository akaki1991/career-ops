using Instaffo.Monitor;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Instaffo.Monitor.Tests;

public sealed class ClaimReplacementTests
{
    [Fact]
    public async Task Five_slot_upgrade_saves_new_link_and_keeps_exact_original_link_copyable()
    {
        using var scenario = new Scenario();
        Assert.Equal(1, await scenario.RunAsync());
        Assert.Equal(scenario.Target.ClaimId, Assert.Single(scenario.Backend.Releases));
        Assert.Equal(scenario.Candidate.Id, Assert.Single(scenario.Backend.Submissions));
        Assert.Equal(5, scenario.Db.Claims.SyncState().AssignmentCount);
        Assert.Null(scenario.Db.Claims.PendingReplacement());
        var added = Assert.Single(scenario.Db.Claims.History("active", scenario.Candidate.Company).Jobs);
        var notice = Assert.Single(scenario.Db.Claims.Due(ClaimDatabase.Now, 25), n => n.JobId == scenario.Candidate.Id);
        Assert.Equal(added.AffiliateUrl, notice.Claim!.AffiliateUrl);
        Assert.Equal(scenario.Backend.Assignments.Single(c => c.Job.Id == added.Job.Id).AffiliateUrl, added.AffiliateUrl);
        var past = Assert.Single(scenario.Db.Claims.History("inactive", scenario.Target.Job.Company).Jobs);
        Assert.Equal(Scenario.OriginalUrl, past.AffiliateUrl);
        await using var host = await ClaimTestHost.StartAsync(scenario.Db);
        using var http = new HttpClient();
        var html = await http.GetStringAsync(host.Address + "/claimed-jobs?status=inactive&q=Company%2010");
        Assert.Contains("No longer claimed", html);
        Assert.Contains("Copy link", html);
        var copyLink = System.Text.RegularExpressions.Regex.Match(html, "data-copy-link=\"([^\"]+)\"").Groups[1].Value;
        Assert.Equal(Scenario.OriginalUrl, System.Net.WebUtility.HtmlDecode(copyLink));
    }

    [Theory]
    [InlineData("equal")]
    [InlineData("manual")]
    [InlineData("reconciled")]
    [InlineData("unrankable")]
    [InlineData("no_link")]
    [InlineData("off")]
    [InlineData("claim_off")]
    [InlineData("dry_run")]
    [InlineData("incomplete_pool")]
    [InlineData("incomplete_refresh")]
    [InlineData("filtered_refresh")]
    [InlineData("composite_refresh")]
    [InlineData("incomplete_assignments")]
    [InlineData("candidate_gone")]
    public async Task Unsafe_or_non_improving_swap_is_skipped(string reason)
    {
        using var scenario = new Scenario(origin: reason is "manual" or "reconciled" ? reason : "automatic",
            saveLink: reason != "no_link");
        if (reason == "equal") scenario.Backend.Assignments[0] = scenario.Target with { Job = ClaimFixtures.Job(10) };
        if (reason == "unrankable") scenario.Backend.Assignments[0] = scenario.Target with { Job = scenario.Target.Job with { WorkModes = WorkModes.OnSite } };
        var original = await scenario.Backend.ReadPoolAsync(default);
        var coordinator = scenario.Coordinator(enabled: reason != "off", claimEnabled: reason != "claim_off", dryRun: reason == "dry_run");
        await coordinator.FillSlotsAsync(original with { Complete = reason != "incomplete_pool" }, default, async ct =>
        {
            if (reason == "incomplete_assignments") scenario.Backend.Incomplete = true;
            if (reason == "candidate_gone") scenario.Backend.Pool.Remove(scenario.Candidate.Id);
            var refreshed = await scenario.Backend.ReadPoolAsync(ct);
            return refreshed with
            {
                Complete = reason != "incomplete_refresh", RemoteOnly = reason == "filtered_refresh",
                ClaimCandidatesOnly = reason == "composite_refresh"
            };
        });
        Assert.Empty(scenario.Backend.Releases);
        Assert.Empty(scenario.Backend.Submissions);
        Assert.Null(scenario.Db.Claims.PendingReplacement());
    }

    [Fact]
    public async Task Free_slot_opening_during_refresh_is_filled_without_releasing_a_job()
    {
        using var scenario = new Scenario();
        var pool = await scenario.Backend.ReadPoolAsync(default);
        await scenario.Coordinator().FillSlotsAsync(pool, default, async ct =>
        {
            scenario.Backend.Assignments.RemoveAt(4);
            return await scenario.Backend.ReadPoolAsync(ct);
        });
        Assert.Empty(scenario.Backend.Releases);
        Assert.Equal(scenario.Candidate.Id, Assert.Single(scenario.Backend.Submissions));
        Assert.Equal(5, scenario.Backend.Assignments.Count);
    }

    [Fact]
    public async Task Tied_release_targets_prefer_newest_then_claim_id_and_only_one_swap_runs()
    {
        using var scenario = new Scenario();
        var peers = new[] { 22, 23 }.Select(n => ClaimFixtures.Claim(ClaimFixtures.Job(n, "Frankfurt", WorkModes.Hybrid)) with
        {
            ClaimedAt = scenario.Target.ClaimedAt.AddMinutes(1),
            ClaimId = $"00000000-0000-0000-0000-{n:000000000000}"
        }).ToArray();
        scenario.Backend.Assignments.RemoveRange(1, 2);
        foreach (var peer in peers) scenario.AddHeld(peer, "automatic");
        var second = ClaimFixtures.Job(2, "Berlin", WorkModes.Hybrid);
        scenario.Backend.Pool.Add(second.Id, second);
        Assert.Equal(1, await scenario.RunAsync());
        Assert.Equal(peers[0].ClaimId, Assert.Single(scenario.Backend.Releases));
        Assert.Equal(scenario.Candidate.Id, Assert.Single(scenario.Backend.Submissions));
    }

    [Fact]
    public async Task Taken_candidate_restores_once_and_enforces_cooldown_across_restarts()
    {
        using var scenario = new Scenario();
        scenario.Backend.Submit = id =>
        {
            if (id == scenario.Candidate.Id) return Task.FromResult(new ClaimResult(ClaimOutcome.Rejected, Code: "claim_http_409"));
            var restored = ClaimFixtures.Claim(scenario.Target.Job, "https://app.instaffo.com/l/restored");
            scenario.Backend.Assignments.Add(restored);
            return Task.FromResult(new ClaimResult(ClaimOutcome.Confirmed, restored));
        };
        await scenario.RunAsync();
        await scenario.RunAsync();
        Assert.Equal([scenario.Candidate.Id, scenario.Target.Job.Id], scenario.Backend.Submissions);
        Assert.Single(scenario.Backend.Releases);
        Assert.Null(scenario.Db.Claims.PendingReplacement());
        Assert.Equal(5, scenario.Backend.Assignments.Count);
        Assert.Equal(Scenario.OriginalUrl, Assert.Single(scenario.Db.Claims.History("inactive").Jobs).AffiliateUrl);
        Assert.Equal("https://app.instaffo.com/l/restored", Assert.Single(scenario.Db.Claims.History("active", scenario.Target.Job.Company).Jobs).AffiliateUrl);
    }

    [Fact]
    public async Task Manual_claim_that_fills_the_released_slot_prevents_another_submission()
    {
        using var scenario = new Scenario();
        scenario.Backend.Release = _ =>
        {
            scenario.Backend.Assignments.Remove(scenario.Target);
            scenario.Backend.Assignments.Add(ClaimFixtures.Claim(ClaimFixtures.Job(50)));
            return Task.FromResult(new ReleaseResult(ClaimOutcome.Confirmed));
        };
        await scenario.RunAsync();
        Assert.Single(scenario.Backend.Releases);
        Assert.Empty(scenario.Backend.Submissions);
        Assert.Equal(5, scenario.Backend.Assignments.Count);
        Assert.Null(scenario.Db.Claims.PendingReplacement());
    }

    [Fact]
    public async Task Failed_restoration_leaves_slot_open_for_normal_claiming_on_next_cycle()
    {
        using var scenario = new Scenario();
        var other = ClaimFixtures.Job(2) with { Title = "UX Designer" };
        scenario.Backend.Pool.Add(other.Id, other);
        scenario.Backend.Submit = id =>
        {
            scenario.Backend.Pool.Remove(id);
            return Task.FromResult(new ClaimResult(ClaimOutcome.Rejected, Code: "claim_http_404"));
        };
        await scenario.RunAsync();
        Assert.Equal([scenario.Candidate.Id, scenario.Target.Job.Id], scenario.Backend.Submissions);
        Assert.Equal(4, scenario.Backend.Assignments.Count);
        Assert.Null(scenario.Db.Claims.PendingReplacement());
        scenario.Backend.Submit = null;
        await scenario.RunAsync();
        Assert.Equal(other.Id, scenario.Backend.Submissions.Last());
        Assert.Single(scenario.Backend.Releases);
        Assert.Equal(5, scenario.Backend.Assignments.Count);
    }

    [Fact]
    public async Task Incomplete_sync_after_release_keeps_history_active_and_prevents_claim_until_confirmed()
    {
        using var scenario = new Scenario();
        scenario.Backend.Release = _ =>
        {
            scenario.Backend.Assignments.Remove(scenario.Target);
            scenario.Backend.Incomplete = true;
            return Task.FromResult(new ReleaseResult(ClaimOutcome.Confirmed));
        };
        await scenario.RunAsync();
        Assert.Empty(scenario.Backend.Submissions);
        Assert.Equal(ReplacementPhase.ReleasePending, scenario.Db.Claims.PendingReplacement()!.Phase);
        Assert.Single(scenario.Db.Claims.History("active", scenario.Target.Job.Company).Jobs);
        scenario.Backend.Incomplete = false;
        await scenario.RunAsync();
        Assert.Single(scenario.Backend.Releases);
        Assert.Single(scenario.Backend.Submissions);
        Assert.Single(scenario.Db.Claims.History("inactive", scenario.Target.Job.Company).Jobs);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Release_timeout_with_held_assignment_pauses_until_operator_or_sync_resolves(bool releasedEventually)
    {
        using var scenario = new Scenario();
        scenario.Backend.Release = _ => throw new TimeoutException();
        await scenario.RunAsync();
        await scenario.RunAsync();
        var pending = Assert.IsType<ClaimReplacement>(scenario.Db.Claims.PendingReplacement());
        Assert.Equal(ReplacementPhase.ReleasePending, pending.Phase);
        Assert.Empty(scenario.Backend.Submissions);
        await using (var host = await ClaimTestHost.StartAsync(scenario.Db))
        {
            using var http = new HttpClient();
            Assert.Contains(pending.Id, await http.GetStringAsync(host.Address + "/claimed-jobs"));
        }
        if (releasedEventually) scenario.Backend.Assignments.Remove(scenario.Target);
        else Assert.True(scenario.Db.Claims.ResolveReleaseNotApplied(pending.Id, ClaimDatabase.Now));
        await scenario.RunAsync();
        Assert.Single(scenario.Backend.Releases);
        Assert.Equal(releasedEventually ? 1 : 0, scenario.Backend.Submissions.Count);
        Assert.Null(scenario.Db.Claims.PendingReplacement());
    }

    [Theory]
    [InlineData(ReplacementPhase.ReleasePending)]
    [InlineData(ReplacementPhase.Released)]
    [InlineData(ReplacementPhase.ClaimPending)]
    [InlineData(ReplacementPhase.RestoreNeeded)]
    [InlineData(ReplacementPhase.RestorePending)]
    public async Task Restart_reconciles_each_persisted_phase_without_resending_a_recorded_request(ReplacementPhase phase)
    {
        using var scenario = new Scenario();
        var journal = scenario.Db.Claims.BeginReplacement(scenario.Target, scenario.Candidate, ClaimDatabase.Now);
        scenario.Backend.Assignments.Remove(scenario.Target);
        if (phase != ReplacementPhase.ReleasePending)
            journal = scenario.Db.Claims.AdvanceReplacement(journal, ReplacementPhase.Released, ClaimDatabase.Now);
        if (phase == ReplacementPhase.ClaimPending)
            scenario.Db.Claims.BeginAttempt(scenario.Candidate, ClaimDatabase.Now, journal);
        if (phase is ReplacementPhase.RestoreNeeded or ReplacementPhase.RestorePending)
        {
            journal = scenario.Db.Claims.AdvanceReplacement(journal, ReplacementPhase.RestoreNeeded, ClaimDatabase.Now);
            if (phase == ReplacementPhase.RestorePending)
                scenario.Db.Claims.BeginAttempt(scenario.Target.Job, ClaimDatabase.Now, journal);
        }

        await scenario.RunAsync();
        Assert.Empty(scenario.Backend.Releases);
        if (phase is ReplacementPhase.ClaimPending or ReplacementPhase.RestorePending)
        {
            Assert.Empty(scenario.Backend.Submissions);
            var expectedJob = phase == ReplacementPhase.ClaimPending ? scenario.Candidate : scenario.Target.Job;
            var pending = Assert.IsType<ClaimReplacement>(scenario.Db.Claims.PendingReplacement());
            Assert.Equal(phase, pending.Phase);
            Assert.Equal(expectedJob.Id, Assert.Single(scenario.Db.Claims.Unresolved()).Job.Id);
            scenario.Backend.Assignments.Add(ClaimFixtures.Claim(expectedJob));
            await scenario.RunAsync();
            Assert.Empty(scenario.Backend.Submissions);
        }
        else
            Assert.Equal(phase == ReplacementPhase.RestoreNeeded ? scenario.Target.Job.Id : scenario.Candidate.Id,
                Assert.Single(scenario.Backend.Submissions));
        Assert.Null(scenario.Db.Claims.PendingReplacement());
    }

    [Fact]
    public async Task Restart_completes_replacement_when_the_candidate_is_already_saved()
    {
        using var scenario = new Scenario();
        var journal = scenario.Db.Claims.BeginReplacement(scenario.Target, scenario.Candidate, ClaimDatabase.Now);
        scenario.Backend.Assignments.Remove(scenario.Target);
        scenario.Db.Claims.AdvanceReplacement(journal, ReplacementPhase.Released, ClaimDatabase.Now);
        var current = await scenario.Backend.ReadPoolAsync(default);
        scenario.Db.Pool.Apply(current, ClaimDatabase.Now);

        await scenario.RunAsync();
        Assert.Empty(scenario.Backend.Releases);
        Assert.Equal(scenario.Candidate.Id, Assert.Single(scenario.Backend.Submissions));
        Assert.Null(scenario.Db.Claims.PendingReplacement());
    }

    [Fact]
    public async Task Timeout_submitting_new_claim_only_restores_after_operator_confirms_it_did_not_apply()
    {
        using var scenario = new Scenario();
        scenario.Backend.Submit = _ => throw new TimeoutException();
        await scenario.RunAsync();
        var pending = Assert.IsType<ClaimReplacement>(scenario.Db.Claims.PendingReplacement());
        Assert.Equal(ReplacementPhase.ClaimPending, pending.Phase);
        await scenario.RunAsync();
        Assert.Equal(scenario.Candidate.Id, Assert.Single(scenario.Backend.Submissions));
        Assert.True(scenario.Db.Claims.ResolveNotApplied(pending.AttemptId!));
        scenario.Backend.Submit = null;
        await scenario.RunAsync();
        Assert.Equal([scenario.Candidate.Id, scenario.Target.Job.Id], scenario.Backend.Submissions);
        Assert.Single(scenario.Backend.Releases);
        Assert.Null(scenario.Db.Claims.PendingReplacement());
    }

    [Fact]
    public void Version_two_upgrade_keeps_existing_claims_and_notifications()
    {
        using var scenario = new Scenario();
        using (var connection = new SqliteConnection($"Data Source={scenario.Db.Path}"))
        {
            connection.Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "DROP TABLE claim_replacements; PRAGMA user_version=2;";
            cmd.ExecuteNonQuery();
        }
        scenario.Db.Pool.Initialize();
        scenario.Db.Pool.Initialize();
        Assert.Null(scenario.Db.Claims.PendingReplacement());
        Assert.Equal(Scenario.OriginalUrl, Assert.Single(scenario.Db.Claims.History("active", scenario.Target.Job.Company).Jobs).AffiliateUrl);
        Assert.Contains(scenario.Db.Claims.Due(ClaimDatabase.Now, 25), n => n.Claim?.AffiliateUrl == Scenario.OriginalUrl);
    }

    private sealed class Scenario : IDisposable
    {
        public const string OriginalUrl = "https://app.instaffo.com/l/ExactCase?x=a%2Fb&z=a+b#saved";
        public ClaimDatabase Db { get; } = new();
        public FakeInstaffo Backend { get; } = new();
        public Job Candidate { get; } = ClaimFixtures.Job(1) with { Company = "Replacement Candidate" };
        public SourceClaim Target { get; }

        public Scenario(string origin = "automatic", bool saveLink = true)
        {
            Target = ClaimFixtures.Claim(ClaimFixtures.Job(10, "Frankfurt", WorkModes.Hybrid), OriginalUrl) with
            { AffiliateUrl = saveLink ? OriginalUrl : null };
            AddHeld(Target, origin);
            for (var n = 11; n <= 14; n++)
                AddHeld(ClaimFixtures.Claim(ClaimFixtures.Job(n)), "automatic");
            Backend.Pool.Add(Candidate.Id, Candidate);
        }

        public void AddHeld(SourceClaim held, string origin)
        {
            Backend.Assignments.Add(held);
            Backend.Pool.Add(held.Job.Id, held.Job);
            if (origin == "automatic")
                Db.Claims.Confirm(Db.Claims.BeginAttempt(held.Job, ClaimDatabase.Now), held, ClaimDatabase.Now);
            else if (origin == "reconciled")
                Db.Claims.BeginAttempt(held.Job, ClaimDatabase.Now);
            Db.Claims.ApplyAssignments(new(Backend.Assignments.ToArray(), true), ClaimDatabase.Now);
        }

        public ClaimCoordinator Coordinator(bool enabled = true, bool claimEnabled = true, bool dryRun = false) => new(
            Backend, Db.Claims, new() { AutoClaimEnabled = claimEnabled, AutoReplaceEnabled = enabled, DryRun = dryRun },
            NullLogger<ClaimCoordinator>.Instance, new Clock());

        public async Task<int> RunAsync() =>
            await Coordinator().FillSlotsAsync(await Backend.ReadPoolAsync(default), default, Backend.ReadPoolAsync);

        public void Dispose() => Db.Dispose();
        private sealed class Clock : TimeProvider { public override DateTimeOffset GetUtcNow() => ClaimDatabase.Now; }
    }
}
