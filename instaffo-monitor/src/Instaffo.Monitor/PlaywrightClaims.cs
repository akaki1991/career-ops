using System.Diagnostics;
using System.Text.Json;
using Microsoft.Playwright;

namespace Instaffo.Monitor;

public sealed partial class PlaywrightJobSource
{
    private const string ClaimsEndpoint = "https://app.instaffo.com/flexsourcer/api/v1/job_claims";

    public Task<ClaimSnapshot> ReadClaimsAsync(CancellationToken cancellationToken) => InSessionAsync(async () =>
    {
        var rows = await ReadPagesAsync("job_claims", "jobClaims", ClaimParser.Claim,
            c => c.ClaimId, c => $"{c.ClaimId}|{c.Job.Id}|{c.AffiliateUrl}|{c.ClaimedAt:O}|{ClaimPolicy.HeldPriority(c.Job)}", cancellationToken);
        var snapshot = new ClaimSnapshot(rows, true);
        ClaimPolicy.Validate(snapshot);
        return snapshot;
    }, cancellationToken);

    public Task<LinkSnapshot> ReadSourcingLinksAsync(CancellationToken cancellationToken) => InSessionAsync(async () =>
    {
        var rows = await ReadPagesAsync("sourcing_links", "sourcingLinks", ClaimParser.Link,
            l => l.Code, l => $"{l.Code}|{l.JobId}|{l.ShortUrl}|{l.LongUrl}", cancellationToken);
        return new LinkSnapshot(rows, true);
    }, cancellationToken);

    private async Task<IReadOnlyList<T>> ReadPagesAsync<T>(string route, string key, Func<JsonElement, T> parse,
        Func<T, string> id, Func<T, string> signature, CancellationToken ct)
    {
        async Task<(T[] Rows, PoolMeta Meta)> Fetch(int pageNumber)
        {
            polling?.Check();
            var response = await context!.APIRequest.GetAsync($"https://app.instaffo.com/flexsourcer/api/v1/{route}?page={pageNumber}",
                new() { MaxRedirects = 0, MaxRetries = 0, Timeout = 15000, FailOnStatusCode = false }).WaitAsync(ct);
            try
            {
                CheckRequestStatus(response.Status, response.Headers, route);
                using var json = JsonDocument.Parse(await response.TextAsync().WaitAsync(ct));
                var array = json.RootElement.GetProperty(key);
                var meta = ClaimParser.Meta(json.RootElement, array.GetArrayLength());
                if (meta.Page != pageNumber || meta.TotalPages > settings.MaxPages) throw new SourceException("assignment_or_link_page_limit");
                return (array.EnumerateArray().Select(parse).ToArray(), meta);
            }
            catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
            { throw new SourceException("assignment_or_link_schema_changed"); }
            finally { await response.DisposeAsync(); }
        }
        var first = await Fetch(1);
        var rows = new List<T>(first.Rows);
        for (var pageNumber = 2; pageNumber <= first.Meta.TotalPages; pageNumber++)
        {
            var next = await Fetch(pageNumber);
            if (next.Meta != first.Meta with { Page = pageNumber }) throw new SourceException("assignment_or_link_pagination_changed");
            rows.AddRange(next.Rows);
        }
        var verification = await Fetch(1);
        if (verification.Meta != first.Meta || !verification.Rows.Select(signature).SequenceEqual(first.Rows.Select(signature))
            || rows.Count != first.Meta.TotalResults || rows.Select(id).Distinct(StringComparer.Ordinal).Count() != rows.Count)
            throw new SourceException("assignment_or_link_snapshot_changed");
        return rows;
    }

