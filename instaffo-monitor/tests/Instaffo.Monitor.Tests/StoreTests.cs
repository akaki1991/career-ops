using Instaffo.Monitor;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Instaffo.Monitor.Tests;

public sealed class StoreTests : IDisposable
{
    private readonly string path = Path.Combine(Path.GetTempPath(), $"instaffo-test-{Guid.NewGuid():N}.db");
    private readonly JobStore store;
    private static readonly DateTimeOffset Now = new(2026, 10, 30, 12, 0, 0, TimeSpan.Zero);
    private static readonly Job Job = new("instaffo:abc123", "https://jobs.instaffo.com/de/job/engineer-abc123",
        "Engineer", "Example GmbH", "Berlin", "Hybrid", "60k - 80k €", "Senior", "C#", "Deutsch", "Build services");

    public StoreTests() { store = new(path); store.Initialize(); }

    [Fact]
    public void First_sighting_is_new_and_unchanged_polls_do_not_enqueue_duplicates()
    {
        Assert.Equal(1, Apply(Job));
        for (var i = 1; i <= 10; i++) Assert.Equal(0, store.Apply(new([Job], true), Now.AddSeconds(20 * i)));
        var item = Assert.Single(store.Due(Now));
        Assert.Equal(NotificationKind.New, item.Kind);
        Assert.Equal(Now, store.Find(Job.Id)!.FirstSeen);
        Assert.Equal(Now.AddSeconds(200), store.Find(Job.Id)!.LastSeen);
    }

    [Fact]
    public void Whitespace_and_tracking_link_changes_are_not_material()
    {
        Apply(Job);
        Assert.Equal(0, Apply(Job with { Title = "  Engineer\n", Skills = " C#  ", Url = Job.Url + "?utm_source=foo" }));
    }

    [Fact]
    public void Material_change_enqueues_once_and_preserves_first_seen()
    {
        Apply(Job);
        var first = Assert.Single(store.Due(Now));
        store.MarkSent(first, "1", Now);
        var changed = Job with { Salary = "70k - 90k €" };
        Assert.Equal(1, store.Apply(new([changed], true), Now.AddMinutes(1)));
        Assert.Equal(0, store.Apply(new([changed], true), Now.AddMinutes(2)));
        var item = Assert.Single(store.Due(Now.AddMinutes(2)));
        Assert.Equal(NotificationKind.Changed, item.Kind);
        Assert.Equal(2, item.Revision);
        Assert.Equal(Now, store.Find(Job.Id)!.FirstSeen);
    }

    [Fact]
    public void Reappearance_enqueues_yellow_once_even_when_content_unchanged()
    {
        Apply(Job);
        store.MarkSent(Assert.Single(store.Due(Now)), "1", Now);
        Assert.Equal(0, store.Apply(new([], true), Now.AddMinutes(1)));
        Assert.False(store.Find(Job.Id)!.Available);
        Assert.Equal(Now, store.Find(Job.Id)!.LastSeen);
        Assert.Equal(1, store.Apply(new([Job], true), Now.AddMinutes(2)));
        Assert.Equal(0, store.Apply(new([Job], true), Now.AddMinutes(3)));
        Assert.Equal(NotificationKind.Reappeared, Assert.Single(store.Due(Now.AddMinutes(3))).Kind);
    }

