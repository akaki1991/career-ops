using System.Text.Json;
using Instaffo.Monitor;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Instaffo.Monitor.Tests;

public sealed class ClaimTests
{
    [Theory]
    [InlineData("Berlin", "DE", WorkModes.Remote, true)]
    [InlineData("München", "DE", WorkModes.Hybrid, false)]
    [InlineData("Munich", "DE", WorkModes.OnSite, false)]
    [InlineData("MÜNCHEN", "de", WorkModes.Hybrid, false)]
    [InlineData("Frankfurt am Main", "DE", WorkModes.Hybrid, false)]
    [InlineData("Frankfurt", "DE", WorkModes.Hybrid, false)]
    [InlineData("Frankfurt (Oder)", "DE", WorkModes.Hybrid, false)]
    [InlineData("New York", "US", WorkModes.Remote, true)]
    [InlineData("Berlin", "US", WorkModes.Hybrid, false)]
    [InlineData("Hamburg", "DE", WorkModes.Remote, true)]
    [InlineData("Berlin region", "DE", WorkModes.Hybrid, false)]
    [InlineData("Garching bei München", "DE", WorkModes.Hybrid, false)]
    [InlineData("", "DE", WorkModes.Remote, true)]
    [InlineData("Berlin", "DE", WorkModes.None, false)]
    public void Incoming_claims_require_a_remote_option_and_ignore_location(string city, string country, WorkModes mode, bool expected) =>
        Assert.Equal(expected, ClaimPolicy.Priority(ClaimFixtures.Job(1, city, mode, country)).HasValue);

    [Fact]
    public void Best_qualifying_mode_and_city_win_for_a_job_with_multiple_options()
    {
        var job = ClaimFixtures.Job(1, "Hamburg", WorkModes.Remote | WorkModes.Hybrid) with
        { SourceLocations = [new("Frankfurt am Main", "DE", "Deutschland"), new("München", "DE", "Germany"), new("Berlin", null, "Deutschland")] };
        Assert.Equal((1, 1, 0, 0, 2), ClaimPolicy.Priority(job));
        Assert.Equal((1, 1, 0, 0, 2), ClaimPolicy.Priority(job with { SourceRemoteType = "worldwide", SourceLocations = [] }));
        Assert.Equal((1, 1, 0, 0, 2), ClaimPolicy.Priority(job with { SourceRemoteType = null, SourceLocations = [] }));
        Assert.Equal((2, 1, 1, 0, 2), ClaimPolicy.HeldPriority(job with { WorkModes = WorkModes.Hybrid }));
        Assert.Null(ClaimPolicy.HeldPriority(job with { WorkModes = WorkModes.Hybrid, SourceLocations = [] }));
    }

    [Fact]
    public async Task Submits_english_compatible_remote_jobs_first_then_compares_category()
    {
        using var db = new ClaimDatabase(); var client = new FakeInstaffo();
        var bilingualRemote = ClaimFixtures.Job(1) with { SourceRemoteType = "eu_only", SourceLanguages = [new("English", true), new("Deutsch", true)] };
        var hybrid = ClaimFixtures.Job(2, modes: WorkModes.Hybrid) with { SourceLanguages = [new("Englisch", true), new("Deutsch", false)] };
        var remoteSales = ClaimFixtures.Job(3, "New York", countryCode: "US") with { SourceLanguages = [new("English", true)], SourceCategories = ["sales"] };
        var euRemote = ClaimFixtures.Job(4) with { SourceRemoteType = "eu_only", SourceLocations = [], SourceLanguages = [new("English", true)] };
        var onsite = ClaimFixtures.Job(5, modes: WorkModes.OnSite);
        var snapshot = client.AddPool(onsite, bilingualRemote, hybrid, remoteSales, euRemote);
        Assert.Equal(3, await db.Coordinator(client).FillSlotsAsync(snapshot, default));
        Assert.Equal(new[] { remoteSales.Id, euRemote.Id, bilingualRemote.Id }, client.Submissions);
    }

