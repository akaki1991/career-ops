using Instaffo.Monitor;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Instaffo.Monitor.Tests;

public sealed class RemoteFirstPollingTests
{
    [Fact]
    public async Task Remote_worker_skips_sap_and_saves_the_eligible_claims_exact_affiliate_link()
    {
        using var db = new ClaimDatabase();
        var instaffo = new FakeInstaffo();
        var saved = ClaimFixtures.Job(1) with { Title = "SAP Consultant", SourceCategories = ["sap-consulting"] };
        var fresh = ClaimFixtures.Job(2, "Tokyo", countryCode: "JP") with
        {
            Title = "Cloud Consultant", SourceCategories = ["consulting"],
            SourceLanguages = [new("Japanese", true)], SourceRemoteType = "worldwide"
        };
        db.Pool.Apply(new([saved], true), ClaimDatabase.Now);
        db.Claims.ApplyAssignments(new([ClaimFixtures.Claim(saved)], true), ClaimDatabase.Now);
        db.Claims.ApplyAssignments(new([], true), ClaimDatabase.Now);
        instaffo.Assignments.AddRange(Enumerable.Range(10, 4).Select(i => ClaimFixtures.Claim(ClaimFixtures.Job(i))));
        var sap = ClaimFixtures.Job(3) with { Title = "SAP Consultant", SourceLanguages = [new("English", true)] };
        var full = instaffo.AddPool(saved, fresh, sap);
        const string exactUrl = "https://app.instaffo.com/l/CloudExact?x=a%2Fb&y=a+b#saved";
        instaffo.Submit = id =>
        {
            Assert.Equal(fresh.Id, id);
            Assert.Null(db.Pool.Find(id));
            Assert.Equal("in_flight", Assert.Single(db.Claims.Unresolved()).Status);
            var claim = ClaimFixtures.Claim(fresh, exactUrl);
            instaffo.Assignments.Add(claim);
            return Task.FromResult(new ClaimResult(ClaimOutcome.Confirmed, claim));
        };
        await using var source = new TestSource(() => full with { RemoteOnly = true }, () => full);

        await RunCyclesAsync(db, source, instaffo);

        Assert.Equal(fresh.Id, Assert.Single(instaffo.Submissions));
        Assert.Equal(5, instaffo.Assignments.Count);
        Assert.Equal(exactUrl, Assert.Single(db.Claims.History("active", "Company 2").Jobs).AffiliateUrl);
        Assert.Equal(exactUrl, Assert.Single(db.Claims.Due(DateTimeOffset.UtcNow, 25), n => n.JobId == fresh.Id).Claim!.AffiliateUrl);
    }

