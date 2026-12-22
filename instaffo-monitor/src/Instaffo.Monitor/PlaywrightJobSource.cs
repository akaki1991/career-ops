using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Playwright;

namespace Instaffo.Monitor;

/// <summary>Uses the same read-only pool endpoint observed in Instaffo's authenticated web UI.</summary>
public sealed partial class PlaywrightJobSource(Settings settings, ILogger<PlaywrightJobSource> logger,
    InstaffoPollingState? polling = null, RateLimitRecorder? rateLimits = null) : IJobSource, IClaimClient
{
    private IPlaywright? playwright;
    private IBrowser? browser;
    private IBrowserContext? context;
    private IPage? page;
    private bool disposed;
    private static readonly Regex PoolName = new(@"^Pool(?:\s|$)", RegexOptions.Compiled);
    private static readonly TimeSpan DefaultRateLimitDelay = TimeSpan.FromMinutes(1);

    private async Task OpenAsync(bool headless, CancellationToken ct)
    {
        playwright ??= await Playwright.CreateAsync().WaitAsync(ct);
        browser ??= await playwright.Chromium.LaunchAsync(new()
        {
            Headless = headless, ExecutablePath = settings.BrowserExecutablePath,
            Args = ["--disable-dev-shm-usage"]
        }).WaitAsync(ct);
        var statePath = settings.StorageStatePath;
        context = await browser.NewContextAsync(new()
        {
            StorageStatePath = !string.IsNullOrWhiteSpace(statePath) && File.Exists(statePath) ? statePath : null,
            Locale = "de-DE"
        }).WaitAsync(ct);
        context.SetDefaultTimeout(15000);
        context.SetDefaultNavigationTimeout(30000);
        page = await context.NewPageAsync().WaitAsync(ct);
        page.Response += (_, response) =>
        {
            if (response.Status != 429 || !Uri.TryCreate(response.Url, UriKind.Absolute, out var url)
                || url.Host != "app.instaffo.com") return;
            try { CheckRequestStatus(response.Status, response.Headers, "browser_session"); }
            catch (SourceException) { } // The next authenticated request observes the shared pause.
        };
    }

    private async Task AuthenticateAsync(CancellationToken ct)
    {
        var p = page!;
        polling?.Check();
        var response = await p.GotoAsync(settings.PoolUrl, new() { WaitUntil = WaitUntilState.DOMContentLoaded }).WaitAsync(ct);
        // The page response event already records the navigation's HTTP 429.
        CheckRequestStatus(response?.Status ?? 0, response?.Headers, operation: null);
        var pool = p.GetByRole(AriaRole.Radio, new() { NameRegex = PoolName });
        var password = p.Locator("input[type=password]:visible");
        await pool.Or(password).First.WaitForAsync(new() { State = WaitForSelectorState.Visible }).WaitAsync(ct);
        if (await pool.IsVisibleAsync()) return;
        if (string.IsNullOrWhiteSpace(settings.Username) || string.IsNullOrWhiteSpace(settings.Password))
            throw new SourceException("session_expired_credentials_or_fresh_storage_state_required", TimeSpan.FromMinutes(5));
        if (new Uri(p.Url).Host != "app.instaffo.com") throw new SourceException("unexpected_login_origin");
        await p.Locator("input[type=email]:visible, input[name=email]:visible, input[autocomplete=username]:visible")
            .First.FillAsync(settings.Username).WaitAsync(ct);
        await password.FillAsync(settings.Password).WaitAsync(ct);
        polling?.Check();
        await password.PressAsync("Enter").WaitAsync(ct);
        try { await pool.WaitForAsync(new() { State = WaitForSelectorState.Visible, Timeout = 30000 }).WaitAsync(ct); }
        catch (TimeoutException) { throw new SourceException("login_failed_or_mfa_required", TimeSpan.FromMinutes(5)); }
        logger.LogInformation("Authenticated with Instaffo");
    }

    public Task<Snapshot> CheckAsync(CancellationToken cancellationToken) => CheckPoolAsync(false, cancellationToken);

    public Task<Snapshot> CheckRemoteAsync(CancellationToken cancellationToken) => CheckPoolAsync(true, cancellationToken);

    private Task<Snapshot> CheckPoolAsync(bool remoteOnly, CancellationToken cancellationToken)
        => InSessionAsync(async () =>
        {
            var first = await FetchPageAsync(1, remoteOnly, cancellationToken);
            if (first.Meta.TotalPages > settings.MaxPages) throw new SourceException("page_limit_exceeded");
            if (remoteOnly && first.Meta.TotalPages <= 1)
                return PoolParser.Combine([first], verification: null, remoteOnly: true);

            var pages = new List<PoolPage> { first };
            for (var number = 2; number <= first.Meta.TotalPages; number++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                pages.Add(await FetchPageAsync(number, remoteOnly, cancellationToken));
            }
            var verification = await FetchPageAsync(1, remoteOnly, cancellationToken);
            return PoolParser.Combine(pages, verification, remoteOnly);
        }, cancellationToken);

    private async Task<T> InSessionAsync<T>(Func<Task<T>> action, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        polling?.Check();
        var sessionReady = context is not null;
        try
        {
            if (context is null)
            {
                await OpenAsync(settings.Headless, cancellationToken);
                var newContext = context!;
                using var authRegistration = cancellationToken.Register(() => _ = CloseQuietlyAsync(newContext));
                await AuthenticateAsync(cancellationToken);
                sessionReady = true;
            }
            var activeContext = context!;
            using var registration = cancellationToken.Register(() => _ = CloseQuietlyAsync(activeContext));
            return await action();
        }
        catch (SourceException error) when (sessionReady && !cancellationToken.IsCancellationRequested
            && InstaffoPollingState.BlockedBeforeSubmission(error))
        {
            throw;
        }
        catch
        {
            if (context is not null) await CloseQuietlyAsync(context);
            context = null;
            page = null;
            if (browser is { IsConnected: false }) { await CloseQuietlyAsync(browser); browser = null; }
            cancellationToken.ThrowIfCancellationRequested();
            throw;
        }
    }

    private async Task<PoolPage> FetchPageAsync(int number, bool remoteOnly, CancellationToken ct)
    {
        // APIRequest shares the browser's authentication cookies. No tokens are extracted or logged.
        polling?.Check();
        var filter = remoteOnly ? "&work_mode=remote" : "";
        var response = await context!.APIRequest.GetAsync($"https://app.instaffo.com/flexsourcer/api/v1/job_pool?page={number}{filter}",
            new() { MaxRedirects = 0, Timeout = 15000, FailOnStatusCode = false }).WaitAsync(ct);
        try
        {
            CheckRequestStatus(response.Status, response.Headers, remoteOnly ? "remote_pool" : "full_pool");
            try { return PoolParser.Parse(await response.TextAsync().WaitAsync(ct)); }
            catch (System.Text.Json.JsonException) { throw new SourceException("invalid_pool_json_or_schema"); }
        }
        finally { await response.DisposeAsync(); }
    }

    internal void CheckRequestStatus(int status, IReadOnlyDictionary<string, string>? headers, string? operation)
    {
        if (status != 429)
        {
            CheckStatus(status);
            return;
        }

        var observedAt = DateTimeOffset.UtcNow;
        var serverDelay = ReadRetryAfter(headers, observedAt);
        var delay = serverDelay ?? DefaultRateLimitDelay;
        polling?.Pause(delay);
        if (operation is not null)
            rateLimits?.Record(observedAt, "instaffo", operation, delay > TimeSpan.Zero ? delay : TimeSpan.FromSeconds(1),
                !serverDelay.HasValue, headers);
        throw new SourceException("source_rate_limited", delay);
    }

    public static void CheckStatus(int status, IReadOnlyDictionary<string, string>? headers = null)
    {
        if (status == 429)
            throw new SourceException("source_rate_limited", ReadRetryAfter(headers, DateTimeOffset.UtcNow) ?? DefaultRateLimitDelay);
        if (status is 401 or 403 || status is >= 300 and < 400) throw new SourceException("session_expired_or_access_denied");
        if (status < 200 || status >= 400) throw new SourceException($"source_http_{status}");
    }

    private static TimeSpan? ReadRetryAfter(IReadOnlyDictionary<string, string>? headers, DateTimeOffset observedAt)
    {
        var retry = headers?.FirstOrDefault(h => h.Key.Equals("retry-after", StringComparison.OrdinalIgnoreCase)).Value;
        return double.TryParse(retry, NumberStyles.Any, CultureInfo.InvariantCulture, out var seconds)
            && double.IsFinite(seconds) && seconds > 0 ? TimeSpan.FromSeconds(Math.Min(seconds, 86400))
            : DateTimeOffset.TryParse(retry, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date)
                ? date - observedAt : null;
    }

    public async Task SaveInteractiveSessionAsync()
    {
        if (string.IsNullOrWhiteSpace(settings.StorageStatePath)) throw new InvalidOperationException("StorageStatePath is required.");
        await OpenAsync(false, CancellationToken.None);
        await page!.GotoAsync(settings.PoolUrl);
        Console.WriteLine("Sign in in the opened browser (including MFA), then press Enter here. No jobs will be claimed.");
        Console.ReadLine();
        if (!await page.GetByRole(AriaRole.Radio, new() { NameRegex = PoolName }).IsVisibleAsync())
            throw new SourceException("login_not_complete");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(settings.StorageStatePath))!);
        await context!.StorageStateAsync(new() { Path = settings.StorageStatePath, IndexedDB = true });
        Console.WriteLine("Authenticated storage state saved. Treat this file as a password.");
    }

    public static string CanonicalUrl(string url)
    {
        var uri = new Uri(url);
        if (uri.Scheme != "https" || uri.Host != "jobs.instaffo.com" || !uri.AbsolutePath.Contains("/job/", StringComparison.Ordinal))
            throw new SourceException("unexpected_job_link");
        return uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
    }

    public static string Identity(string url)
    {
        var match = Regex.Match(new Uri(url).AbsolutePath, @"-([a-f0-9]{12,32})/?$", RegexOptions.IgnoreCase);
        return match.Success ? $"instaffo:{match.Groups[1].Value.ToLowerInvariant()}" : url;
    }

    private static async Task CloseQuietlyAsync(object target)
    {
        try
        {
            switch (target)
            {
                case IBrowserContext c: await c.CloseAsync(); break;
                case IBrowser b: await b.CloseAsync(); break;
            }
        }
        catch { /* Browser may already have closed during cancellation. */ }
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        disposed = true;
        if (context is not null) await CloseQuietlyAsync(context);
        if (browser is not null) await CloseQuietlyAsync(browser);
        playwright?.Dispose();
    }
}