    [Fact]
    public async Task Submits_all_remote_categories_and_keeps_existing_category_preferences()
    {
        using var db = new ClaimDatabase();
        var client = new FakeInstaffo();
        var other = ClaimFixtures.Job(1) with { Title = "UX Designer" };
        var developer = ClaimFixtures.Job(2) with { Title = "Softwareentwickler:in" };
        var ai = ClaimFixtures.Job(3) with { Title = "AI Software Engineer" };
        var sales = ClaimFixtures.Job(4) with { Title = "Sales Manager for AI", SourceCategories = ["sales"] };
        var snapshot = client.AddPool(other, developer, ai, sales);
        Assert.Equal(4, await db.Coordinator(client).FillSlotsAsync(snapshot, default));
        Assert.Equal(new[] { sales.Id, ai.Id, developer.Id, other.Id }, client.Submissions);
    }

    [Fact]
    public async Task Skips_sap_in_any_language_and_allows_incidental_sap_skills()
    {
        using var db = new ClaimDatabase();
        var client = new FakeInstaffo();
        var englishSap = ClaimFixtures.Job(1) with
        {
            Title = "Software Engineer, SAP Fiori",
            SourceLanguages = [new("Englisch", true), new("Deutsch", false)]
        };
        var bilingualSap = ClaimFixtures.Job(2) with
        {
            Title = "Software Engineer, ABAP",
            SourceLanguages = [new("English", true), new("German", true)]
        };
        var noLanguageSap = ClaimFixtures.Job(3) with { Title = "SAP Software Engineer" };
        var optionalEnglishSap = ClaimFixtures.Job(4) with
        {
            SourceCategories = ["sap-consulting"],
            SourceLanguages = [new("English", false)]
        };
        var fallback = ClaimFixtures.Job(5) with
        {
            Skills = "Familiarity with SAP",
            SourceLanguages = [new("German", true)]
        };

        var snapshot = client.AddPool(fallback, bilingualSap, noLanguageSap, optionalEnglishSap, englishSap);
        Assert.Equal(1, await db.Coordinator(client).FillSlotsAsync(snapshot, default));
        Assert.Equal(fallback.Id, Assert.Single(client.Submissions));
        Assert.Single(client.Assignments);
    }

    [Theory]
    [InlineData("SAP Consultant", "sap-consulting", false)]
    [InlineData("SAPUI5 Developer", "software-engineering", false)]
    [InlineData("ABAP Consultant", "consulting", false)]
    [InlineData("Fiori Consultant", "consulting", false)]
    [InlineData("S/4HANA Consultant", "consulting", false)]
    [InlineData("Account Manager", "sales", true)]
    [InlineData("Office Assistant", "", true)]
    public async Task Excludes_sap_from_existing_and_new_pool_records(string title, string category, bool eligible)
    {
        using var db = new ClaimDatabase();
        var client = new FakeInstaffo();
        var saved = ClaimFixtures.Job(1) with { Title = title, SourceCategories = [category] };
        var fresh = saved with { Id = ClaimFixtures.Job(2).Id, Url = ClaimFixtures.Job(2).Url };
        db.Pool.Apply(new([saved], true), ClaimDatabase.Now);
        var snapshot = client.AddPool(saved, fresh);

        Assert.Equal(eligible ? 2 : 0, await db.Coordinator(client).FillSlotsAsync(snapshot, default));
        Assert.Equal(eligible ? new[] { saved.Id, fresh.Id } : [], client.Submissions);
        Assert.Equal(eligible ? 2 : 0, db.Claims.History("active").Jobs.Count);
    }

