namespace Instaffo.Monitor;

internal readonly record struct PollingCadence(int DaySeconds, int? NightSeconds = null)
{
    private static readonly TimeSpan NightStart = new(23, 59, 0);
    private static readonly TimeSpan NightEnd = TimeSpan.FromHours(4);

    public (int Seconds, TimeSpan UntilChange) At(DateTimeOffset now)
    {
        if (NightSeconds is not int nightSeconds) return (DaySeconds, TimeSpan.MaxValue);
        var utc = now.UtcDateTime;
        var time = utc.TimeOfDay;
        if (time >= NightStart) return (nightSeconds, utc.Date.AddDays(1) + NightEnd - utc);
        if (time < NightEnd) return (nightSeconds, utc.Date + NightEnd - utc);
        return (DaySeconds, utc.Date + NightStart - utc);
    }

    public TimeSpan UntilNextCheck(DateTimeOffset now, TimeSpan elapsed)
    {
        var (seconds, untilChange) = At(now);
        var remaining = TimeSpan.FromSeconds(seconds) - elapsed;
        if (remaining <= TimeSpan.Zero) return TimeSpan.Zero;
        return remaining < untilChange ? remaining : untilChange;
    }
}
