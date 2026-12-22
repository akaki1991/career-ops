using System.Text.Json;
using Instaffo.Monitor;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Instaffo.Monitor.Tests;

public sealed class AccountTests
{
    [Theory]
    [InlineData("Munich", "München")]
    [InlineData("Hanover", "Hannover")]
    [InlineData("Garching", "Garching bei München")]
    [InlineData("Frankfurt", "Frankfurt am Main")]
    [InlineData("Cologne", "Köln")]
    [InlineData("Verden", "Verden (Aller)")]
    [InlineData("Ludwigshafen", "Ludwigshafen am Rhein")]
    [InlineData("Kempten", "Kempten (Allgäu)")]
    [InlineData("Oldenburg", "Oldenburg (Oldb)")]
    [InlineData("Hofheim", "Hofheim am Taunus")]
    [InlineData("Nuremberg", "Nürnberg")]
    [InlineData("Bad Homburg", "Bad Homburg vor der Höhe")]
    [InlineData("Singen", "Singen (Hohentwiel)")]
    [InlineData("Schwaig", "Schwaig bei Nürnberg")]
    public async Task Localized_locations_do_not_create_repeated_alerts_and_real_changes_are_delivered_once(string english, string german)
    {
        await using var fixture = new Accounts();
        var first = fixture.Runtime[0].Pool; var second = fixture.Runtime[1].Pool;
        var a = ClaimFixtures.Job(1) with { Location = english + ", Germany", SourceLocations = [new(english, "DE", "Germany")] };
        var b = a with { Location = german + ", Deutschland", SourceLocations = [new(german, "DE", "Deutschland")] };
        Assert.NotEqual(a.Fingerprint(), b.Fingerprint());
        Assert.Equal(a.NotificationForm().Fingerprint(), b.NotificationForm().Fingerprint());
        Assert.Equal(1, first.Apply(new([a], true), ClaimDatabase.Now));
        for (var cycle = 1; cycle <= 3; cycle++)
        {
            Assert.Equal(0, second.Apply(new([b], true), ClaimDatabase.Now.AddSeconds(cycle)));
            Assert.Equal(0, first.Apply(new([a], true), ClaimDatabase.Now.AddSeconds(cycle)));
        }
        a = a with { Salary = "90000 EUR" }; b = b with { Salary = "90000 EUR" };
        Assert.Equal(1, first.Apply(new([a], true), ClaimDatabase.Now.AddSeconds(10)));
        Assert.Equal(0, second.Apply(new([b], true), ClaimDatabase.Now.AddSeconds(10)));
    }