    [Fact]
    public async Task Saved_and_reposted_pool_jobs_are_eligible_after_restart_unless_previously_claimed()
    {
        using var db = new ClaimDatabase(establishBaseline: false);
        var client = new FakeInstaffo();
        var historic = ClaimFixtures.Job(1);
        var saved = ClaimFixtures.Job(2);
        var fresh = ClaimFixtures.Job(3) with { Title = "UX Designer" };
        var savedLater = ClaimFixtures.Job(4) with { SourceLanguages = [new("English", true)] };
        db.Pool.Apply(new([historic], false), ClaimDatabase.Now.AddMinutes(-2));
        Assert.Null(db.Pool.ClaimBaseline());
        var first = client.AddPool(historic, saved);
        db.Pool.Apply(first, ClaimDatabase.Now.AddMinutes(-1));
        db.Claims.ApplyAssignments(new([ClaimFixtures.Claim(historic)], true), ClaimDatabase.Now.AddMinutes(-1));
        db.Claims.ApplyAssignments(new([], true), ClaimDatabase.Now);
        db.Pool.Apply(new([saved, savedLater], true), ClaimDatabase.Now);
        client.AddPool(fresh, savedLater);
        var current = new Snapshot([historic with { Title = "Reposted role" }, saved, fresh, savedLater], true);
        var reopened = new JobStore(db.Path);
        reopened.Initialize();
        Assert.Equal(ClaimDatabase.Now.AddMinutes(-1), reopened.ClaimBaseline());
        var coordinator = new ClaimCoordinator(client, db.Claims, new() { AutoClaimEnabled = true },
            NullLogger<ClaimCoordinator>.Instance);
        Assert.Equal(3, await coordinator.FillSlotsAsync(current, default));
        Assert.Equal(new[] { savedLater.Id, saved.Id, fresh.Id }, client.Submissions);
    }

    [Theory]
    [InlineData("Developer", true, 2)]
    [InlineData("Developer", false, null)]
    [InlineData("QA Software Engineer", true, null)]
    [InlineData("Engineering Manager", true, null)]
    [InlineData("Data Analyst", false, null)]
    [InlineData("Machine Learning Engineer", false, 1)]
    [InlineData("KI-Entwickler", false, 1)]
    [InlineData("Backend Developer", false, 2)]
    public void Category_matches_explicit_roles(string title, bool softwareCategory, int? expected) =>
        Assert.Equal(expected ?? 3, ClaimPolicy.Priority(ClaimFixtures.Job(1) with
        { Title = title, SourceCategories = softwareCategory ? ["software-engineering"] : [] })?.Category);

    [Fact]
    public async Task Exact_priority_ties_between_unsaved_jobs_use_uuid()
    {
        using var db = new ClaimDatabase();
        var client = new FakeInstaffo();
        var higherId = ClaimFixtures.Job(2);
        var lowerId = ClaimFixtures.Job(1);
        var snapshot = client.AddPool(higherId, lowerId);
        Assert.Equal(2, await db.Coordinator(client).FillSlotsAsync(snapshot, default));
        Assert.Equal(new[] { lowerId.Id, higherId.Id }, client.Submissions);
    }

    [Theory]
    [InlineData(0, 5)] [InlineData(1, 4)] [InlineData(4, 1)] [InlineData(5, 0)] [InlineData(6, 0)]
    public async Task Counts_all_manual_assignments_including_jobs_outside_target_cities(int occupied, int expected)
    {
        using var db = new ClaimDatabase(); var client = new FakeInstaffo();
        client.Assignments.AddRange(Enumerable.Range(100, occupied).Select(n => ClaimFixtures.Claim(ClaimFixtures.Job(n, "Hamburg"))));
        var snapshot = client.AddPool(Enumerable.Range(1, 8).Select(n => ClaimFixtures.Job(n)).ToArray());
        Assert.Equal(expected, await db.Coordinator(client).FillSlotsAsync(snapshot, default));
        Assert.Equal(expected, client.Submissions.Count);
    }