    [Fact]
    public async Task Remote_priority_claim_precedes_full_scan_and_bulk_writes()
    {
        using var db = new ClaimDatabase();
        var instaffo = new FakeInstaffo();
        var hybrid = ClaimFixtures.Job(1, modes: WorkModes.Hybrid);
        var fallback = ClaimFixtures.Job(2) with { SourceCategories = ["sales"] };
        var english = ClaimFixtures.Job(3) with { SourceLanguages = [new("English", true)] };
        var sap = ClaimFixtures.Job(4) with { Title = "SAP Developer", SourceLanguages = [new("English", true)] };
        var baseline = ClaimFixtures.Job(5) with { SourceLanguages = [new("English", true)], SourceCategories = ["sales"] };
        db.Pool.Apply(new([baseline], true), db.Pool.ClaimBaseline()!.Value);
        db.Claims.ApplyAssignments(new([ClaimFixtures.Claim(baseline)], true), ClaimDatabase.Now);
        db.Claims.ApplyAssignments(new([], true), ClaimDatabase.Now);
        instaffo.Assignments.AddRange(Enumerable.Range(10, 4).Select(i => ClaimFixtures.Claim(ClaimFixtures.Job(i))));
        var full = instaffo.AddPool(hybrid, fallback, english, sap, baseline);
        var reads = new List<string>();
        await using var source = new TestSource(
            () => { reads.Add("remote"); return new([fallback, english, sap, baseline], true, RemoteOnly: true); },
            () =>
            {
                reads.Add("full");
                Assert.Contains(english.Id, instaffo.Submissions);
                return full;
            });
        instaffo.Submit = id =>
        {
            Assert.Equal(new[] { "remote" }, reads);
            Assert.Equal(english.Id, id);
            Assert.Equal("in_flight", Assert.Single(db.Claims.Unresolved()).Status);
            Assert.Null(db.Pool.Find(english.Id));
            Assert.Null(db.Pool.Find(hybrid.Id));
            return Confirm(instaffo, english);
        };

        await RunCyclesAsync(db, source, instaffo);
        Assert.Equal(new[] { "remote", "full" }, reads);
        Assert.Equal(english.Id, Assert.Single(instaffo.Submissions));
        Assert.Equal(5, instaffo.Assignments.Count);
        Assert.True(db.Pool.Find(hybrid.Id)?.Available);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Incomplete_or_failed_remote_scan_uses_the_full_scan_before_the_bulk_write(bool throws)
    {
        using var db = new ClaimDatabase();
        var instaffo = new FakeInstaffo();
        var partial = ClaimFixtures.Job(1);
        var job = ClaimFixtures.Job(2);
        var full = instaffo.AddPool(job);
        var fullScanned = false;
        await using var source = new TestSource(
            () => throws ? throw new SourceException("remote_unavailable") : new([partial], false, "incomplete", RemoteOnly: true),
            () => { fullScanned = true; return full; });
        instaffo.Submit = id =>
        {
            Assert.True(fullScanned);
            Assert.Null(db.Pool.Find(id));
            Assert.Null(db.Pool.Find(partial.Id));
            return Confirm(instaffo, job);
        };
        await RunCyclesAsync(db, source, instaffo);
        Assert.Equal(job.Id, Assert.Single(instaffo.Submissions));
        Assert.True(db.Pool.Find(job.Id)?.Available);
    }

    [Fact]
    public async Task Empty_remote_scan_only_monitors_other_jobs_and_filtered_input_cannot_change_availability()
    {
        using var db = new ClaimDatabase();
        var instaffo = new FakeInstaffo();
        var hybrid = ClaimFixtures.Job(1, modes: WorkModes.Hybrid);
        var empty = new Snapshot([], true, RemoteOnly: true);
        var full = instaffo.AddPool(hybrid);
        db.Pool.Apply(full, ClaimDatabase.Now);
        Assert.Equal(0, db.Pool.Apply(empty, ClaimDatabase.Now.AddSeconds(1)));
        Assert.Equal(0, db.Pool.Apply(new([], true, ClaimCandidatesOnly: true), ClaimDatabase.Now.AddSeconds(1)));
        Assert.True(db.Pool.Find(hybrid.Id)?.Available);
        await using var source = new TestSource(() => empty, () => full);
        await RunCyclesAsync(db, source, instaffo);
        Assert.Empty(instaffo.Submissions);
        Assert.True(db.Pool.Find(hybrid.Id)?.Available);
    }

    [Fact]
    public async Task Remote_claims_start_without_waiting_for_an_initial_pool_baseline()
    {
        using var db = new ClaimDatabase(establishBaseline: false);
        var instaffo = new FakeInstaffo();
        var job = ClaimFixtures.Job(1);
        var full = instaffo.AddPool(job);
        Assert.Null(db.Pool.ClaimBaseline());
        await using var source = new TestSource(
            () => full with { RemoteOnly = true }, () => full);
        await RunCyclesAsync(db, source, instaffo);
        Assert.Equal(job.Id, Assert.Single(instaffo.Submissions));
        Assert.Equal(db.Pool.Find(job.Id)?.FirstSeen, db.Pool.ClaimBaseline());
    }

    [Fact]
    public async Task Rate_limited_remote_scan_does_not_issue_another_request()
    {
        using var db = new ClaimDatabase();
        var instaffo = new FakeInstaffo();
        await using var source = new TestSource(
            () => throw new SourceException("source_rate_limited", TimeSpan.FromSeconds(43)),
            () => throw new InvalidOperationException("Rate limit should stop the cycle."));
        var error = await Assert.ThrowsAsync<SourceException>(() => RunCyclesAsync(db, source, instaffo));
        Assert.Equal(TimeSpan.FromSeconds(43), error.RetryAfter);
        Assert.Empty(instaffo.Submissions);
        Assert.Equal(0, instaffo.Reads);
    }

    [Fact]
    public async Task Fast_replacement_refreshes_full_pool_before_release_and_restores_a_taken_candidate()
    {
        using var db = new ClaimDatabase();
        var instaffo = new FakeInstaffo();
        var old = ClaimFixtures.Claim(ClaimFixtures.Job(1, modes: WorkModes.Hybrid));
        var attempt = db.Claims.BeginAttempt(old.Job, ClaimDatabase.Now);
        db.Claims.Confirm(attempt, old, ClaimDatabase.Now);
        instaffo.Assignments.Add(old);
        instaffo.Assignments.AddRange(Enumerable.Range(10, 4).Select(i => ClaimFixtures.Claim(ClaimFixtures.Job(i))));
        var candidate = ClaimFixtures.Job(2);
        instaffo.AddPool(candidate, old.Job);
        var reads = new List<string>();
        await using var source = new TestSource(
            () => { reads.Add("remote"); return new([candidate], true, RemoteOnly: true); },
            () =>
            {
                reads.Add("full");
                return new(instaffo.Pool.Values.Where(job => instaffo.Assignments.All(a => a.Job.Id != job.Id)).ToArray(), true);
            });
        instaffo.Submit = id => id == candidate.Id
            ? Task.FromResult(new ClaimResult(ClaimOutcome.Rejected, Code: "claim_http_409"))
            : Confirm(instaffo, old.Job);

        await RunCyclesAsync(db, source, instaffo, replacement: true);
        Assert.Equal(new[] { "remote", "full", "full", "full" }, reads);
        Assert.Equal(old.ClaimId, Assert.Single(instaffo.Releases));
        Assert.Equal(new[] { candidate.Id, old.Job.Id }, instaffo.Submissions);
        Assert.Equal(5, instaffo.Assignments.Count);
    }

    [Fact]
    public async Task Restart_reconciles_a_fast_claim_after_a_lost_response_without_resubmitting()
    {
        using var db = new ClaimDatabase();
        var instaffo = new FakeInstaffo();
        var job = ClaimFixtures.Job(1);
        var full = instaffo.AddPool(job);
        await using var source = new TestSource(() => full with { RemoteOnly = true }, () => full);
        instaffo.Submit = _ => throw new TimeoutException();
        await RunCyclesAsync(db, source, instaffo);
        Assert.Equal("uncertain", Assert.Single(db.Claims.Unresolved()).Status);
        instaffo.Assignments.Add(ClaimFixtures.Claim(job));
        await RunCyclesAsync(db, source, instaffo);
        Assert.Empty(db.Claims.Unresolved());
        Assert.Equal(job.Id, Assert.Single(instaffo.Submissions));
        Assert.Equal(job.Id, Assert.Single(db.Claims.History("active").Jobs).Job.Id);
    }

    [Fact]
    public async Task Full_scan_can_fetch_during_remote_check_but_saves_only_after_decision_finishes()
    {
        using var db = new ClaimDatabase();
        using var polling = new InstaffoPollingState();
        var instaffo = new FakeInstaffo();
        var job = ClaimFixtures.Job(1);
        var full = instaffo.AddPool(job);
        var remoteStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishRemoteRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var claimStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fullFetched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishClaim = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        instaffo.Submit = async _ =>
        {
            claimStarted.SetResult();
            await finishClaim.Task.WaitAsync(timeout.Token);
            Assert.Null(db.Pool.Find(job.Id));
            return await Confirm(instaffo, job);
        };
        await using var remoteSource = new TestSource(() => throw new InvalidOperationException(), () => full)
        {
            ReadRemote = async ct =>
            {
                remoteStarted.SetResult();
                await finishRemoteRead.Task.WaitAsync(ct);
                return full with { RemoteOnly = true };
            }
        };
        await using var fullSource = new TestSource(() => throw new InvalidOperationException(), () => full)
        {
            ReadFull = _ =>
            {
                fullFetched.SetResult();
                return Task.FromResult(full);
            }
        };
        var (remote, worker) = Workers(db, remoteSource, fullSource, instaffo, polling);
        using (remote)
        using (worker)
        {
            var decision = remote.RunCycleAsync(timeout.Token);
            await remoteStarted.Task.WaitAsync(timeout.Token);
            var scan = worker.RunCycleAsync(timeout.Token);
            await fullFetched.Task.WaitAsync(timeout.Token);
            Assert.False(scan.IsCompleted);
            Assert.Null(db.Pool.Find(job.Id));
            finishRemoteRead.SetResult();
            await claimStarted.Task.WaitAsync(timeout.Token);
            Assert.False(scan.IsCompleted);
            Assert.Null(db.Pool.Find(job.Id));
            finishClaim.SetResult();
            await Task.WhenAll(decision, scan);
        }
        Assert.True(db.Pool.Find(job.Id)?.Available);
        Assert.Equal(job.Id, Assert.Single(instaffo.Submissions));
    }

    [Fact]
    public async Task Two_second_remote_loop_keeps_running_during_a_full_scan_and_does_not_overlap()
    {
        using var db = new ClaimDatabase();
        using var polling = new InstaffoPollingState();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(18));
        var instaffo = new FakeInstaffo();
        var fullStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fullDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var third = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var unblock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var remoteTimes = new System.Collections.Concurrent.ConcurrentQueue<TimeSpan>();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var reads = 0;
        await using var fullSource = new TestSource(() => throw new InvalidOperationException(), () => new([], true))
        {
            ReadFull = async ct =>
            {
                fullStarted.TrySetResult();
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
                fullDone.TrySetResult();
                return new([], true);
            }
        };
        await using var remoteSource = new TestSource(() => new([], true, RemoteOnly: true), () => throw new InvalidOperationException())
        {
            ReadRemote = async ct =>
            {
                remoteTimes.Enqueue(clock.Elapsed);
                switch (Interlocked.Increment(ref reads))
                {
                    case 2:
                        second.TrySetResult();
                        await unblock.Task.WaitAsync(ct);
                        break;
                    case 3: third.TrySetResult(); break;
                }
                return new([], true, RemoteOnly: true);
            }
        };
        var (remote, full) = Workers(db, remoteSource, fullSource, instaffo, polling, clock: new TestClock());
        using (remote)
        using (full)
        {
            await full.StartAsync(timeout.Token);
            await fullStarted.Task.WaitAsync(timeout.Token);
            await remote.StartAsync(timeout.Token);
            try
            {
                await second.Task.WaitAsync(timeout.Token);
                Assert.False(fullDone.Task.IsCompleted);
                var times = remoteTimes.ToArray();
                Assert.InRange((times[1] - times[0]).TotalSeconds, 1.8, 3.5);
                await Task.Delay(TimeSpan.FromSeconds(2.2), timeout.Token);
                Assert.Equal(2, Volatile.Read(ref reads));
                unblock.SetResult();
                await third.Task.WaitAsync(timeout.Token);
            }
            finally
            {
                await remote.StopAsync(CancellationToken.None);
                await full.StopAsync(CancellationToken.None);
            }
        }
    }

