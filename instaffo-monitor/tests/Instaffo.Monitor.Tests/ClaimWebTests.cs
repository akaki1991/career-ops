using System.Net;
using AngleSharp.Html.Parser;
using Instaffo.Monitor;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Playwright;
using Xunit;

namespace Instaffo.Monitor.Tests;

public sealed class ClaimWebTests
{
    [Fact]
    public async Task Form_created_before_host_recreation_remains_valid_with_persisted_keys()
    {
        using var db = new ClaimDatabase();
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        string token;
        string[] keys;
        await using (var original = await ClaimTestHost.StartAsync(db))
        {
            var html = await client.GetStringAsync(original.Address + "/claimed-jobs");
            var document = await new HtmlParser().ParseDocumentAsync(html);
            token = document.QuerySelector("input[name='__RequestVerificationToken']")!.GetAttribute("value")!;
            Assert.False(string.IsNullOrWhiteSpace(token));
            keys = Directory.GetFiles(db.Path + ".keys", "key-*.xml");
            Assert.NotEmpty(keys);
        }

        await using var recreated = await ClaimTestHost.StartAsync(db);
        using var form = new FormUrlEncodedContent(new Dictionary<string, string> { ["__RequestVerificationToken"] = token });
        using var accepted = await client.PostAsync(recreated.Address + "/pool-exports?handler=Start", form);
        Assert.Equal(HttpStatusCode.Redirect, accepted.StatusCode);
        Assert.Equal(keys.Order(), Directory.GetFiles(db.Path + ".keys", "key-*.xml").Order());
        using var missingToken = await client.PostAsync(recreated.Address + "/pool-exports?handler=Start", new StringContent(""));
        Assert.Equal(HttpStatusCode.BadRequest, missingToken.StatusCode);
    }

    [Fact]
    public async Task Page_filters_searches_history_and_escapes_source_text()
    {
        using var db = new ClaimDatabase();
        var former = ClaimFixtures.Claim(ClaimFixtures.Job(1) with { Company = "Past & Partners", Title = "Engineer <script>alert(1)</script>" });
        var current = ClaimFixtures.Claim(ClaimFixtures.Job(2));
        db.Claims.ApplyAssignments(new([former, current], true), ClaimDatabase.Now);
        db.Claims.ApplyAssignments(new([current], true), ClaimDatabase.Now.AddMinutes(1));
        await using var host = await ClaimTestHost.StartAsync(db);
        using var client = new HttpClient();
        using var response = await client.GetAsync(host.Address + "/claimed-jobs?status=inactive&q=partners");
        var html = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, html);
        Assert.Contains("My Claimed Jobs", html); Assert.Contains("Past &amp; Partners", html);
        Assert.Contains("&lt;script&gt;", html); Assert.DoesNotContain("<script>alert", html);
        Assert.Contains(former.AffiliateUrl!, html); Assert.DoesNotContain(current.AffiliateUrl!, html);
        Assert.Contains("No longer claimed", html);
        Assert.Contains("no-store", response.Headers.CacheControl!.ToString());
        Assert.Contains("frame-ancestors 'none'", response.Headers.GetValues("Content-Security-Policy").Single());
        var active = await client.GetStringAsync(host.Address + "/claimed-jobs?status=active&q=partners");
        Assert.Contains("No matching jobs", active); Assert.DoesNotContain(former.AffiliateUrl!, active);
        Assert.Equal("text/javascript", (await client.GetAsync(host.Address + "/claims.js")).Content.Headers.ContentType!.MediaType);
    }

    [Fact]
    public async Task Missing_link_has_no_copy_or_open_action_and_page_has_no_account_mutation_endpoint()
    {
        using var db = new ClaimDatabase();
        var claim = ClaimFixtures.Claim(ClaimFixtures.Job(1)) with { AffiliateUrl = null };
        db.Claims.ApplyAssignments(new([claim], true), ClaimDatabase.Now);
        await using var host = await ClaimTestHost.StartAsync(db);
        using var client = new HttpClient();
        var html = await client.GetStringAsync(host.Address + "/claimed-jobs");
        Assert.Contains("Link pending", html); Assert.DoesNotContain("data-copy-link=", html); Assert.DoesNotContain("Open link <", html);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync(host.Address + "/claimed-jobs", new StringContent("claim=1"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync(host.Address + "/api/claim", new StringContent("{}"))).StatusCode);
    }

    [BrowserFact]
    public async Task Acceptance_browser_copies_exact_departed_link_after_slot_is_filled()
    {
        using var db = new ClaimDatabase(); var backend = new FakeInstaffo();
        const string exact = "https://app.instaffo.com/l/ExactCase?utm_content=a%2Fb&x=a+b#saved";
        var former = ClaimFixtures.Claim(ClaimFixtures.Job(100) with { Company = "Departed & Partners" }, exact);
        backend.Assignments.Add(former);
        backend.Assignments.AddRange(Enumerable.Range(101, 4).Select(n => ClaimFixtures.Claim(ClaimFixtures.Job(n, "Hamburg"))));
        var coordinator = db.Coordinator(backend);
        await coordinator.SynchronizeAsync(default);
        backend.Assignments.Remove(former);
        await coordinator.SynchronizeAsync(default);
        Assert.Equal(4, db.Claims.SyncState().AssignmentCount);
        await coordinator.FillSlotsAsync(backend.AddPool(ClaimFixtures.Job(1, "Munich"), ClaimFixtures.Job(2, modes: WorkModes.Hybrid)), default);
        Assert.Equal(5, db.Claims.SyncState().AssignmentCount); Assert.Single(backend.Submissions);
        await using var host = await ClaimTestHost.StartAsync(db);
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
        await using var context = await browser.NewContextAsync(new() { Permissions = ["clipboard-read", "clipboard-write"], ViewportSize = new() { Width = 1280, Height = 1000 } });
        var page = await context.NewPageAsync();
        // No link action in this test can contact Instaffo.
        await context.RouteAsync("https://app.instaffo.com/**", route => route.FulfillAsync(new() { ContentType = "text/html", Body = "Saved affiliate destination" }));
        await page.GotoAsync(host.Address + "/claimed-jobs");
        await page.GetByRole(AriaRole.Link, new() { NameRegex = new("^No longer claimed") }).ClickAsync();
        await page.GetByLabel("Search by job title or company").FillAsync("departed");
        await page.GetByRole(AriaRole.Button, new() { Name = "Search", Exact = true }).ClickAsync();
        Assert.Equal(1, await page.Locator("article.job-card").CountAsync());
        await page.GetByRole(AriaRole.Button, new() { Name = "Copy link", Exact = true }).ClickAsync();
        Assert.Equal(exact, await page.EvaluateAsync<string>("() => navigator.clipboard.readText()"));
        Assert.Contains("copied", await page.GetByRole(AriaRole.Status).Last.InnerTextAsync());
        Assert.Equal(exact, await page.GetByRole(AriaRole.Link, new() { NameRegex = new("^Open link") }).GetAttributeAsync("href"));
        Assert.Equal("_blank", await page.GetByRole(AriaRole.Link, new() { NameRegex = new("^Open link") }).GetAttributeAsync("target"));
        if (Environment.GetEnvironmentVariable("CLAIMS_SCREENSHOT_PATH") is { Length: > 0 } screenshot)
            await page.ScreenshotAsync(new() { Path = screenshot, FullPage = true });
        await page.SetViewportSizeAsync(390, 844);
        Assert.True(await page.EvaluateAsync<bool>("() => document.documentElement.scrollWidth <= window.innerWidth"));
        if (Environment.GetEnvironmentVariable("CLAIMS_SCREENSHOT_PATH") is { Length: > 0 } mobileScreenshot)
            await page.ScreenshotAsync(new() { Path = System.IO.Path.ChangeExtension(mobileScreenshot, ".mobile.png"), FullPage = true });
        await context.ClearPermissionsAsync();
        await page.EvaluateAsync("() => { Object.defineProperty(navigator, 'clipboard', {value: {writeText: () => Promise.reject(new Error('denied'))}}); }");
        await page.Locator("button.copy-link").ClickAsync();
        Assert.Contains("selected", await page.Locator("#copy-status").InnerTextAsync());
        Assert.Equal(exact, await page.Locator("input.affiliate-url").InputValueAsync());
    }
}

