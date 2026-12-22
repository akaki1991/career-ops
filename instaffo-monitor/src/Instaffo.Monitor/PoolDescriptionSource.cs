using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;

namespace Instaffo.Monitor;

public sealed record PoolDescriptionResult(string Status, string? Description = null, TimeSpan? RetryAfter = null)
{
    public const string FullDescription = "Full description";
}

public sealed class PoolDescriptionSource(HttpClient client, RateLimitRecorder? rateLimits = null)
{
    public async Task<PoolDescriptionResult> ReadAsync(Job job, CancellationToken ct)
    {
        if (!Uri.TryCreate(job.Url, UriKind.Absolute, out var url) || url.Scheme != "https" || url.Port != 443
            || url.Host != "jobs.instaffo.com" || url.UserInfo.Length > 0 || url.Query.Length > 0
            || url.Fragment.Length > 0 || !Regex.IsMatch(url.AbsolutePath, @"^/(de|en)/job/[A-Za-z0-9_-]+/?$"))
            return new("Snippet only · Unsupported listing URL");

        try
        {
            using var response = await client.GetAsync(url, ct);
            if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout
                || (int)response.StatusCode >= 500)
            {
                var observedAt = DateTimeOffset.UtcNow;
                var rateLimited = response.StatusCode == HttpStatusCode.TooManyRequests;
                var serverDelay = response.Headers.RetryAfter?.Delta ?? (response.Headers.RetryAfter?.Date - observedAt);
                var wait = serverDelay ?? (rateLimited ? TimeSpan.FromMinutes(1) : TimeSpan.FromSeconds(5));
                if (rateLimited)
                    rateLimits?.Record(observedAt, "instaffo", "public_description", wait > TimeSpan.Zero ? wait : TimeSpan.Zero,
                        !serverDelay.HasValue, RateLimitRecorder.ReadHeaders(response.Headers));
                return new($"Snippet only · HTTP {(int)response.StatusCode}", RetryAfter: wait);
            }
            if (!response.IsSuccessStatusCode)
                return new($"Snippet only · HTTP {(int)response.StatusCode}");

            var html = await response.Content.ReadAsStringAsync(ct);
            var description = await ExtractAsync(html, ct);
            return description is null ? new("Snippet only · Public description unavailable")
                : new(PoolDescriptionResult.FullDescription, description);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { return new("Snippet only · Request timed out", RetryAfter: TimeSpan.FromSeconds(5)); }
        catch (HttpRequestException)
        { return new("Snippet only · Request failed", RetryAfter: TimeSpan.FromSeconds(5)); }
    }

    public static async Task<string?> ExtractAsync(string html, CancellationToken ct)
    {
        var document = await new HtmlParser().ParseDocumentAsync(html, ct);
        var panel = document.QuerySelector("#tabpanel-0[role='tabpanel']");
        var first = panel?.QuerySelector("div[class$='_text']");
        if (panel is null || first is null) return null;

        // The public job tab uses a shared CSS-module prefix for prose and section titles.
        var contentClass = first.ClassList.First(name => name.EndsWith("_text", StringComparison.Ordinal));
        var headerClass = contentClass[..^5] + "_header";
        var sections = panel.QuerySelectorAll("div, p")
            .Where(element => element.ClassList.Contains(contentClass) || element.ClassList.Contains(headerClass))
            .Select(PlainText)
            .Where(value => value.Length > 0)
            .ToArray();
        return sections.Length == 0 ? null : string.Join("\n\n", sections);
    }

    private static string PlainText(IElement element)
    {
        var text = new StringBuilder();
        Append(element);
        return string.Join('\n', text.ToString().Split('\n')
            .Select(line => Regex.Replace(line.Trim(), @"[^\S\n]+", " ")).Where(line => line.Length > 0));

        void Append(INode node)
        {
            if (node is IText value)
            {
                text.Append(value.Data);
                return;
            }
            if (node is not IElement tag || tag.LocalName is "script" or "style" or "template") return;
            if (tag.LocalName == "li") text.Append("\n• ");
            foreach (var child in tag.ChildNodes) Append(child);
            if (tag.LocalName is "p" or "div" or "li" or "br" or "h2" or "h3" or "h4") text.Append('\n');
        }
    }
}