    [Fact]
    public async Task Shared_429_pause_blocks_both_sources_until_the_same_deadline()
    {
        using var db = new ClaimDatabase();
        var clock = new TestClock();
        using var polling = new InstaffoPollingState(clock);
        var instaffo = new FakeInstaffo();
        var fullReads = 0;
        var remoteReads = 0;
        await using var remoteSource = new TestSource(() =>
        {
            if (++remoteReads == 1)
            {
                polling.Pause(TimeSpan.FromSeconds(30));
                throw new SourceException("source_rate_limited", TimeSpan.FromSeconds(30));
            }
            return new([], true, RemoteOnly: true);
        }, () => throw new InvalidOperationException());
        await using var fullSource = new TestSource(() => throw new InvalidOperationException(),
            () => { fullReads++; return new([], true); });
        var (remote, full) = Workers(db, remoteSource, fullSource, instaffo, polling, clock: clock);
        using (remote)
        using (full)
        {
            await Assert.ThrowsAsync<SourceException>(() => remote.RunCycleAsync(default));
            clock.Advance(20);
            var error = await Assert.ThrowsAsync<SourceException>(() => full.RunCycleAsync(default));
            Assert.Equal(TimeSpan.FromSeconds(10), error.RetryAfter);
            await Assert.ThrowsAsync<SourceException>(() => remote.RunCycleAsync(default));
            Assert.Equal(1, remoteReads);
            Assert.Equal(0, fullReads);
            clock.Advance(10);
            await Task.WhenAll(remote.RunCycleAsync(default), full.RunCycleAsync(default));
            Assert.Equal(2, remoteReads);
            Assert.Equal(1, fullReads);
        }
    }