    [Fact]
    public async Task Acceptance_five_claims_one_leaves_history_keeps_exact_link_and_fills_one_slot()
    {
        using var db = new ClaimDatabase(); var client = new FakeInstaffo();
        const string exact = "https://app.instaffo.com/l/Original?utm_content=a%2Fb&x=a+b#saved";
        var removed = ClaimFixtures.Claim(ClaimFixtures.Job(100) with { Company = "Departed & Partners" }, exact);
        client.Assignments.Add(removed);
        client.Assignments.AddRange(Enumerable.Range(101, 4).Select(n => ClaimFixtures.Claim(ClaimFixtures.Job(n, "Hamburg"))));
        var coordinator = db.Coordinator(client);
        Assert.True(await coordinator.SynchronizeAsync(default));
        Assert.Equal(5, db.Claims.SyncState().AssignmentCount);
        client.Assignments.Remove(removed);
        Assert.True(await coordinator.SynchronizeAsync(default));
        Assert.Equal(4, db.Claims.SyncState().AssignmentCount);
        var saved = Assert.Single(db.Claims.History("inactive", "departed").Jobs);
        Assert.Equal(exact, saved.AffiliateUrl); Assert.Equal(removed.ClaimedAt, saved.ClaimedAt);
        var replacement = ClaimFixtures.Job(1, "München");
        Assert.Equal(1, await coordinator.FillSlotsAsync(client.AddPool(ClaimFixtures.Job(2, modes: WorkModes.Hybrid), replacement), default));
        Assert.Equal(replacement.Id, Assert.Single(client.Submissions));
        Assert.Equal(5, db.Claims.SyncState().AssignmentCount);
        Assert.Equal(exact, Assert.Single(new ClaimStore(db.Path).History("inactive", "Departed").Jobs).AffiliateUrl);
    }

    [Fact]
    public void Incomplete_sync_and_pool_disappearance_do_not_remove_claims()
    {
        using var db = new ClaimDatabase(); var claim = ClaimFixtures.Claim(ClaimFixtures.Job(1));
        db.Claims.ApplyAssignments(new([claim], true), ClaimDatabase.Now);
        Assert.Throws<SourceException>(() => db.Claims.ApplyAssignments(new([], false), ClaimDatabase.Now.AddMinutes(1)));
        db.Pool.Apply(new([], true), ClaimDatabase.Now.AddMinutes(2));
        Assert.True(Assert.Single(db.Claims.History().Jobs).Active);
        Assert.Equal(ClaimDatabase.Now, db.Claims.SyncState().LastSuccess);
    }

    [Fact]
    public async Task Failed_assignment_sync_blocks_claims_and_keeps_status_stale()
    {
        using var db = new ClaimDatabase(); var client = new FakeInstaffo();
        var current = ClaimFixtures.Claim(ClaimFixtures.Job(100)); client.Assignments.Add(current);
        var coordinator = db.Coordinator(client); await coordinator.SynchronizeAsync(default);
        client.ReadError = new SourceException("source_http_503");
        Assert.Equal(0, await coordinator.FillSlotsAsync(client.AddPool(ClaimFixtures.Job(1)), default));
        Assert.Empty(client.Submissions); Assert.True(Assert.Single(db.Claims.History().Jobs).Active);
        Assert.Equal("source_http_503", db.Claims.SyncState().LastError);
    }

    [Fact]
    public async Task Manual_claim_racing_with_capacity_check_prevents_overfilling()
    {
        using var db = new ClaimDatabase(); var client = new FakeInstaffo();
        client.Assignments.AddRange(Enumerable.Range(100, 3).Select(n => ClaimFixtures.Claim(ClaimFixtures.Job(n))));
        client.BeforeRead = count => { if (count == 2) client.Assignments.Add(ClaimFixtures.Claim(ClaimFixtures.Job(200))); };
        Assert.Equal(1, await db.Coordinator(client).FillSlotsAsync(client.AddPool(ClaimFixtures.Job(1), ClaimFixtures.Job(2)), default));
        Assert.Single(client.Submissions); Assert.Equal(5, client.Assignments.Count);
    }

    [Fact]
    public async Task Competing_sourcer_rejection_tries_next_ranked_job()
    {
        using var db = new ClaimDatabase(); var client = new FakeInstaffo();
        var first = ClaimFixtures.Job(1); var second = ClaimFixtures.Job(2);
        client.Assignments.AddRange(Enumerable.Range(100, 4).Select(n => ClaimFixtures.Claim(ClaimFixtures.Job(n))));
        client.Submit = id =>
        {
            if (id == first.Id) return Task.FromResult(new ClaimResult(ClaimOutcome.Rejected, Code: "claim_http_409"));
            var claim = ClaimFixtures.Claim(second); client.Assignments.Add(claim);
            return Task.FromResult(new ClaimResult(ClaimOutcome.Confirmed, claim));
        };
        Assert.Equal(1, await db.Coordinator(client).FillSlotsAsync(client.AddPool(second, first), default));
        Assert.Equal(new[] { first.Id, second.Id }, client.Submissions);
        Assert.Empty(db.Claims.Unresolved());
    }

