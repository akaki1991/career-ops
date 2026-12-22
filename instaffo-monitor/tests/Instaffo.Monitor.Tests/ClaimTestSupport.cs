using Instaffo.Monitor;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace Instaffo.Monitor.Tests;

internal sealed class ClaimDatabase : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"instaffo-claims-{Guid.NewGuid():N}.db");
    public JobStore Pool { get; }
    public ClaimStore Claims { get; }
    public static readonly DateTimeOffset Now = new(2026, 11, 6, 10, 0, 0, TimeSpan.Zero);
    public ClaimDatabase(bool establishBaseline = true)
    {
        Pool = new(Path);
        Pool.Initialize();
        if (establishBaseline) Pool.Apply(new([], true), Now.AddDays(-3));
        Claims = new(Path);
    }
    public ClaimCoordinator Coordinator(FakeInstaffo client, bool enabled = true) => new(client, Claims,
        new() { AutoClaimEnabled = enabled }, NullLogger<ClaimCoordinator>.Instance, new FixedClock());
    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        foreach (var file in new[] { Path, Path + "-wal", Path + "-shm", Path + ".exports.db", Path + ".exports.db-wal", Path + ".exports.db-shm", Path + ".pre-accounts.db" })
            File.Delete(file);
        var keyDirectory = Path + ".keys";
        if (Directory.Exists(keyDirectory))
        {
            foreach (var key in Directory.GetFiles(keyDirectory, "key-*.xml")) File.Delete(key);
            Directory.Delete(keyDirectory);
        }
    }
    private sealed class FixedClock : TimeProvider { public override DateTimeOffset GetUtcNow() => Now; }
}

internal static class ClaimFixtures
{
    public static Job Job(int n, string city = "Berlin", WorkModes modes = WorkModes.Remote, string countryCode = "DE") =>
        new($"00000000-0000-0000-0000-{n:000000000000}", $"https://jobs.instaffo.com/de/job/engineer-{n:000000000000}",
            $"Software Engineer {n}", $"Company {n}", city, modes.ToString())
        {
            SourceLocations = [new(city, countryCode, countryCode == "DE" ? "Deutschland" : "United States")],
            WorkModes = modes,
            SourceRemoteType = modes.HasFlag(WorkModes.Remote) ? "listed_locations" : null
        };
    public static SourceClaim Claim(Job job, string? url = null) => new(Guid.NewGuid().ToString("D"), job,
        ClaimDatabase.Now.AddDays(-1), url ?? $"https://app.instaffo.com/l/{job.Id[^4..]}", "active");
}

internal sealed class FakeInstaffo : IClaimClient
{
    public List<SourceClaim> Assignments { get; } = [];
    public Dictionary<string, Job> Pool { get; } = [];
    public List<string> Submissions { get; } = [];
    public List<string> Releases { get; } = [];
    public int Reads { get; private set; }
    public bool Incomplete { get; set; }
    public Exception? ReadError { get; set; }
    public Action<int>? BeforeRead { get; set; }
    public Func<string, Task<ClaimResult>>? Submit { get; set; }
    public Func<string, Task<ReleaseResult>>? Release { get; set; }
    public LinkSnapshot Archive { get; set; } = new([], true);
    public Task<ClaimSnapshot> ReadClaimsAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested(); Reads++; BeforeRead?.Invoke(Reads);
        if (ReadError is not null) throw ReadError;
        return Task.FromResult(new ClaimSnapshot(Assignments.ToArray(), !Incomplete));
    }
    public Task<LinkSnapshot> ReadSourcingLinksAsync(CancellationToken ct) => Task.FromResult(Archive);
    public Task<ClaimResult> ClaimAsync(string jobId, CancellationToken ct)
    {
        Submissions.Add(jobId);
        if (Submit is not null) return Submit(jobId);
        if (Assignments.Count >= 5) return Task.FromResult(new ClaimResult(ClaimOutcome.Rejected, Code: "claim_http_409"));
        var claim = ClaimFixtures.Claim(Pool[jobId]) with { ClaimedAt = ClaimDatabase.Now };
        Assignments.Add(claim);
        return Task.FromResult(new ClaimResult(ClaimOutcome.Confirmed, claim));
    }
    public Task<ReleaseResult> ReleaseAsync(string claimId, CancellationToken ct)
    {
        Releases.Add(claimId);
        if (Release is not null) return Release(claimId);
        Assignments.RemoveAll(claim => claim.ClaimId == claimId);
        return Task.FromResult(new ReleaseResult(ClaimOutcome.Confirmed));
    }
    public Task<Snapshot> ReadPoolAsync(CancellationToken ct) =>
        Task.FromResult(new Snapshot(Pool.Values.Where(job => !Assignments.Any(claim => claim.Job.Id == job.Id)).ToArray(), true));
    public Snapshot AddPool(params Job[] jobs)
    { foreach (var job in jobs) Pool.Add(job.Id, job); return new(jobs, true); }
}