    [Fact]
    public async Task Repeated_filter_errors_throttle_full_fallback_and_remote_recovers_on_next_tick()
    {
        using var db = new ClaimDatabase();
        var clock = new TestClock();
        using var polling = new InstaffoPollingState(clock);
        var instaffo = new FakeInstaffo();
        var recovered = false;
        var fallbackReads = 0;
        var job = ClaimFixtures.Job(1);
        instaffo.AddPool(job);
        await using var source = new TestSource(
            () => recovered ? new([job], true, RemoteOnly: true) : new([], false),
            () => { fallbackReads++; return new([job], false); });
        var (remote, full) = Workers(db, source, source, instaffo, polling, clock: clock);
        using (remote)
        using (full)
        {
            await remote.RunCycleAsync(default);
            clock.Advance(3);
            await remote.RunCycleAsync(default);
            Assert.Equal(1, fallbackReads);
            Assert.Empty(instaffo.Submissions);
            recovered = true;
            clock.Advance(3);
            await remote.RunCycleAsync(default);
            Assert.Equal(job.Id, Assert.Single(instaffo.Submissions));
            Assert.Equal(1, fallbackReads);
        }
    }

    [Theory]
    [InlineData(WorkModes.Hybrid)]
    [InlineData(WorkModes.OnSite)]
    public async Task Full_worker_claims_existing_sales_before_bulk_persistence(WorkModes mode)
    {
        using var db = new ClaimDatabase();
        using var polling = new InstaffoPollingState();
        var backend = new FakeInstaffo();
        var job = SalesFallbackTests.Sales(1, mode);
        var snapshot = backend.AddPool(job);
        db.Pool.Apply(snapshot, ClaimDatabase.Now);
        backend.Assignments.AddRange(Enumerable.Range(10, 4).Select(i => ClaimFixtures.Claim(ClaimFixtures.Job(i))));
        backend.Submit = id =>
        {
            Assert.Equal(job.Id, id);
            Assert.Equal(ClaimDatabase.Now, db.Pool.Find(id)!.LastSeen);
            Assert.Equal("in_flight", Assert.Single(db.Claims.Unresolved()).Status);
            return Confirm(backend, job);
        };
        await using var source = new TestSource(() => throw new InvalidOperationException(), () => snapshot);
        var (remote, full) = Workers(db, source, source, backend, polling);
        using (remote)
        using (full) await full.RunCycleAsync(default);
        Assert.Equal(job.Id, Assert.Single(backend.Submissions));
        Assert.True(db.Pool.Find(job.Id)!.LastSeen > ClaimDatabase.Now);
        Assert.Equal(5, backend.Assignments.Count);
    }