    [Fact]
    public async Task Timeout_after_server_success_is_reconciled_without_another_submission()
    {
        using var db = new ClaimDatabase(); var client = new FakeInstaffo(); var job = ClaimFixtures.Job(1);
        client.Submit = id => { client.Assignments.Add(ClaimFixtures.Claim(job)); return Task.FromResult(new ClaimResult(ClaimOutcome.Uncertain, Code: "timeout")); };
        var coordinator = db.Coordinator(client); var snapshot = client.AddPool(job);
        Assert.Equal(0, await coordinator.FillSlotsAsync(snapshot, default));
        Assert.Empty(db.Claims.Unresolved()); Assert.Single(db.Claims.History().Jobs);
        Assert.Equal(NotificationKind.ClaimSaved, Assert.Single(db.Claims.Due(ClaimDatabase.Now.AddMinutes(3), 25)).Kind);
        Assert.Equal(0, await coordinator.FillSlotsAsync(snapshot, default)); Assert.Single(client.Submissions);
    }

    [Fact]
    public async Task Unconfirmed_timeout_survives_restart_and_pauses_all_further_claims()
    {
        using var db = new ClaimDatabase(); var client = new FakeInstaffo();
        client.Submit = _ => Task.FromResult(new ClaimResult(ClaimOutcome.Uncertain, Code: "timeout"));
        var snapshot = client.AddPool(ClaimFixtures.Job(1), ClaimFixtures.Job(2));
        await db.Coordinator(client).FillSlotsAsync(snapshot, default);
        var reopened = new ClaimStore(db.Path);
        var attempt = Assert.Single(reopened.Unresolved());
        Assert.Equal(0, await db.Coordinator(client).FillSlotsAsync(snapshot, default));
        Assert.Single(client.Submissions);
        Assert.Empty(reopened.Due(ClaimDatabase.Now.AddSeconds(119), 25));
        var alert = Assert.Single(reopened.Due(ClaimDatabase.Now.AddMinutes(2), 25)); Assert.Equal(NotificationKind.ClaimAttention, alert.Kind);
        await db.Coordinator(client).SynchronizeAsync(default);
        Assert.Single(reopened.Due(ClaimDatabase.Now.AddMinutes(2), 25));
        Assert.True(reopened.ResolveNotApplied(attempt.AttemptId)); Assert.Empty(reopened.Unresolved());
    }

    [Fact]
    public async Task Crash_after_submission_before_saving_response_recovers_on_startup()
    {
        using var db = new ClaimDatabase(); var client = new FakeInstaffo(); var job = ClaimFixtures.Job(1);
        db.Claims.BeginAttempt(job, ClaimDatabase.Now);
        client.Assignments.Add(ClaimFixtures.Claim(job));
        await db.Coordinator(client).SynchronizeAsync(default);
        Assert.Empty(db.Claims.Unresolved()); Assert.Empty(client.Submissions);
        Assert.Equal("reconciled", Assert.Single(db.Claims.History().Jobs).Origin);
    }

    [Fact]
    public async Task Previously_saved_jobs_are_never_automatically_reclaimed()
    {
        using var db = new ClaimDatabase(); var client = new FakeInstaffo(); var job = ClaimFixtures.Job(1);
        db.Claims.ApplyAssignments(new([ClaimFixtures.Claim(job)], true), ClaimDatabase.Now);
        db.Claims.ApplyAssignments(new([], true), ClaimDatabase.Now.AddMinutes(1));
        Assert.Equal(0, await db.Coordinator(client).FillSlotsAsync(client.AddPool(job), default)); Assert.Empty(client.Submissions);
    }

