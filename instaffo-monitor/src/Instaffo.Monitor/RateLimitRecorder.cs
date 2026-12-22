using System.Net.Http.Headers;
using Microsoft.Data.Sqlite;

namespace Instaffo.Monitor;

internal sealed record RateLimitEvent(DateTimeOffset ObservedAt, string Service, string Operation,
    TimeSpan RetryDelay, bool UsedFallback, IReadOnlyDictionary<string, string> ResponseHeaders,
    double? BodyRetryAfterSeconds, bool? DiscordGlobal);

public sealed class RateLimitRecorder(JobStore store, ILogger<RateLimitRecorder> logger)
{
    private static readonly HashSet<string> AllowedHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Retry-After", "RateLimit", "RateLimit-Policy", "RateLimit-Limit", "RateLimit-Remaining", "RateLimit-Reset",
        "X-RateLimit-Limit", "X-RateLimit-Remaining", "X-RateLimit-Reset", "X-RateLimit-Reset-After",
        "X-RateLimit-Scope", "X-RateLimit-Global"
    };

    internal void Record(DateTimeOffset observedAt, string service, string operation, TimeSpan delay, bool usedFallback,
        IEnumerable<KeyValuePair<string, string>>? headers, double? bodyRetryAfterSeconds = null, bool? discordGlobal = null,
        string? accountId = null)
    {
        var safeHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in headers ?? [])
            if (AllowedHeaders.Contains(name) && value.Length <= 256)
                safeHeaders[name.ToLowerInvariant()] = value;

        try
        {
            store.SaveRateLimit(new(observedAt, service, operation, delay, usedFallback, safeHeaders,
                bodyRetryAfterSeconds, discordGlobal), accountId);
        }
        catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Could not save HTTP 429 for {Service}/{Operation} ({ErrorType})",
                service, operation, error.GetType().Name);
        }
    }

    internal static IEnumerable<KeyValuePair<string, string>> ReadHeaders(HttpResponseHeaders headers) =>
        headers.NonValidated.Where(header => AllowedHeaders.Contains(header.Key))
            .Select(header => KeyValuePair.Create(header.Key, header.Value.ToString()));
}