    [Fact]
    public async Task Remote_worker_compares_cached_english_sales_with_fresh_remote_candidates()
    {
        using var db = new ClaimDatabase();
        using var polling = new InstaffoPollingState();
        var backend = new FakeInstaffo();
        var englishSales = SalesFallbackTests.Sales(1, WorkModes.Hybrid, english: true);
        var germanRemote = SalesFallbackTests.Sales(2, WorkModes.Remote);
        var disappearedRemote = SalesFallbackTests.Sales(3, WorkModes.Remote, english: true);
        backend.AddPool(englishSales, germanRemote);
        backend.Assignments.AddRange(Enumerable.Range(10, 4).Select(i => ClaimFixtures.Claim(ClaimFixtures.Job(i))));
        polling.PublishFullPool(new([englishSales, disappearedRemote], true));
        await using var source = new TestSource(() => new([germanRemote], true, RemoteOnly: true),
            () => throw new InvalidOperationException("A fresh cached fallback does not require another full scan."));
        var (remote, full) = Workers(db, source, source, backend, polling);
        using (remote)
        using (full) await remote.RunCycleAsync(default);
        Assert.Equal(englishSales.Id, Assert.Single(backend.Submissions));
        Assert.Null(db.Pool.Find(englishSales.Id));
    }

    [Fact]
    public async Task Fallback_cache_expires_invalidates_on_incomplete_scan_and_recovers()
    {
        using var db = new ClaimDatabase();
        var clock = new TestClock();
        using var polling = new InstaffoPollingState(clock);
        var sales = SalesFallbackTests.Sales(1, WorkModes.OnSite);
        var remote = ClaimFixtures.Job(2);
        var full = new Snapshot([sales, remote], true);
        var remoteSnapshot = new Snapshot([remote], true, RemoteOnly: true);
        db.Pool.Apply(full, ClaimDatabase.Now);
        polling.PublishFullPool(full);
        clock.Advance(39);
        var combined = polling.MergeRemoteCandidates(remoteSnapshot, TimeSpan.FromSeconds(40));
        Assert.True(combined.ClaimCandidatesOnly);
        Assert.Equal(2, combined.Jobs.Count);
        Assert.Equal(0, db.Pool.Apply(combined, ClaimDatabase.Now.AddSeconds(39)));
        Assert.Equal(ClaimDatabase.Now, db.Pool.Find(sales.Id)!.LastSeen);
        clock.Advance(1);
        Assert.Equal(remoteSnapshot, polling.MergeRemoteCandidates(remoteSnapshot, TimeSpan.FromSeconds(40)));

        polling.PublishFullPool(full);
        await using var incomplete = new TestSource(() => throw new InvalidOperationException(), () => new([sales], false));
        await Assert.ThrowsAsync<SourceException>(() => polling.RefreshFullPoolAsync(incomplete, default));
        Assert.Null(polling.FreshFullPool(TimeSpan.FromSeconds(40)));
        Assert.True(db.Pool.Find(sales.Id)!.Available);
        await using var recovered = new TestSource(() => throw new InvalidOperationException(), () => full);
        await polling.RefreshFullPoolAsync(recovered, default);
        Assert.Equal(2, polling.MergeRemoteCandidates(remoteSnapshot, TimeSpan.FromSeconds(40)).Jobs.Count);

        var changedToRemote = sales with { WorkModes = WorkModes.Remote };
        var latestRemote = new Snapshot([changedToRemote], true, RemoteOnly: true);
        var merged = polling.MergeRemoteCandidates(latestRemote, TimeSpan.FromSeconds(40));
        Assert.Equal(changedToRemote, Assert.Single(merged.Jobs));
    }