    [Fact]
    public async Task Disabled_and_dry_run_modes_never_submit_claims()
    {
        using var db = new ClaimDatabase(); var client = new FakeInstaffo(); var snapshot = client.AddPool(ClaimFixtures.Job(1));
        Assert.Equal(0, await db.Coordinator(client, false).FillSlotsAsync(snapshot, default));
        var dry = new ClaimCoordinator(client, db.Claims, new() { AutoClaimEnabled = true, DryRun = true }, NullLogger<ClaimCoordinator>.Instance);
        Assert.Equal(0, await dry.FillSlotsAsync(snapshot, default)); Assert.Empty(client.Submissions);
        await using var adapter = new PlaywrightJobSource(new() { AutoClaimEnabled = false }, NullLogger<PlaywrightJobSource>.Instance);
        Assert.Equal(ClaimOutcome.Rejected, (await adapter.ClaimAsync(snapshot.Jobs[0].Id, default)).Outcome);
    }

    [Fact]
    public async Task Overlapping_fill_requests_submit_only_one_claim_at_a_time()
    {
        using var db = new ClaimDatabase(); var client = new FakeInstaffo();
        client.Assignments.AddRange(Enumerable.Range(100, 4).Select(n => ClaimFixtures.Claim(ClaimFixtures.Job(n))));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var job = ClaimFixtures.Job(1);
        client.Submit = async _ =>
        {
            entered.SetResult(); await release.Task;
            var claim = ClaimFixtures.Claim(job); client.Assignments.Add(claim); return new(ClaimOutcome.Confirmed, claim);
        };
        var coordinator = db.Coordinator(client); var snapshot = client.AddPool(job);
        var first = coordinator.FillSlotsAsync(snapshot, default); await entered.Task;
        Assert.Equal(0, await coordinator.FillSlotsAsync(snapshot, default)); release.SetResult();
        Assert.Equal(1, await first); Assert.Single(client.Submissions);
    }

    [Fact]
    public void Original_affiliate_url_and_metadata_are_not_overwritten_and_notifications_are_deduplicated()
    {
        using var db = new ClaimDatabase(); var original = ClaimFixtures.Claim(ClaimFixtures.Job(1));
        db.Claims.ApplyAssignments(new([original], true), ClaimDatabase.Now);
        var queued = Assert.Single(db.Claims.Due(ClaimDatabase.Now, 25));
        db.Claims.MarkSent(queued, "discord-id", ClaimDatabase.Now);
        db.Claims.ApplyAssignments(new([original with { AffiliateUrl = "https://app.instaffo.com/l/replaced", Job = original.Job with { Title = "Changed" } }], true), ClaimDatabase.Now.AddDays(1));
        var saved = Assert.Single(db.Claims.History().Jobs);
        Assert.Equal(original.AffiliateUrl, saved.AffiliateUrl); Assert.Equal(original.Job.Title, saved.Job.Title);
        Assert.Equal("sent", saved.NotificationStatus); Assert.Empty(db.Claims.Due(ClaimDatabase.Now.AddDays(1), 25));
    }

    [Fact]
    public void Missing_link_never_uses_public_or_unassociated_archive_url_and_later_source_link_is_saved()
    {
        using var db = new ClaimDatabase(); var claim = ClaimFixtures.Claim(ClaimFixtures.Job(1)) with { AffiliateUrl = null };
        db.Claims.ApplyAssignments(new([claim], true), ClaimDatabase.Now);
        db.Claims.SaveArchive(new([new("candidate", claim.Job.Id, "https://app.instaffo.com/l/candidate", claim.Job.Url, ClaimDatabase.Now, claim.Job)], true), ClaimDatabase.Now);
        Assert.Null(Assert.Single(db.Claims.History().Jobs).AffiliateUrl); Assert.Empty(db.Claims.Due(ClaimDatabase.Now, 25));
        Assert.Single(db.Claims.RecoveryCandidates());
        db.Claims.ApplyAssignments(new([claim with { AffiliateUrl = "https://app.instaffo.com/l/confirmed" }], true), ClaimDatabase.Now);
        Assert.Equal("https://app.instaffo.com/l/confirmed", Assert.Single(db.Claims.Due(ClaimDatabase.Now, 25)).Claim!.AffiliateUrl);
    }

