using System.Net;
using AngleSharp.Html.Parser;
using ClosedXML.Excel;
using Instaffo.Monitor;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Instaffo.Monitor.Tests;

public sealed class PoolExportTests
{
    private const string JobPage = """
        <div id="tabpanel-0" role="tabpanel">
          <div class="wrapper"><div class="module_text"><p>Build hiring tools &amp; services.</p></div>
          <hr/><p class="module_header bold">Responsibilities</p>
          <div class="module_text"><ul><li>Maintain the matching service.</li></ul><script>noise</script></div>
          <p class="module_header bold">Requirements</p>
          <div class="module_text"><p>Demonstrated .NET experience.</p></div></div>
        </div>
        <div id="tabpanel-1" role="tabpanel"><div class="module_text">Company overview</div></div>
        """;

    [Fact]
    public async Task Reads_public_sections_and_preserves_retry_after()
    {
        var requested = new List<Uri>();
        using var http = new HttpClient(new Handler(request =>
        {
            requested.Add(request.RequestUri!);
            if (requested.Count == 1) return new(HttpStatusCode.OK) { Content = new StringContent(JobPage) };
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = new(TimeSpan.FromSeconds(23));
            return response;
        }));
        var source = new PoolDescriptionSource(http);
        var job = ClaimFixtures.Job(1);
        var found = await source.ReadAsync(job, default);
        Assert.Equal(PoolDescriptionResult.FullDescription, found.Status);
        Assert.Contains("Build hiring tools & services.", found.Description);
        Assert.Contains("Responsibilities\n\n• Maintain the matching service.", found.Description);
        Assert.Contains("Requirements\n\nDemonstrated .NET experience.", found.Description);
        Assert.DoesNotContain("Company overview", found.Description);
        Assert.DoesNotContain("noise", found.Description);
        Assert.Equal(TimeSpan.FromSeconds(23), (await source.ReadAsync(job, default)).RetryAfter);
        Assert.Contains("Unsupported", (await source.ReadAsync(job with { Url = "https://other.test/de/job/test" }, default)).Status);
        Assert.Equal(2, requested.Count);
    }

    [Fact]
    public async Task Post_starts_once_and_restarted_worker_exports_snapshot_with_both_sheets()
    {
        using var db = new ClaimDatabase();
        var output = Path.Combine(Path.GetTempPath(), $"instaffo-export-{Guid.NewGuid():N}");
        try
        {
            var settings = new Settings { DatabasePath = db.Path, ExportDirectory = output };
            var first = ClaimFixtures.Job(1) with { Title = "=2+2", Salary = "80000 EUR", SalaryPrivate = true };
            var second = ClaimFixtures.Job(2) with { Description = "Saved excerpt", SalaryPrivate = true };
            var removed = ClaimFixtures.Job(3);
            db.Pool.Apply(new([first, second, removed], true), ClaimDatabase.Now);
            db.Pool.Apply(new([first, second], true), ClaimDatabase.Now.AddSeconds(1));
            await using var host = await ClaimTestHost.StartAsync(db, output);
            using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
            { BaseAddress = new Uri(host.Address) };
            var page = await client.GetStringAsync("/claimed-jobs");
            Assert.Contains("Export pool to Excel", page);
            var document = await new HtmlParser().ParseDocumentAsync(page);
            var token = document.QuerySelector("input[name='__RequestVerificationToken']")?.GetAttribute("value");
            Assert.NotNull(token);

            async Task<Uri?> Start()
            {
                using var form = new FormUrlEncodedContent(new Dictionary<string, string> { ["__RequestVerificationToken"] = token });
                using var response = await client.PostAsync("/pool-exports?handler=Start", form);
                Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
                return response.Headers.Location;
            }

            var redirect = await Start();
            Assert.Equal(redirect, await Start());
            var store = new PoolExportStore(settings);
            var export = Assert.IsType<PoolExport>(store.Active());
            Assert.Equal(2, export.Total);
            Assert.Contains("0 / 2 descriptions processed", await client.GetStringAsync(redirect));
            var download = $"/pool-exports?handler=Download&id={export.Id}";
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(download)).StatusCode);

