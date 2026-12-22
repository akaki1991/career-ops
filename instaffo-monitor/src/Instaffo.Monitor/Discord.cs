using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Globalization;

namespace Instaffo.Monitor;

public sealed record DeliveryResult(bool Success, string? MessageId = null, string? ErrorCode = null,
    TimeSpan? RetryAfter = null, bool RateLimited = false);

public interface INotifier
{
    Task<DeliveryResult> SendAsync(PendingNotification notification, CancellationToken cancellationToken);
}

public static class DiscordEmbed
{
    public static object Create(PendingNotification item)
    {
        if (item.Kind is NotificationKind.ClaimSaved or NotificationKind.ClaimAttention) return CreateClaim(item);
        var job = item.Job;
        var label = item.Kind == NotificationKind.New ? "🔴 New job" : "🟡 Previously seen job";
        var reason = item.Kind switch { NotificationKind.Changed => "Materially changed", NotificationKind.Reappeared => "Reappeared", _ => "First seen" };
        var fields = new List<object>();
        void Field(string name, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value)) fields.Add(new { name, value = Truncate(value, 600), inline = false });
        }
        Field("Company", job.Company);
        Field("Location", job.Location);
        Field("Work arrangement", job.WorkArrangement);
        Field("Salary", SalaryText(job));
        Field("Experience", job.Experience);
        Field("Skills", job.Skills);
        Field("Languages", job.Languages);
        Field("Requirements", job.Requirements);
        return new
        {
            allowed_mentions = new { parse = Array.Empty<string>() },
            embeds = new[] { new {
                title = Truncate($"{label} — {job.Title}", 256), url = job.Url,
                description = string.IsNullOrWhiteSpace(job.Description) ? null : Truncate(job.Description, 700),
                color = item.Kind == NotificationKind.New ? 0xE53935 : 0xFDD835,
                fields, footer = new { text = $"{reason} • Event {item.Id} • Revision {item.Revision}" }
            } }
        };
    }

    private static object CreateClaim(PendingNotification item)
    {
        var notice = item.Claim ?? throw new InvalidOperationException("Missing claim notification payload.");
        var attention = item.Kind == NotificationKind.ClaimAttention;
        var title = attention ? "⚠️ Automatic claiming paused" : "✅ Claim saved";
        var fields = new List<object> { new { name = "Company", value = Truncate(item.Job.Company, 600), inline = false } };
        if (!string.IsNullOrWhiteSpace(notice.AccountName))
            fields.Add(new { name = "Account", value = Truncate(notice.AccountName, 200), inline = true });
        if (!attention)
        {
            if (!ClaimPolicy.ValidAffiliateUrl(notice.AffiliateUrl)) throw new InvalidOperationException("Unverified affiliate URL.");
            fields.Add(new { name = "Affiliate URL", value = notice.AffiliateUrl!, inline = false });
            fields.Add(new { name = "Claim date", value = notice.ClaimedAt!.Value.ToString("u"), inline = true });
            fields.Add(new { name = "Source", value = notice.Origin, inline = true });
            var salary = SalaryText(item.Job);
            if (!string.IsNullOrWhiteSpace(salary))
                fields.Add(new { name = "Salary", value = Truncate(salary, 600), inline = false });
        }
        return new
        {
            allowed_mentions = new { parse = Array.Empty<string>() },
            embeds = new[] { new {
                title = Truncate($"{title} — {item.Job.Title}", 256),
                url = attention ? null : notice.AffiliateUrl,
                description = attention ? "A claim submission could not be confirmed. New claims are paused while the app checks your assignments. Review the local page if this remains unresolved." : null,
                color = attention ? 0xF59E0B : 0x16A34A, fields,
                footer = new { text = $"Claim event {item.Id} • {notice.ClaimId}" }
            } }
        };
    }

    private static string? SalaryText(Job job)
    {
        if (!job.SalaryPrivate) return job.Salary;
        const string suffix = " / 🔴 not public";
        return string.IsNullOrWhiteSpace(job.Salary)
            ? "🔴 not public"
            : Truncate(job.Salary, 600 - suffix.Length) + suffix;
    }

    public static string Truncate(string text, int limit)
    {
        if (text.Length <= limit) return text;
        var length = limit - 1;
        if (char.IsHighSurrogate(text[length - 1])) length--;
        return text[..length] + "…";
    }
}

