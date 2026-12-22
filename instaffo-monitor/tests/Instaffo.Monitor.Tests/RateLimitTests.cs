using System.Net;
using System.Text.Json;
using Instaffo.Monitor;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Instaffo.Monitor.Tests;

public sealed class RateLimitTests
{
    [Fact]
    public async Task Instaffo_records_actual_response_once_and_shares_pause()
    {
        using var db = new ClaimDatabase();
        using var polling = new InstaffoPollingState();
        await using var source = new PlaywrightJobSource(new(), NullLogger<PlaywrightJobSource>.Instance, polling, Recorder(db));

        source.CheckRequestStatus(200, null, "full_pool");
        var before = DateTimeOffset.UtcNow;
        var headers = new Dictionary<string, string> { ["Retry-After"] = "12.5", ["Set-Cookie"] = "secret" };
        var error = Assert.Throws<SourceException>(() => source.CheckRequestStatus(429, headers, "remote_pool"));
        Assert.Equal(TimeSpan.FromSeconds(12.5), error.RetryAfter);
        Assert.Equal("source_rate_limit_pause", Assert.Throws<SourceException>(polling.Check).Message);
        Assert.Equal("source_rate_limit_pause", Assert.Throws<SourceException>(polling.Check).Message);

        db.Pool.Initialize(); // Reopening the existing volume keeps the observation.
        var row = Assert.Single(Read(db));
        Assert.InRange(row.ObservedAt, before, DateTimeOffset.UtcNow);
        Assert.Equal(("instaffo", "remote_pool", 429, 12.5, false),
            (row.Service, row.Operation, row.Status, row.Delay, row.Fallback));
        Assert.Equal("12.5", row.Headers["retry-after"]);
        Assert.Single(row.Headers);
    }

    [Fact]
    public async Task Browser_navigation_status_check_does_not_repeat_the_observation()
    {
        using var db = new ClaimDatabase();
        await using var source = new PlaywrightJobSource(new(), NullLogger<PlaywrightJobSource>.Instance, rateLimits: Recorder(db));
        var headers = new Dictionary<string, string> { ["Retry-After"] = "invalid" };
        Assert.Throws<SourceException>(() => source.CheckRequestStatus(429, headers, "browser_session"));
        Assert.Throws<SourceException>(() => source.CheckRequestStatus(429, headers, operation: null));
        var row = Assert.Single(Read(db));
        Assert.Equal("browser_session", row.Operation);
        Assert.Equal("invalid", row.Headers["retry-after"]);
        Assert.Equal(60, row.Delay);
        Assert.True(row.Fallback);
    }

    [Theory]
    [InlineData("{\"retry_after\":2.5,\"global\":true,\"message\":\"secret\"}", "9", 2.5, 2.5, true, false)]
    [InlineData("[]", "9", 9, null, null, false)]
    [InlineData("invalid JSON", null, 60, null, null, true)]
    public async Task Discord_records_rate_limit_metadata_and_keeps_the_retry(string body, string? retryHeader,
        double delay, double? bodyDelay, bool? global, bool fallback)
    {
        using var db = new ClaimDatabase();
        using var client = new HttpClient(new Reply(HttpStatusCode.TooManyRequests, body, retryHeader));
        var job = ClaimFixtures.Job(1);
        var pending = new PendingNotification(1, job.Id, 1, NotificationKind.New, job, 0, DateTimeOffset.UtcNow);
        var notifier = new DiscordNotifier(client, new() { WebhookUrl = "https://discord.com/api/webhooks/123/test-token" }, Recorder(db));
        var result = await notifier.SendAsync(pending, default);
        Assert.True(result.RateLimited);
        Assert.Equal(TimeSpan.FromSeconds(delay), result.RetryAfter);

        var row = Assert.Single(Read(db));
        Assert.Equal(("discord", "webhook", 429, delay, fallback), (row.Service, row.Operation, row.Status, row.Delay, row.Fallback));
        Assert.Equal(bodyDelay, row.BodyDelay);
        Assert.Equal(global, row.Global);
        Assert.Equal(retryHeader, row.Headers.GetValueOrDefault("retry-after"));
        Assert.Equal("0", row.Headers["x-ratelimit-remaining"]);
        Assert.DoesNotContain("set-cookie", row.Headers.Keys);
    }

    [Fact]
    public async Task Public_description_only_records_429_and_preserves_export_backoff()
    {
        using var db = new ClaimDatabase();
        var job = ClaimFixtures.Job(1);
        using var limitedClient = new HttpClient(new Reply(HttpStatusCode.TooManyRequests, "", "15"));
        using var failingClient = new HttpClient(new Reply(HttpStatusCode.ServiceUnavailable, "", "20"));
        var limited = await new PoolDescriptionSource(limitedClient, Recorder(db)).ReadAsync(job, default);
        var failed = await new PoolDescriptionSource(failingClient, Recorder(db)).ReadAsync(job, default);
        Assert.Equal(TimeSpan.FromSeconds(15), limited.RetryAfter);
        Assert.Equal(TimeSpan.FromSeconds(20), failed.RetryAfter);
        var row = Assert.Single(Read(db));
        Assert.Equal(("instaffo", "public_description", 429, 15d), (row.Service, row.Operation, row.Status, row.Delay));
    }

    [Fact]
    public async Task Broken_database_does_not_hide_a_rate_limit_response()
    {
        using var db = new ClaimDatabase();
        using (var connection = new SqliteConnection($"Data Source={db.Path}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "DROP TABLE rate_limit_events;";
            command.ExecuteNonQuery();
        }
        using var polling = new InstaffoPollingState();
        await using var source = new PlaywrightJobSource(new(), NullLogger<PlaywrightJobSource>.Instance, polling, Recorder(db));
        var error = Assert.Throws<SourceException>(() => source.CheckRequestStatus(429, null, "full_pool"));
        Assert.Equal(TimeSpan.FromMinutes(1), error.RetryAfter);
        Assert.True(polling.RemainingPause > TimeSpan.Zero);
    }

    private static RateLimitRecorder Recorder(ClaimDatabase db) => new(db.Pool, NullLogger<RateLimitRecorder>.Instance);

    private static List<Observation> Read(ClaimDatabase db)
    {
        using var connection = new SqliteConnection($"Data Source={db.Path};Mode=ReadOnly");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT observed_at_utc,service,operation,http_status,retry_delay_seconds,used_fallback,
                response_headers_json,body_retry_after_seconds,discord_global FROM rate_limit_events ORDER BY id;
            """;
        using var reader = command.ExecuteReader();
        var records = new List<Observation>();
        while (reader.Read())
            records.Add(new(reader.GetDateTimeOffset(0), reader.GetString(1), reader.GetString(2), reader.GetInt32(3),
                reader.GetDouble(4), reader.GetBoolean(5), JsonSerializer.Deserialize<Dictionary<string, string>>(reader.GetString(6))!,
                reader.IsDBNull(7) ? null : reader.GetDouble(7), reader.IsDBNull(8) ? null : reader.GetBoolean(8)));
        return records;
    }

    private sealed record Observation(DateTimeOffset ObservedAt, string Service, string Operation, int Status,
        double Delay, bool Fallback, Dictionary<string, string> Headers, double? BodyDelay, bool? Global);

    private sealed class Reply(HttpStatusCode status, string body, string? retryAfter) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(status) { Content = new StringContent(body) };
            if (retryAfter is not null) response.Headers.Add("Retry-After", retryAfter);
            response.Headers.Add("X-RateLimit-Remaining", "0");
            response.Headers.TryAddWithoutValidation("Set-Cookie", "secret");
            return Task.FromResult(response);
        }
    }
}