            var row = Assert.IsType<PoolExportRow>(store.Next(export.Id));
            var longDescription = new string('a', 32766) + "🔴\nFull description continued";
            store.Record(export.Id, row, new(PoolDescriptionResult.FullDescription, longDescription), DateTimeOffset.UtcNow);
            db.Pool.Apply(new([second, removed], true), ClaimDatabase.Now.AddSeconds(2));
            Assert.Contains("1 / 2 descriptions processed", await client.GetStringAsync(redirect));

            var restarted = new PoolExportStore(settings);
            var requested = new List<Uri>();
            using var detailClient = new HttpClient(new Handler(request =>
            {
                requested.Add(request.RequestUri!);
                return new(HttpStatusCode.NotFound);
            }));
            using var worker = new PoolExportWorker(restarted, new(detailClient), settings, NullLogger<PoolExportWorker>.Instance);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await worker.StartAsync(deadline.Token);
            try
            {
                while (restarted.Find(export.Id)?.Status == "running")
                    await Task.Delay(20, deadline.Token);
            }
            finally { await worker.StopAsync(CancellationToken.None); }
            Assert.Equal(second.Url, Assert.Single(requested).AbsoluteUri);
            Assert.Equal("completed", restarted.Find(export.Id)?.Status);
            Assert.Contains("2 vacancies", await client.GetStringAsync(redirect));
            using var downloaded = await client.GetAsync(download);
            downloaded.EnsureSuccessStatusCode();
            Assert.Equal("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
                downloaded.Content.Headers.ContentType?.MediaType);
            Assert.Equal(export.FileName, Assert.Single(Directory.GetFiles(output)).Split(Path.DirectorySeparatorChar).Last());
            using var workbook = new XLWorkbook(Path.Combine(output, export.FileName));
            var all = workbook.Worksheet("ყველა მონაცემი");
            var compact = workbook.Worksheet("AI შეფასება");
            Assert.Equal(3, all.LastRowUsed()!.RowNumber());
            Assert.Equal(3, compact.LastRowUsed()!.RowNumber());
            for (var i = 2; i <= 3; i++) Assert.Equal(all.Cell(i, 1).GetString(), compact.Cell(i, 1).GetString());
            Assert.Equal("=2+2", all.Cell(2, 2).GetString());
            Assert.False(all.Cell(2, 2).HasFormula);
            Assert.Equal("80000 EUR / 🔴 not public", all.Cell(2, 11).GetString());
            Assert.Equal("80000 EUR / 🔴 not public", compact.Cell(2, 9).GetString());
            Assert.Equal("🔴 not public", all.Cell(3, 11).GetString());
            Assert.Equal("🔴 not public", compact.Cell(3, 9).GetString());
            Assert.Equal(longDescription, all.Cell(2, 16).GetString() + all.Cell(2, 17).GetString());
            Assert.Equal("Saved excerpt", all.Cell(3, 16).GetString());
            Assert.Equal("Snippet only · HTTP 404", all.Cell(3, 15).GetString());
        }
        finally
        {
            if (Directory.Exists(output)) Directory.Delete(output, recursive: true);
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            File.Delete(db.Path + ".exports.db");
        }
    }

    [Fact]
    public void Retry_budget_and_next_request_survive_restart()
    {
        using var db = new ClaimDatabase();
        var settings = new Settings { DatabasePath = db.Path };
        db.Pool.Apply(new([ClaimFixtures.Job(1)], true), ClaimDatabase.Now);
        var store = new PoolExportStore(settings);
        var id = store.Start(db.Pool, ClaimDatabase.Now);
        var delay = TimeSpan.FromSeconds(20);
        var result = new PoolDescriptionResult("Snippet only · HTTP 429", RetryAfter: delay);
        try
        {
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var row = Assert.IsType<PoolExportRow>(store.Next(id));
                Assert.Equal(attempt, row.Attempts);
                store.Record(id, row, result, ClaimDatabase.Now.Add(delay));
                store = new PoolExportStore(settings);
                Assert.Equal(ClaimDatabase.Now.Add(delay), store.Active()?.NextRequestAt);
            }
            Assert.Null(store.Next(id));
            Assert.Equal("Snippet only · HTTP 429", Assert.Single(store.Rows(id)).DetailStatus);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            File.Delete(db.Path + ".exports.db");
        }
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(send(request));
    }
}
