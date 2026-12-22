using System.Collections.Concurrent;
using System.Globalization;
using System.Threading.Channels;
using Instaffo.Monitor;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Instaffo.Monitor.Tests;

public sealed class PollingScheduleTests
{
    private static readonly PollingCadence Remote = new(2, 4);

    [Theory]
    [InlineData("2026-11-17T23:58:59.999Z", 2)]
    [InlineData("2026-11-17T23:59:00Z", 4)]
    [InlineData("2026-11-18T00:00:00Z", 4)]
    [InlineData("2026-11-18T03:59:59.999Z", 4)]
    [InlineData("2026-11-18T04:00:00Z", 2)]
    [InlineData("2026-11-18T03:59:00+04:00", 4)]
    [InlineData("2026-11-18T08:00:00+04:00", 2)]
    public void Selects_the_interval_at_each_utc_boundary(string time, int expected)
    {
        var date = Parse(time);
        Assert.Equal(expected, Remote.At(date).Seconds);
        Assert.Equal(20, new PollingCadence(20).At(date).Seconds);
    }

    [Fact]
    public async Task Overnight_boundary_extends_the_pending_wait()
    {
        await WithSchedulerAsync("2026-11-17T23:58:59Z", async (clock, starts, ct) =>
        {
            (await clock.NextTimerAsync(ct)).Fire(1);
            var next = await clock.NextTimerAsync(ct);
            Assert.Single(starts);
            next.Fire(3);
            Assert.Equal(TimeSpan.FromSeconds(4), (await clock.NextTimerAsync(ct)).Delay);
            Assert.Equal(Parse("2026-11-17T23:59:03Z"), starts.Last());
        });
    }

    [Fact]
    public async Task Morning_boundary_shortens_the_pending_wait()
    {
        await WithSchedulerAsync("2026-11-18T03:59:57Z", async (clock, starts, ct) =>
        {
            (await clock.NextTimerAsync(ct)).Fire(3);
            Assert.Equal(TimeSpan.FromSeconds(2), (await clock.NextTimerAsync(ct)).Delay);
            Assert.Equal(2, starts.Count);
            Assert.Equal(Parse("2026-11-18T04:00:00Z"), starts.Last());
        });
    }

    [Fact]
    public async Task A_cycle_crossing_the_boundary_finishes_before_the_next_check()
    {
        await WithSchedulerAsync("2026-11-17T23:58:59.500Z", async (clock, starts, ct) =>
        {
            var next = await clock.NextTimerAsync(ct);
            Assert.Single(starts);
            next.Fire(3);
            Assert.Equal(TimeSpan.FromSeconds(4), (await clock.NextTimerAsync(ct)).Delay);
            Assert.Equal(Parse("2026-11-17T23:59:03.500Z"), starts.Last());
        }, (clock, _, cycle) => { if (cycle == 1) clock.Advance(TimeSpan.FromSeconds(1)); });
    }

    [Fact]
    public async Task Restart_in_the_overnight_window_uses_the_night_interval_immediately()
    {
        await WithSchedulerAsync("2026-11-18T02:00:00Z", async (clock, starts, ct) =>
        {
            Assert.Equal(TimeSpan.FromSeconds(4), (await clock.NextTimerAsync(ct)).Delay);
            Assert.Equal(Parse("2026-11-18T02:00:00Z"), Assert.Single(starts));
        });
    }

    [Fact]
    public async Task Retry_after_takes_precedence_over_the_morning_switch()
    {
        await WithSchedulerAsync("2026-11-18T03:59:58Z", async (clock, starts, ct) =>
        {
            var retry = await clock.NextTimerAsync(ct);
            Assert.Single(starts);
            retry.Fire(6);
            Assert.Equal(TimeSpan.FromSeconds(2), (await clock.NextTimerAsync(ct)).Delay);
            Assert.Equal(Parse("2026-11-18T04:00:04Z"), starts.Last());
        }, (_, polling, cycle) =>
        {
            if (cycle != 1) return;
            var retry = TimeSpan.FromSeconds(6);
            polling.Pause(retry);
            throw new SourceException("source_rate_limited", retry);
        });
    }

    private static async Task WithSchedulerAsync(string start,
        Func<StepClock, ConcurrentQueue<DateTimeOffset>, CancellationToken, Task> test,
        Action<StepClock, InstaffoPollingState, int>? run = null)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var clock = new StepClock(Parse(start));
        using var polling = new InstaffoPollingState(clock);
        var starts = new ConcurrentQueue<DateTimeOffset>();
        var loop = PollingSchedule.RunAsync("Test remote", Remote, new Settings(), polling, NullLogger.Instance, _ =>
        {
            starts.Enqueue(clock.GetUtcNow());
            run?.Invoke(clock, polling, starts.Count);
            return Task.CompletedTask;
        }, timeout.Token, clock);
        try { await test(clock, starts, timeout.Token); }
        finally
        {
            await timeout.CancelAsync();
            await loop;
        }
    }

    private static DateTimeOffset Parse(string time) => DateTimeOffset.Parse(time, CultureInfo.InvariantCulture);

    private sealed class StepClock(DateTimeOffset start) : TimeProvider
    {
        private readonly Channel<StepTimer> timers = Channel.CreateUnbounded<StepTimer>();
        private long ticks = start.UtcTicks;
        public override DateTimeOffset GetUtcNow() => new(GetTimestamp(), TimeSpan.Zero);
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref ticks);
        public void Advance(TimeSpan time) => Interlocked.Add(ref ticks, time.Ticks);
        public ValueTask<StepTimer> NextTimerAsync(CancellationToken ct) => timers.Reader.ReadAsync(ct);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new StepTimer(this, callback, state, dueTime);
            timers.Writer.TryWrite(timer);
            return timer;
        }
    }

    private sealed class StepTimer(StepClock clock, TimerCallback callback, object? state, TimeSpan delay) : ITimer
    {
        public TimeSpan Delay => delay;
        public void Fire(int seconds)
        {
            Assert.Equal(TimeSpan.FromSeconds(seconds), Delay);
            clock.Advance(Delay);
            callback(state);
        }
        public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