    [Fact]
    public void Manual_reclaim_creates_another_occurrence_without_losing_prior_link()
    {
        using var db = new ClaimDatabase(); var original = ClaimFixtures.Claim(ClaimFixtures.Job(1));
        db.Claims.ApplyAssignments(new([original], true), ClaimDatabase.Now);
        var later = original with { ClaimId = Guid.NewGuid().ToString(), AffiliateUrl = "https://app.instaffo.com/l/later", ClaimedAt = ClaimDatabase.Now };
        db.Claims.ApplyAssignments(new([later], true), ClaimDatabase.Now.AddMinutes(1));
        Assert.Equal(original.AffiliateUrl, Assert.Single(db.Claims.History("inactive").Jobs).AffiliateUrl);
        Assert.Equal(later.AffiliateUrl, Assert.Single(db.Claims.History("active").Jobs).AffiliateUrl);
    }

    [Fact]
    public void History_search_is_unicode_case_insensitive_and_applies_within_each_filter()
    {
        using var db = new ClaimDatabase(); var first = ClaimFixtures.Claim(ClaimFixtures.Job(1) with { Company = "MÜNCHEN Consulting" });
        var second = ClaimFixtures.Claim(ClaimFixtures.Job(2) with { Title = "Database Architect" });
        db.Claims.ApplyAssignments(new([first, second], true), ClaimDatabase.Now);
        db.Claims.ApplyAssignments(new([second], true), ClaimDatabase.Now.AddMinutes(1));
        Assert.Single(db.Claims.History("inactive", "münchen").Jobs); Assert.Empty(db.Claims.History("active", "münchen").Jobs);
        Assert.Single(db.Claims.History("all", "architect").Jobs); Assert.Equal(2, db.Claims.History().AllCount);
        Assert.Single(db.Claims.History("all", page: 999, pageSize: 1).Jobs);
    }

    [Fact]
    public void Migration_preserves_pool_outbox_and_rate_limit_state()
    {
        using var db = new ClaimDatabase(); var job = ClaimFixtures.Job(1);
        db.Pool.Apply(new([job], true), ClaimDatabase.Now); db.Pool.DelayDeliveryUntil(ClaimDatabase.Now.AddMinutes(5));
        using (var c = new SqliteConnection($"Data Source={db.Path}"))
        {
            c.Open(); using var cmd = c.CreateCommand();
            cmd.CommandText = "DROP TABLE claim_replacements; DROP TABLE claimed_jobs; DROP TABLE claim_attempts; DROP TABLE claim_outbox; DROP TABLE sourcing_link_archive; PRAGMA user_version=1;";
            cmd.ExecuteNonQuery();
        }
        db.Pool.Initialize(); db.Pool.Initialize();
        Assert.Equal(job.Title, db.Pool.Find(job.Id)!.Job.Title); Assert.Single(db.Pool.Due(ClaimDatabase.Now));
        Assert.Equal(ClaimDatabase.Now.AddMinutes(5), db.Pool.DeliveryNotBefore()); Assert.Empty(db.Claims.History().Jobs);
    }

    [Fact]
    public void Claim_notifications_contain_exact_link_and_persist_retries_independently_of_pool()
    {
        using var db = new ClaimDatabase(); var claim = ClaimFixtures.Claim(ClaimFixtures.Job(1), "https://app.instaffo.com/l/Exact?x=%2F&a=b+c");
        db.Claims.ApplyAssignments(new([claim], true), ClaimDatabase.Now);
        var item = Assert.Single(new CombinedNotificationStore(db.Pool, db.Claims).Due(ClaimDatabase.Now));
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(DiscordEmbed.Create(item)));
        var embed = json.RootElement.GetProperty("embeds")[0];
        Assert.Contains(claim.Job.Title, embed.GetProperty("title").GetString()); Assert.Equal(claim.AffiliateUrl, embed.GetProperty("url").GetString());
        db.Claims.Retry(item, ClaimDatabase.Now.AddSeconds(10), "http_500");
        Assert.Empty(db.Claims.Due(ClaimDatabase.Now, 25));
        var retried = Assert.Single(new ClaimStore(db.Path).Due(ClaimDatabase.Now.AddSeconds(10), 25)); Assert.Equal(1, retried.Attempts);
        db.Claims.MarkSent(retried, "message", ClaimDatabase.Now.AddSeconds(10)); Assert.Empty(db.Claims.Due(ClaimDatabase.Now.AddDays(1), 25));
    }
}