    private static async Task RunCyclesAsync(ClaimDatabase db, IJobSource source, FakeInstaffo instaffo, bool replacement = false)
    {
        using var polling = new InstaffoPollingState();
        var (remote, full) = Workers(db, source, source, instaffo, polling, replacement);
        using (remote)
        using (full)
        {
            await remote.RunCycleAsync(default);
            await full.RunCycleAsync(default);
        }
    }

    private static (RemoteClaimWorker Remote, PollingWorker Full) Workers(ClaimDatabase db, IJobSource remote, IJobSource full,
        FakeInstaffo instaffo, InstaffoPollingState polling, bool replacement = false, TimeProvider? clock = null)
    {
        var settings = new Settings { AutoClaimEnabled = true, AutoReplaceEnabled = replacement };
        var coordinator = new ClaimCoordinator(instaffo, db.Claims, settings, NullLogger<ClaimCoordinator>.Instance);
        return (new(remote, db.Claims, settings, NullLogger<RemoteClaimWorker>.Instance, coordinator, polling, clock),
            new(full, db.Pool, settings, NullLogger<PollingWorker>.Instance, coordinator, polling, instaffo));
    }

    private static Task<ClaimResult> Confirm(FakeInstaffo instaffo, Job job)
    {
        var assignment = ClaimFixtures.Claim(job);
        instaffo.Assignments.Add(assignment);
        return Task.FromResult(new ClaimResult(ClaimOutcome.Confirmed, assignment));
    }

    private sealed class TestSource(Func<Snapshot> remote, Func<Snapshot> full) : IJobSource
    {
        public Func<CancellationToken, Task<Snapshot>>? ReadFull { get; init; }
        public Func<CancellationToken, Task<Snapshot>>? ReadRemote { get; init; }
        public Task<Snapshot> CheckAsync(CancellationToken ct) => ReadFull?.Invoke(ct) ?? Task.FromResult(full());
        public Task<Snapshot> CheckRemoteAsync(CancellationToken ct) => ReadRemote?.Invoke(ct) ?? Task.FromResult(remote());
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset now = ClaimDatabase.Now;
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(int seconds) => now = now.AddSeconds(seconds);
    }
}