internal sealed class BrowserFactAttribute : FactAttribute
{
    public BrowserFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("RUN_BROWSER_TESTS") != "true")
            Skip = "Run the Docker browser-tests target to execute Chromium acceptance tests.";
    }
}

internal sealed class ClaimTestHost(WebApplication app, string address) : IAsyncDisposable
{
    public string Address { get; } = address;
    public static async Task<ClaimTestHost> StartAsync(ClaimDatabase db, string? exportDirectory = null, Settings? configured = null)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        string? root = null;
        while (directory is not null)
        {
            var candidate = System.IO.Path.Combine(directory.FullName, "src", "Instaffo.Monitor", "wwwroot");
            if (Directory.Exists(candidate)) { root = candidate; break; }
            directory = directory.Parent;
        }
        root ??= Directory.Exists("/app/wwwroot") ? "/app/wwwroot" : System.IO.Path.Combine(AppContext.BaseDirectory, "wwwroot");
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ApplicationName = typeof(ClaimWeb).Assembly.FullName, WebRootPath = root });
        builder.Logging.ClearProviders(); builder.WebHost.UseUrls("http://127.0.0.1:0");
        var settings = configured ?? new Settings();
        settings.DatabasePath = db.Path;
        settings.ExportDirectory = exportDirectory ?? "/exports";
        settings.DryRun = true;
        ClaimWeb.ConfigureServices(builder, settings, db.Pool, db.Claims, workers: false);
        var app = builder.Build(); ClaimWeb.Map(app); await app.StartAsync();
        var server = app.Services.GetRequiredService<IServer>();
        return new(app, server.Features.Get<IServerAddressesFeature>()!.Addresses.Single());
    }
    public async ValueTask DisposeAsync() { await app.StopAsync(); await app.DisposeAsync(); }
}