    [Fact]
    public void Incomplete_checks_never_remove_jobs_or_mutate_fields()
    {
        Apply(Job);
        var before = store.Find(Job.Id);
        Assert.Equal(0, store.Apply(new([], false, "network_failure"), Now.AddMinutes(1)));
        Assert.Equal(0, store.Apply(new([Job with { Company = "" }], false), Now.AddMinutes(2)));
        Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(store.Find(Job.Id)));
        Assert.Single(store.Due(Now));
    }

    [Fact]
    public void Invalid_or_duplicate_snapshot_is_atomic()
    {
        Apply(Job);
        Assert.Throws<InvalidOperationException>(() => Apply(Job with { Id = "new" }, Job with { Company = "" }));
        Assert.Throws<InvalidOperationException>(() => Apply(Job, Job));
        Assert.Null(store.Find("new"));
        Assert.True(store.Find(Job.Id)!.Available);
        Assert.Single(store.Due(Now));
    }

    [Fact]
    public async Task Failed_delivery_survives_reopening_database_and_is_not_duplicated_by_new_poll()
    {
        Apply(Job);
        var notifier = new FakeNotifier(new(false, ErrorCode: "http_500"), new(true, "message-1"));
        var dispatcher = Dispatcher(store, notifier);
        Assert.Equal(0, await dispatcher.DrainAsync(Now, default));
        var reopened = new JobStore(path);
        reopened.Initialize();
        Assert.Empty(reopened.Due(Now.AddSeconds(4)));
        Assert.Equal(0, reopened.Apply(new([Job], true), Now.AddSeconds(5)));
        var retry = Assert.Single(reopened.Due(Now.AddSeconds(5)));
        Assert.Equal(1, retry.Attempts);
        Assert.Equal(1, await Dispatcher(reopened, notifier).DrainAsync(Now.AddSeconds(5), default));
        Assert.Empty(reopened.Due(Now.AddDays(1)));
        Assert.Equal("sent", reopened.Find(Job.Id)!.NotificationStatus);
        Assert.Equal(2, notifier.Calls);
    }

    [Fact]
    public async Task Successful_notifications_are_not_resent_after_restart()
    {
        Apply(Job);
        var notifier = new FakeNotifier(new DeliveryResult(true, "message-1"));
        Assert.Equal(1, await Dispatcher(store, notifier).DrainAsync(Now, default));
        var reopened = new JobStore(path);
        Assert.Equal(0, reopened.Apply(new([Job], true), Now.AddSeconds(20)));
        Assert.Equal(0, await Dispatcher(reopened, notifier).DrainAsync(Now.AddDays(1), default));
        Assert.Equal(1, notifier.Calls);
    }

    [Fact]
    public void Pending_event_keeps_its_snapshot_and_latest_revision_status()
    {
        Apply(Job);
        var first = Assert.Single(store.Due(Now));
        Apply(Job with { Salary = "90k €" });
        Assert.Equal(Job.Salary, Assert.Single(store.Due(Now)).Job.Salary);
        store.MarkSent(first, "1", Now);
        Assert.Equal("pending", store.Find(Job.Id)!.NotificationStatus);
        var second = Assert.Single(store.Due(Now));
        Assert.Equal("90k €", second.Job.Salary);
        store.MarkSent(second, "2", Now);
        Assert.Equal("sent", store.Find(Job.Id)!.NotificationStatus);
    }

    [Fact]
    public void Reverting_to_a_previous_version_is_a_new_change_event()
    {
        Apply(Job);
        store.MarkSent(Assert.Single(store.Due(Now)), "1", Now);
        Apply(Job with { Skills = "C#; SQL" });
        store.MarkSent(Assert.Single(store.Due(Now)), "2", Now);
        Assert.Equal(1, Apply(Job));
        Assert.Equal(3, Assert.Single(store.Due(Now)).Revision);
    }

    [Fact]
    public async Task Rate_limits_pause_the_entire_dispatcher_without_losing_events()
    {
        Apply(Job, Job with { Id = "other", Url = "https://jobs.instaffo.com/de/job/other" });
        var notifier = new FakeNotifier(new(false, ErrorCode: "http_429", RetryAfter: TimeSpan.FromSeconds(60), RateLimited: true),
            new(true, "1"), new(true, "2"));
        var dispatcher = Dispatcher(store, notifier);
        Assert.Equal(0, await dispatcher.DrainAsync(Now, default));
        Assert.Equal(0, await dispatcher.DrainAsync(Now.AddSeconds(30), default));
        var afterRestart = Dispatcher(new JobStore(path), notifier);
        Assert.Equal(0, await afterRestart.DrainAsync(Now.AddSeconds(30), default));
        Assert.Equal(1, notifier.Calls);
        Assert.Equal(2, await dispatcher.DrainAsync(Now.AddSeconds(60), default));
        Assert.Empty(store.Due(Now.AddDays(1)));
    }

    [Fact]
    public async Task Concurrent_dispatch_calls_do_not_send_the_same_event_twice()
    {
        Apply(Job);
        var notifier = new BlockingNotifier();
        var dispatcher = Dispatcher(store, notifier);
        var first = dispatcher.DrainAsync(Now, default);
        await notifier.Entered.Task;
        Assert.Equal(0, await dispatcher.DrainAsync(Now, default));
        notifier.Release.SetResult();
        Assert.Equal(1, await first);
        Assert.Equal(1, notifier.Calls);
    }

    [Fact]
    public async Task Successful_send_with_exhausted_bucket_acknowledges_event_and_persists_pause()
    {
        Apply(Job, Job with { Id = "other", Url = "https://jobs.instaffo.com/de/job/other" });
        var notifier = new FakeNotifier(new(true, "1", RetryAfter: TimeSpan.FromSeconds(5)), new(true, "2"));
        Assert.Equal(1, await Dispatcher(store, notifier).DrainAsync(Now, default));
        Assert.Equal("sent", store.Find(Job.Id)!.NotificationStatus);
        var afterRestart = Dispatcher(new JobStore(path), notifier);
        Assert.Equal(0, await afterRestart.DrainAsync(Now.AddSeconds(4), default));
        Assert.Equal(1, await afterRestart.DrainAsync(Now.AddSeconds(5), default));
        Assert.Empty(store.Due(Now.AddDays(1)));
    }

    private int Apply(params Job[] jobs) => store.Apply(new(jobs, true), Now);
    private static OutboxDispatcher Dispatcher(JobStore s, INotifier n) => new(s, n, NullLogger<OutboxDispatcher>.Instance, new FrozenClock());

    private sealed class FrozenClock : TimeProvider { public override long GetTimestamp() => 0; }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        foreach (var file in new[] { path, path + "-wal", path + "-shm" }) File.Delete(file);
    }

    private sealed class FakeNotifier(params DeliveryResult[] results) : INotifier
    {
        private readonly Queue<DeliveryResult> results = new(results);
        public int Calls { get; private set; }
        public Task<DeliveryResult> SendAsync(PendingNotification notification, CancellationToken cancellationToken)
        { Calls++; return Task.FromResult(results.Dequeue()); }
    }

    private sealed class BlockingNotifier : INotifier
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls { get; private set; }
        public async Task<DeliveryResult> SendAsync(PendingNotification notification, CancellationToken cancellationToken)
        { Calls++; Entered.SetResult(); await Release.Task.WaitAsync(cancellationToken); return new(true, "1"); }
    }
}