    [Fact]
    public void Repairs_only_localization_alerts_created_after_the_pre_account_backup()
    {
        using var db = new ClaimDatabase();
        var job = ClaimFixtures.Job(1, "Munich") with { Location = "Munich, Germany" };
        var localized = job with { Location = "München, Deutschland", SourceLocations = [new("München", "DE", "Deutschland")] };
        db.Pool.Apply(new([job], true), ClaimDatabase.Now);
        using (var original = new SqliteConnection($"Data Source={db.Path}"))
        using (var backup = new SqliteConnection($"Data Source={db.Path}.pre-accounts.db"))
        {
            original.Open(); backup.Open(); original.BackupDatabase(backup);
        }
        var secondary = new JobStore(db.Path, "secondary");
        secondary.Apply(new([localized], true), ClaimDatabase.Now);
        using (var connection = new SqliteConnection($"Data Source={db.Path}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO outbox(account_id,job_id,revision,kind,details_json,created_at,next_attempt)
                    VALUES('secondary',$job,2,'Changed',$json,$now,$now);
                DELETE FROM runtime_state WHERE key='localized_pool_fingerprint_v1';
                """;
            command.Parameters.AddWithValue("$job", job.Id);
            command.Parameters.AddWithValue("$json", JsonSerializer.Serialize(localized));
            command.Parameters.AddWithValue("$now", ClaimDatabase.Now.ToString("O"));
            command.ExecuteNonQuery();
        }
        db.Pool.Initialize();
        Assert.Single(db.Pool.Due(ClaimDatabase.Now.AddSeconds(1)));
        Assert.Empty(secondary.Due(ClaimDatabase.Now.AddSeconds(1)));
        Assert.Equal(0, db.Pool.Apply(new([job], true), ClaimDatabase.Now.AddSeconds(2)));
        Assert.Equal(0, secondary.Apply(new([localized], true), ClaimDatabase.Now.AddSeconds(2)));
        Assert.Equal(1, db.Pool.Apply(new([job with { Salary = "90000 EUR" }], true), ClaimDatabase.Now.AddSeconds(3)));
    }

    [Fact]
    public async Task Twelve_candidates_fill_exactly_ten_slots_across_two_accounts()
    {
        await using var fixture = new Accounts();
        var jobs = Enumerable.Range(1, 12).Select(n => ClaimFixtures.Job(n)).ToArray();
        fixture.Pool(0, jobs); fixture.Pool(1, jobs);
        Assert.Equal(10, await fixture.Router.RouteAsync(default));
        Assert.All(fixture.Backends, backend => Assert.Equal(5, backend.Assignments.Count));
        Assert.Equal(10, fixture.Backends.SelectMany(b => b.Submissions).Distinct().Count());
        Assert.Equal(jobs.Take(5).Select(j => j.Id), fixture.Backends[0].Submissions);
        Assert.Equal(jobs.Skip(5).Take(5).Select(j => j.Id), fixture.Backends[1].Submissions);
    }

    [Fact]
    public async Task Sales_first_order_fills_primary_before_secondary_without_duplicate_claims()
    {
        await using var fixture = new Accounts();
        fixture.Manual(0, 4); fixture.Manual(1, 4);
        var sales = SalesFallbackTests.Sales(3, WorkModes.OnSite, english: true);
        var ai = ClaimFixtures.Job(2) with { Title = "AI Engineer", SourceLanguages = sales.SourceLanguages };
        var developer = ClaimFixtures.Job(1) with { SourceLanguages = sales.SourceLanguages };
        fixture.Pool(0, developer, ai, sales); fixture.Pool(1, developer, ai, sales);
        Assert.Equal(2, await fixture.Router.RouteAsync(default));
        Assert.Equal(sales.Id, Assert.Single(fixture.Backends[0].Submissions));
        Assert.Equal(ai.Id, Assert.Single(fixture.Backends[1].Submissions));
        Assert.All(fixture.Backends, backend => Assert.Equal(5, backend.Assignments.Count));
    }

    [Fact]
    public async Task Both_full_replace_remote_non_sales_before_lower_arrangement_sales_on_other_account()
    {
        await using var fixture = new Accounts();
        fixture.Manual(0, 4); fixture.Manual(1, 4);
        var heldSales = SalesFallbackTests.Sales(500, WorkModes.OnSite, english: true);
        var heldRemote = ClaimFixtures.Job(600) with { Title = "AI Engineer", SourceLanguages = heldSales.SourceLanguages };
        fixture.Automatic(0, heldSales);
        var old = fixture.Automatic(1, heldRemote);
        var candidate = SalesFallbackTests.Sales(1, WorkModes.Hybrid, english: true);
        fixture.Pool(0, candidate); fixture.Pool(1, candidate);
        Assert.Equal(1, await fixture.Router.RouteAsync(default));
        Assert.Empty(fixture.Backends[0].Releases);
        Assert.Equal(old.ClaimId, Assert.Single(fixture.Backends[1].Releases));
        Assert.Equal(candidate.Id, Assert.Single(fixture.Backends[1].Submissions));
        Assert.Equal(old.AffiliateUrl, Assert.Single(fixture.Runtime[1].Claims.History("inactive").Jobs).AffiliateUrl);
    }

    [Theory]
    [InlineData(WorkModes.Hybrid)]
    [InlineData(WorkModes.OnSite)]
    public async Task Account_remote_candidates_rank_cached_sales_before_fresh_same_language_remote(WorkModes mode)
    {
        await using var fixture = new Accounts();
        fixture.Manual(0, 4);
        var sales = SalesFallbackTests.Sales(2, mode, english: true);
        var remote = ClaimFixtures.Job(1) with { SourceLanguages = sales.SourceLanguages };
        fixture.Pool(0, remote, sales);
        await fixture.Runtime[0].ReadRemoteAsync(default);
        Assert.Equal(1, await fixture.Router.RouteAsync(default));
        Assert.Equal(sales.Id, Assert.Single(fixture.Backends[0].Submissions));
    }

    [Fact]
    public async Task A_primary_slot_opening_during_routing_defers_secondary_and_returns_to_primary()
    {
        await using var fixture = new Accounts();
        fixture.Manual(0, 5);
        var job = ClaimFixtures.Job(1);
        fixture.Pool(0, job); fixture.Pool(1, job);
        fixture.Backends[1].BeforeRead = count => { if (count == 1) fixture.Backends[0].Assignments.RemoveAt(0); };
        Assert.Equal(0, await fixture.Router.RouteAsync(default));
        Assert.Empty(fixture.Backends[1].Submissions);
        Assert.Equal(1, await fixture.Router.RouteAsync(default));
        Assert.Equal(job.Id, Assert.Single(fixture.Backends[0].Submissions));
    }

    [Fact]
    public async Task Fills_primary_then_secondary_and_returns_to_primary_when_a_slot_opens()
    {
        await using var fixture = new Accounts();
        fixture.Manual(0, 4);
        var jobs = Enumerable.Range(1, 3).Select(n => ClaimFixtures.Job(n)).ToArray();
        fixture.Pool(0, jobs); fixture.Pool(1, jobs);
        Assert.Equal(3, await fixture.Router.RouteAsync(default));
        Assert.Equal(5, fixture.Backends[0].Assignments.Count);
        Assert.Equal(2, fixture.Backends[1].Assignments.Count);
        Assert.Equal(jobs[0].Id, Assert.Single(fixture.Backends[0].Submissions));
        Assert.Equal(new[] { jobs[1].Id, jobs[2].Id }, fixture.Backends[1].Submissions);
        fixture.Backends[0].Assignments.RemoveAt(0);
        var next = ClaimFixtures.Job(4);
        fixture.Pool(0, next); fixture.Pool(1, next);
        Assert.Equal(1, await fixture.Router.RouteAsync(default));
        Assert.Equal(next.Id, fixture.Backends[0].Submissions.Last());
        Assert.Equal(2, fixture.Backends[1].Submissions.Count);
        Assert.Equal(7, fixture.Database.Claims.History(allAccounts: true).ActiveCount);
    }

    [Fact]
    public async Task Previous_manual_claim_on_primary_is_excluded_on_secondary()
    {
        await using var fixture = new Accounts();
        fixture.Manual(0, 5);
        var old = ClaimFixtures.Job(1);
        fixture.Runtime[0].Claims.ApplyAssignments(new([ClaimFixtures.Claim(old)], true), ClaimDatabase.Now);
        fixture.Runtime[0].Claims.ApplyAssignments(new([], true), ClaimDatabase.Now.AddMinutes(1));
        var next = ClaimFixtures.Job(2);
        fixture.Pool(0, old);
        fixture.Pool(1, old, next);
        Assert.Equal(1, await fixture.Router.RouteAsync(default));
        Assert.Empty(fixture.Backends[0].Submissions);
        Assert.Equal(next.Id, Assert.Single(fixture.Backends[1].Submissions));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Both_full_replace_worst_feasible_account_and_preserve_account_specific_link(bool visibleOnSecondary)
    {
        await using var fixture = new Accounts();
        fixture.Manual(0, 4); fixture.Manual(1, 4);
        var primaryHeld = ClaimFixtures.Job(500) with { SourceLanguages = [new("English", true)] };
        var secondaryHeld = SalesFallbackTests.Sales(600, WorkModes.OnSite);
        fixture.Automatic(0, primaryHeld);
        var old = fixture.Automatic(1, secondaryHeld);
        var candidate = SalesFallbackTests.Sales(1, WorkModes.Remote, english: true);
        fixture.Pool(0, candidate);
        fixture.Pool(1, visibleOnSecondary ? [candidate] : []);
        Assert.Equal(1, await fixture.Router.RouteAsync(default));
        var chosen = visibleOnSecondary ? 1 : 0;
        Assert.Single(fixture.Backends[chosen].Releases);
        Assert.Empty(fixture.Backends[1 - chosen].Releases);
        Assert.Equal(candidate.Id, Assert.Single(fixture.Backends[chosen].Submissions));
        Assert.All(fixture.Backends, backend => Assert.Equal(5, backend.Assignments.Count));
        var notice = Assert.Single(fixture.Runtime[chosen].Claims.Due(DateTimeOffset.UtcNow, 25), n => n.JobId == candidate.Id);
        Assert.Equal(fixture.Runtime[chosen].Settings.AccountId, notice.AccountId);
        Assert.Equal(fixture.Runtime[chosen].Settings.AccountName, notice.Claim!.AccountName);
        if (visibleOnSecondary)
            Assert.Equal(old.AffiliateUrl, Assert.Single(fixture.Runtime[1].Claims.History("inactive", secondaryHeld.Company).Jobs).AffiliateUrl);
    }

    [Fact]
    public async Task Uncertain_primary_submission_blocks_secondary_until_reconciled_without_resubmitting()
    {
        await using var fixture = new Accounts();
        fixture.Manual(0, 4);
        var job = ClaimFixtures.Job(1);
        fixture.Pool(0, job); fixture.Pool(1, job);
        fixture.Backends[0].Submit = _ => throw new TimeoutException();
        Assert.Equal(0, await fixture.Router.RouteAsync(default));
        Assert.Single(fixture.Runtime[0].Claims.Unresolved());
        Assert.Equal(0, await fixture.Router.RouteAsync(default));
        Assert.Empty(fixture.Backends[1].Submissions);
        fixture.Backends[0].Assignments.Add(ClaimFixtures.Claim(job));
        await fixture.Router.RouteAsync(default);
        Assert.Empty(fixture.Runtime[0].Claims.Unresolved());
        Assert.Single(fixture.Backends[0].Submissions);
        Assert.Empty(fixture.Backends[1].Submissions);
    }

    [Fact]
    public async Task Concurrent_route_requests_do_not_duplicate_claims()
    {
        await using var fixture = new Accounts();
        fixture.Manual(0, 4);
        var job = ClaimFixtures.Job(1);
        fixture.Pool(0, job); fixture.Pool(1, job);
        await Task.WhenAll(fixture.Router.RouteAsync(default), fixture.Router.RouteAsync(default));
        Assert.Single(fixture.Backends[0].Submissions);
        Assert.Empty(fixture.Backends[1].Submissions);
    }

    [Fact]
    public async Task Incomplete_primary_assignments_do_not_authorize_secondary_claims()
    {
        await using var fixture = new Accounts();
        fixture.Manual(0, 5);
        fixture.Backends[0].Incomplete = true;
        fixture.Pool(1, ClaimFixtures.Job(1));
        Assert.Equal(0, await fixture.Router.RouteAsync(default));
        Assert.Empty(fixture.Backends[1].Submissions);
    }

    [Fact]
    public async Task Availability_claim_state_and_pool_notifications_are_isolated_and_deduplicated()
    {
        await using var fixture = new Accounts();
        var first = fixture.Runtime[0]; var second = fixture.Runtime[1];
        var job = ClaimFixtures.Job(1);
        Assert.Equal(1, first.Pool.Apply(new([job], true), ClaimDatabase.Now));
        Assert.Equal(0, second.Pool.Apply(new([job], true), ClaimDatabase.Now));
        first.Pool.Apply(new([], true), ClaimDatabase.Now.AddSeconds(1));
        Assert.False(first.Pool.Find(job.Id)!.Available);
        Assert.True(second.Pool.Find(job.Id)!.Available);
        Assert.Equal(0, second.Pool.Apply(new([job], true), ClaimDatabase.Now.AddSeconds(2)));
        second.Pool.Apply(new([], true), ClaimDatabase.Now.AddSeconds(3));
        Assert.Equal(1, second.Pool.Apply(new([job], true), ClaimDatabase.Now.AddSeconds(4)));
        var primaryClaim = ClaimFixtures.Claim(job);
        first.Claims.ApplyAssignments(new([primaryClaim], true), ClaimDatabase.Now);
        second.Claims.ApplyAssignments(new([], true), ClaimDatabase.Now);
        Assert.True(Assert.Single(first.Claims.History().Jobs).Active);
        Assert.Equal(1, first.Claims.SyncState().AssignmentCount);
        Assert.Equal(0, second.Claims.SyncState().AssignmentCount);
        var outbox = new AccountNotificationStore(fixture.Registry);
        var primaryEvent = Assert.Single(first.Pool.Due(ClaimDatabase.Now.AddSeconds(5)));
        outbox.MarkSent(primaryEvent, "first", ClaimDatabase.Now.AddSeconds(5));
        first.Pool.Apply(new([ClaimFixtures.Job(2)], true), ClaimDatabase.Now.AddSeconds(5));
        var secondaryEvent = Assert.Single(second.Pool.Due(ClaimDatabase.Now.AddSeconds(5)));
        outbox.MarkSent(secondaryEvent, "confirmed", ClaimDatabase.Now.AddSeconds(5));
        Assert.Empty(second.Pool.Due(ClaimDatabase.Now.AddSeconds(5)));
        Assert.Single(first.Pool.Due(ClaimDatabase.Now.AddSeconds(5)));
        second.Polling.Pause(TimeSpan.FromSeconds(20));
        Assert.Throws<SourceException>(first.Polling.Check);
        Assert.Throws<SourceException>(second.Polling.Check);
    }

    [Fact]
    public async Task Ui_filters_account_history_and_renders_account_labels()
    {
        await using var fixture = new Accounts();
        fixture.Runtime[0].Claims.ApplyAssignments(new([ClaimFixtures.Claim(ClaimFixtures.Job(1) with { Company = "Primary Company" })], true), ClaimDatabase.Now);
        fixture.Runtime[1].Claims.ApplyAssignments(new([ClaimFixtures.Claim(ClaimFixtures.Job(2) with { Company = "Secondary Company" })], true), ClaimDatabase.Now);
        var settings = new Settings { Accounts = [new() { Id = "primary", Name = "Akaki" }, new() { Id = "secondary", Name = "Andria" }] };
        await using var host = await ClaimTestHost.StartAsync(fixture.Database, configured: settings);
        using var http = new HttpClient();
        var all = await http.GetStringAsync(host.Address + "/claimed-jobs");
        Assert.Contains("Primary Company", all); Assert.Contains("Secondary Company", all);
        Assert.Contains("Akaki", all); Assert.Contains("Andria", all);
        var secondary = await http.GetStringAsync(host.Address + "/claimed-jobs?account=secondary&status=active");
        Assert.Contains("Secondary Company", secondary); Assert.DoesNotContain("Primary Company", secondary);
    }

    [Fact]
    public void Legacy_schema_migration_preserves_links_pending_operations_and_outbox_ownership()
    {
        var path = Path.Combine(Path.GetTempPath(), $"instaffo-account-migration-{Guid.NewGuid():N}.db");
        try
        {
            var job = ClaimFixtures.Job(1);
            var claimId = Guid.NewGuid().ToString("D");
            var attemptId = Guid.NewGuid().ToString("D");
            const string exact = "https://app.instaffo.com/l/BeforeAccounts?x=a%2Fb&y=a+b#original";
            using (var connection = new SqliteConnection($"Data Source={path}"))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = """
                    CREATE TABLE jobs(id TEXT PRIMARY KEY,details_json TEXT NOT NULL,fingerprint TEXT NOT NULL,
                        first_seen TEXT NOT NULL,last_seen TEXT NOT NULL,available INTEGER NOT NULL,revision INTEGER NOT NULL,
                        notification_status TEXT NOT NULL,last_notified_at TEXT);
                    CREATE TABLE outbox(id INTEGER PRIMARY KEY AUTOINCREMENT,job_id TEXT NOT NULL REFERENCES jobs(id),
                        revision INTEGER NOT NULL,kind TEXT NOT NULL,details_json TEXT NOT NULL,created_at TEXT NOT NULL,
                        status TEXT NOT NULL DEFAULT 'pending',attempts INTEGER NOT NULL DEFAULT 0,next_attempt TEXT NOT NULL,
                        last_error_code TEXT,sent_at TEXT,discord_message_id TEXT,UNIQUE(job_id,revision));
                    CREATE TABLE runtime_state(key TEXT PRIMARY KEY,value TEXT NOT NULL);
                    """;
                command.ExecuteNonQuery();
                ClaimMigrations.Apply(connection);
                command.CommandText = """
                    INSERT INTO jobs VALUES($job,$json,$fingerprint,$now,$now,1,1,'pending',NULL);
                    INSERT INTO outbox(job_id,revision,kind,details_json,created_at,next_attempt)
                        VALUES($job,1,'New',$json,$now,$now);
                    INSERT INTO claimed_jobs(claim_id,job_id,details_json,title,company,affiliate_url,claimed_at,
                        first_observed_at,last_confirmed_at,active,origin,notification_status)
                        VALUES($claim,$job,$json,$title,$company,$url,$now,$now,$now,1,'automatic','sent');
                    INSERT INTO claim_attempts(attempt_id,job_id,details_json,created_at,status,error_code)
                        VALUES($attempt,$job,$json,$now,'uncertain','timeout');
                    """;
                command.Parameters.AddWithValue("$job", job.Id);
                command.Parameters.AddWithValue("$json", JsonSerializer.Serialize(job));
                command.Parameters.AddWithValue("$fingerprint", job.Fingerprint());
                command.Parameters.AddWithValue("$now", ClaimDatabase.Now.ToString("O"));
                command.Parameters.AddWithValue("$claim", claimId);
                command.Parameters.AddWithValue("$title", job.Title);
                command.Parameters.AddWithValue("$company", job.Company);
                command.Parameters.AddWithValue("$url", exact);
                command.Parameters.AddWithValue("$attempt", attemptId);
                command.ExecuteNonQuery();
            }
            var primary = new JobStore(path);
            primary.Initialize();
            primary.Initialize();
            var claims = new ClaimStore(path);
            Assert.Equal(exact, Assert.Single(claims.History().Jobs).AffiliateUrl);
            Assert.Single(claims.Unresolved());
            Assert.False(new ClaimStore(path, "secondary").ResolveNotApplied(attemptId));
            Assert.Empty(new ClaimStore(path, "secondary").History().Jobs);
            Assert.Equal("primary", Assert.Single(primary.Due(ClaimDatabase.Now.AddSeconds(1))).AccountId);
            Assert.True(File.Exists(path + ".pre-accounts.db"));
            Assert.Equal(0, new JobStore(path, "secondary").Apply(new([job], true), ClaimDatabase.Now.AddSeconds(1)));
            using var check = new SqliteConnection($"Data Source={path}");
            check.Open();
            using var foreignKeys = check.CreateCommand();
            foreignKeys.CommandText = "PRAGMA foreign_key_check;";
            Assert.Null(foreignKeys.ExecuteScalar());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { "", "-wal", "-shm", ".pre-accounts.db" }) File.Delete(path + suffix);
        }
    }

    [Fact]
    public void Imports_original_secondary_history_once_without_reviving_released_claims()
    {
        using var original = new ClaimDatabase();
        using var current = new ClaimDatabase();
        var job = ClaimFixtures.Job(1);
        const string exact = "https://app.instaffo.com/l/OriginalSecondary?x=a%2Fb&y=a+b#saved";
        var claim = ClaimFixtures.Claim(job, exact);
        original.Claims.Confirm(original.Claims.BeginAttempt(job, ClaimDatabase.Now), claim, ClaimDatabase.Now);
        var account = new AccountSettings { Id = "secondary", Name = "Andria", HistoryDatabasePath = original.Path };
        AccountHistoryImport.Apply(current.Path, account);
        var secondary = new ClaimStore(current.Path, "secondary", "Andria");
        Assert.Empty(current.Claims.History().Jobs);
        Assert.Contains(job.Id, current.Claims.EverClaimed());
        var notice = Assert.Single(secondary.Due(ClaimDatabase.Now.AddSeconds(1), 25));
        Assert.Equal("Andria", notice.Claim!.AccountName);
        Assert.Equal("secondary", notice.AccountId);
        Assert.Equal(exact, notice.Claim.AffiliateUrl);
        secondary.ApplyAssignments(new([], true), ClaimDatabase.Now.AddDays(1));
        AccountHistoryImport.Apply(current.Path, account);
        Assert.Equal(exact, Assert.Single(secondary.History("inactive").Jobs).AffiliateUrl);
        Assert.Single(secondary.History().Jobs);
    }

    private sealed class Accounts : IAsyncDisposable
    {
        public ClaimDatabase Database { get; } = new();
        public FakeInstaffo[] Backends { get; } = [new(), new()];
        public AccountRuntime[] Runtime { get; }
        public AccountRegistry Registry { get; }
        public AccountCoordinator Router { get; }
        private readonly InstaffoPollingState shared = new();
        public Accounts()
        {
            Runtime = Enumerable.Range(0, 2).Select(index =>
            {
                var id = index == 0 ? "primary" : "secondary";
                var settings = new Settings { AccountId = id, AccountName = index == 0 ? "Akaki" : "Andria",
                    DatabasePath = Database.Path, AutoClaimEnabled = true, AutoReplaceEnabled = true };
                var source = new Source(Backends[index]);
                return new AccountRuntime(settings, new(Database.Path, id), new(Database.Path, id, settings.AccountName),
                    source, source, Backends[index], index == 0 ? shared : new(shared: shared), NullLogger<ClaimCoordinator>.Instance);
            }).ToArray();
            Registry = new(Runtime);
            Router = new(Registry, new() { AutoClaimEnabled = true, AutoReplaceEnabled = true }, NullLogger<AccountCoordinator>.Instance);
        }
        public void Pool(int index, params Job[] jobs)
        {
            foreach (var job in jobs) Backends[index].Pool[job.Id] = job;
            Runtime[index].Polling.PublishFullPool(new(jobs, true));
        }
        public void Manual(int index, int count) => Backends[index].Assignments.AddRange(
            Enumerable.Range(index == 0 ? 100 : 200, count).Select(n => ClaimFixtures.Claim(ClaimFixtures.Job(n))));
        public SourceClaim Automatic(int index, Job job)
        {
            var claim = ClaimFixtures.Claim(job, $"https://app.instaffo.com/l/{index}-Exact?x=a%2Fb&y=a+b#saved");
            Runtime[index].Claims.Confirm(Runtime[index].Claims.BeginAttempt(job, DateTimeOffset.UtcNow), claim, DateTimeOffset.UtcNow);
            Backends[index].Assignments.Add(claim);
            Backends[index].Pool[job.Id] = job;
            return claim;
        }
        public async ValueTask DisposeAsync()
        {
            await Registry.DisposeAsync();
            shared.Dispose();
            Database.Dispose();
        }
    }

    private sealed class Source(FakeInstaffo backend) : IJobSource
    {
        public Task<Snapshot> CheckAsync(CancellationToken ct) => backend.ReadPoolAsync(ct);
        public async Task<Snapshot> CheckRemoteAsync(CancellationToken ct)
        {
            var snapshot = await backend.ReadPoolAsync(ct);
            return snapshot with { Jobs = snapshot.Jobs.Where(j => j.WorkModes.HasFlag(WorkModes.Remote)).ToArray(), RemoteOnly = true };
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