public sealed class DiscordNotifier(HttpClient client, Settings settings, RateLimitRecorder? rateLimits = null) : INotifier
{
    public async Task<DeliveryResult> SendAsync(PendingNotification notification, CancellationToken cancellationToken)
    {
        // wait=true requests server confirmation. Never log this URI or response bodies.
        var uri = new UriBuilder(settings.WebhookUrl!);
        var query = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Where(p => !p.StartsWith("wait=", StringComparison.OrdinalIgnoreCase));
        uri.Query = string.Join('&', query.Append("wait=true"));
        try
        {
            using var response = await client.PostAsJsonAsync(uri.Uri,
                DiscordEmbed.Create(notification), cancellationToken);
            var observedAt = DateTimeOffset.UtcNow;
            var retry = response.Headers.RetryAfter?.Delta
                ?? (response.Headers.RetryAfter?.Date is { } date ? date - observedAt : null);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                double? bodyRetry = null;
                bool? global = null;
                try
                {
                    using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
                    if (json.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        if (json.RootElement.TryGetProperty("retry_after", out var seconds) && seconds.ValueKind == JsonValueKind.Number
                            && seconds.TryGetDouble(out var value) && double.IsFinite(value) && value > 0)
                            bodyRetry = value;
                        if (json.RootElement.TryGetProperty("global", out var flag) && flag.ValueKind is JsonValueKind.True or JsonValueKind.False)
                            global = flag.GetBoolean();
                    }
                }
                catch (JsonException) { }
                if (bodyRetry.HasValue) retry = TimeSpan.FromSeconds(Math.Min(bodyRetry.Value, 86400));
                var delay = retry ?? TimeSpan.FromSeconds(60);
                rateLimits?.Record(observedAt, "discord", "webhook", delay < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : delay,
                    !retry.HasValue, RateLimitRecorder.ReadHeaders(response.Headers), bodyRetry, global, notification.AccountId);
                return new(false, ErrorCode: "http_429", RetryAfter: delay, RateLimited: true);
            }
            if (!response.IsSuccessStatusCode) return new(false, ErrorCode: $"http_{(int)response.StatusCode}", RetryAfter: retry);
            if (response.StatusCode == HttpStatusCode.NoContent) return new(false, ErrorCode: "missing_confirmation");
            using var body = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
            if (!body.RootElement.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(id.GetString()))
                return new(false, ErrorCode: "missing_message_id");
            TimeSpan? bucketPause = null;
            if (response.Headers.TryGetValues("X-RateLimit-Remaining", out var remaining) && remaining.FirstOrDefault() == "0"
                && response.Headers.TryGetValues("X-RateLimit-Reset-After", out var reset)
                && double.TryParse(reset.FirstOrDefault(), NumberStyles.Float, CultureInfo.InvariantCulture, out var resetSeconds)
                && double.IsFinite(resetSeconds) && resetSeconds > 0)
                bucketPause = TimeSpan.FromSeconds(Math.Min(resetSeconds, 86400));
            return new(true, id.GetString(), RetryAfter: bucketPause);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        { return new(false, ErrorCode: "timeout"); }
        catch (HttpRequestException) { return new(false, ErrorCode: "network"); }
        catch (JsonException) { return new(false, ErrorCode: "invalid_confirmation"); }
    }
}

public sealed class OutboxDispatcher(INotificationStore store, INotifier notifier, ILogger<OutboxDispatcher> logger, TimeProvider? timeProvider = null)
{
    private readonly SemaphoreSlim gate = new(1, 1);

    public async Task<int> DrainAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (!await gate.WaitAsync(0, cancellationToken)) return 0;
        try
        {
            if (now < store.DeliveryNotBefore()) return 0;
            var clock = timeProvider ?? TimeProvider.System;
            var started = clock.GetTimestamp();
            var sent = 0;
            foreach (var item in store.Due(now))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var result = await notifier.SendAsync(item, cancellationToken);
                var observedAt = now + clock.GetElapsedTime(started);
                if (result.Success)
                {
                    store.MarkSent(item, result.MessageId, observedAt);
                    logger.LogInformation("Delivered event {EventId} ({Kind})", item.Id, item.Kind);
                    sent++;
                    if (result.RetryAfter is { } pause && pause > TimeSpan.Zero)
                    {
                        store.DelayDeliveryUntil(observedAt + pause);
                        break;
                    }
                }
                else
                {
                    var delay = result.RetryAfter ?? TimeSpan.FromSeconds(Math.Min(3600, 5 * Math.Pow(2, Math.Min(item.Attempts, 10))));
                    if (delay < TimeSpan.FromSeconds(1)) delay = TimeSpan.FromSeconds(1);
                    store.Retry(item, observedAt + delay, result.ErrorCode ?? "unknown");
                    logger.LogWarning("Event {EventId} delivery failed ({Code}); retry in {Seconds}s",
                        item.Id, result.ErrorCode, delay.TotalSeconds);
                    if (result.RateLimited) { store.DelayDeliveryUntil(observedAt + delay); break; }
                }
            }
            return sent;
        }
        finally { gate.Release(); }
    }
}