    public async Task<ClaimResult> ClaimAsync(string jobId, CancellationToken cancellationToken)
    {
        if (!settings.AutoClaimEnabled || settings.DryRun) return new(ClaimOutcome.Rejected, Code: "automatic_claiming_disabled");
        if (!Guid.TryParse(jobId, out _)) return new(ClaimOutcome.Rejected, Code: "invalid_job_id");
        // Preparing authentication is safe to retry; the actual POST below is never automatically retried.
        return await InSessionAsync(async () =>
        {
            var headers = await ClaimHeadersAsync(cancellationToken);
            polling?.Check();
            cancellationToken.ThrowIfCancellationRequested();
            IAPIResponse? response = null;
            try
            {
                var started = Stopwatch.GetTimestamp();
                response = await context!.APIRequest.PostAsync(ClaimsEndpoint, new()
                {
                    DataObject = new { job_uuid = jobId }, Headers = headers, MaxRedirects = 0, MaxRetries = 0,
                    Timeout = 15000, FailOnStatusCode = false
                }).WaitAsync(cancellationToken);
                logger.LogInformation("Claim response for job {JobId}: HTTP {Status} in {DurationMs:F0}ms",
                    jobId, response.Status, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                if (DefiniteRejection(response.Status))
                    return new ClaimResult(ClaimOutcome.Rejected, Code: $"claim_http_{response.Status}", RetryAfter: RetryAfter(response, "claim"));
                if (response.Status is < 200 or >= 300) return new ClaimResult(ClaimOutcome.Uncertain, Code: $"claim_http_{response.Status}");
                using var json = JsonDocument.Parse(await response.TextAsync().WaitAsync(cancellationToken));
                var claim = ClaimParser.Claim(json.RootElement.GetProperty("jobClaim"));
                return claim.Job.Id == jobId ? new ClaimResult(ClaimOutcome.Confirmed, claim)
                    : new ClaimResult(ClaimOutcome.Uncertain, Code: "claim_job_mismatch");
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                return new ClaimResult(ClaimOutcome.Uncertain, Code: error is OperationCanceledException ? "claim_interrupted" : "claim_response_unconfirmed");
            }
            finally { if (response is not null) { try { await response.DisposeAsync(); } catch { } } }
        }, cancellationToken);
    }

    public async Task<ReleaseResult> ReleaseAsync(string claimId, CancellationToken cancellationToken)
    {
        if (!settings.CanReplaceClaims) return new(ClaimOutcome.Rejected, "automatic_replacement_disabled");
        if (!Guid.TryParse(claimId, out _)) return new(ClaimOutcome.Rejected, "invalid_claim_id");
        return await InSessionAsync(async () =>
        {
            var headers = await ClaimHeadersAsync(cancellationToken);
            polling?.Check();
            cancellationToken.ThrowIfCancellationRequested();
            var response = await context!.APIRequest.DeleteAsync($"{ClaimsEndpoint}/{claimId}", new()
            {
                Headers = headers, MaxRedirects = 0, MaxRetries = 0, Timeout = 15000, FailOnStatusCode = false
            }).WaitAsync(cancellationToken);
            try
            {
                if (response.Status is >= 200 and < 300) return new ReleaseResult(ClaimOutcome.Confirmed);
                // A missing claim can already have been released. Confirm it through the assignment list.
                var outcome = response.Status != 404 && DefiniteRejection(response.Status)
                    ? ClaimOutcome.Rejected : ClaimOutcome.Uncertain;
                return new ReleaseResult(outcome, $"release_http_{response.Status}", RetryAfter(response, "release"));
            }
            finally { await response.DisposeAsync(); }
        }, cancellationToken);
    }

    private async Task<Dictionary<string, string>> ClaimHeadersAsync(CancellationToken ct)
    {
        var headers = new Dictionary<string, string>
        {
            ["Origin"] = "https://app.instaffo.com", ["Referer"] = settings.PoolUrl, ["Accept"] = "application/json"
        };
        var token = await page!.Locator("meta[name='csrf-token']").GetAttributeAsync("content", new() { Timeout = 1000 })
            .ContinueWith(t => t.Status == TaskStatus.RanToCompletion ? t.Result : null, TaskScheduler.Default).WaitAsync(ct);
        if (!string.IsNullOrWhiteSpace(token)) headers["X-CSRF-Token"] = token;
        return headers;
    }

    private static bool DefiniteRejection(int status) => status is >= 400 and < 500 and not 408;

    private TimeSpan? RetryAfter(IAPIResponse response, string operation)
    {
        if (response.Status != 429) return null;
        try { CheckRequestStatus(response.Status, response.Headers, operation); }
        catch (SourceException error) { return error.RetryAfter; }
        return null;
    }
}
