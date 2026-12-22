using System.Net;
using System.Text;
using System.Text.Json;
using Instaffo.Monitor;
using Xunit;

namespace Instaffo.Monitor.Tests;

public sealed class DiscordTests
{
    private static PendingNotification Item(Job? job = null) => new(1, "job", 1, NotificationKind.New,
        job ?? new("job", "https://jobs.instaffo.com/de/job/test", "Engineer", "Company"), 0, DateTimeOffset.UtcNow);
    private static readonly Settings Settings = new() { WebhookUrl = "https://discord.com/api/webhooks/123/test-token" };

    [Fact]
    public async Task Sends_embed_with_confirmation_and_mentions_disabled()
    {
        var handler = new StubHandler(async request =>
        {
            Assert.Contains("wait=true", request.RequestUri!.Query);
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            Assert.Empty(json.RootElement.GetProperty("allowed_mentions").GetProperty("parse").EnumerateArray());
            var embed = json.RootElement.GetProperty("embeds")[0];
            Assert.Contains("🔴 New job", embed.GetProperty("title").GetString());
            Assert.Equal("https://jobs.instaffo.com/de/job/test", embed.GetProperty("url").GetString());
            Assert.Single(embed.GetProperty("fields").EnumerateArray());
            return Response(HttpStatusCode.OK, "{\"id\":\"123\"}");
        });
        var result = await new DiscordNotifier(new(handler), Settings).SendAsync(Item(), default);
        Assert.True(result.Success);
        Assert.Equal("123", result.MessageId);
    }

    [Fact]
    public async Task Honors_discord_fractional_retry_after()
    {
        var notifier = new DiscordNotifier(new(new StubHandler(_ => Task.FromResult(Response(
            HttpStatusCode.TooManyRequests, "{\"retry_after\":2.5,\"global\":true}")))), Settings);
        var result = await notifier.SendAsync(Item(), default);
        Assert.True(result.RateLimited);
        Assert.Equal(TimeSpan.FromSeconds(2.5), result.RetryAfter);
    }

    [Fact]
    public async Task Exhausted_bucket_on_success_pauses_until_reset()
    {
        var handler = new StubHandler(_ =>
        {
            var response = Response(HttpStatusCode.OK, "{\"id\":\"123\"}");
            response.Headers.Add("X-RateLimit-Remaining", "0");
            response.Headers.Add("X-RateLimit-Reset-After", "2.5");
            return Task.FromResult(response);
        });
        var result = await new DiscordNotifier(new(handler), Settings).SendAsync(Item(), default);
        Assert.True(result.Success);
        Assert.Equal(TimeSpan.FromSeconds(2.5), result.RetryAfter);
    }

    [Theory]
    [InlineData(500, "{}")]
    [InlineData(401, "{}")]
    [InlineData(200, "{}")]
    [InlineData(200, "{\"id\":123}")]
    [InlineData(200, "invalid json")]
    [InlineData(204, "")]
    public async Task Failures_are_not_acknowledged(int status, string body)
    {
        var notifier = new DiscordNotifier(new(new StubHandler(_ => Task.FromResult(Response((HttpStatusCode)status, body)))), Settings);
        Assert.False((await notifier.SendAsync(Item(), default)).Success);
    }

    [Fact]
    public void All_fields_fit_discord_total_embed_limit()
    {
        var huge = new string('x', 9000);
        var job = new Job("id", "https://jobs.instaffo.com/de/job/test", huge, huge, huge, huge, huge, huge, huge, huge, huge, huge);
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(DiscordEmbed.Create(Item(job))));
        var embed = json.RootElement.GetProperty("embeds")[0];
        var length = embed.GetProperty("title").GetString()!.Length + embed.GetProperty("description").GetString()!.Length
            + embed.GetProperty("footer").GetProperty("text").GetString()!.Length
            + embed.GetProperty("fields").EnumerateArray().Sum(f => f.GetProperty("name").GetString()!.Length + f.GetProperty("value").GetString()!.Length);
        Assert.True(length <= 6000, $"Embed has {length} characters");
    }

    [Theory]
    [InlineData(NotificationKind.New, true, "123k €", "123k € / 🔴 not public")]
    [InlineData(NotificationKind.Changed, true, "123k €", "123k € / 🔴 not public")]
    [InlineData(NotificationKind.Reappeared, true, "123k €", "123k € / 🔴 not public")]
    [InlineData(NotificationKind.ClaimSaved, true, "123k €", "123k € / 🔴 not public")]
    [InlineData(NotificationKind.New, false, "123k €", "123k €")]
    [InlineData(NotificationKind.ClaimSaved, false, "123k €", "123k €")]
    [InlineData(NotificationKind.New, true, null, "🔴 not public")]
    public void Alerts_show_salary_amounts_and_mark_nonpublic_salary(
        NotificationKind kind, bool isPrivate, string? amount, string expected)
    {
        var job = Item().Job with { Salary = amount, SalaryPrivate = isPrivate };
        var notification = Item(job) with
        {
            Kind = kind,
            Claim = new("claim-id", "https://app.instaffo.com/l/test", DateTimeOffset.UtcNow, "manual")
        };
        var payload = JsonSerializer.Serialize(DiscordEmbed.Create(notification));
        using var json = JsonDocument.Parse(payload);
        var fields = json.RootElement.GetProperty("embeds")[0].GetProperty("fields");
        var salary = Assert.Single(fields.EnumerateArray(), field => field.GetProperty("name").GetString() == "Salary");
        Assert.Equal(expected, salary.GetProperty("value").GetString());
    }

    [Fact]
    public void Stable_identity_ignores_job_slug_and_tracking_parameters()
    {
        var url = PlaywrightJobSource.CanonicalUrl("https://jobs.instaffo.com/de/job/engineer-3b244571b093?utm_source=test");
        Assert.DoesNotContain('?', url);
        Assert.Equal(PlaywrightJobSource.Identity(url), PlaywrightJobSource.Identity("https://jobs.instaffo.com/de/job/updated-title-3b244571b093"));
    }

    [Theory]
    [InlineData("http://discord.com/api/webhooks/123/token")]
    [InlineData("https://evil.test/api/webhooks/123/token")]
    [InlineData("https://discord.com.evil.test/api/webhooks/123/token")]
    [InlineData("https://discord.com/api/webhooks")]
    public void Rejects_invalid_webhook_targets(string uri) => Assert.False(Instaffo.Monitor.Settings.IsDiscordWebhook(uri));

    private static HttpResponseMessage Response(HttpStatusCode status, string body) => new(status)
    { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request);
    }
}
