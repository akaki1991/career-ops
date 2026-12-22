using Instaffo.Monitor;
using Microsoft.Extensions.Logging.Console;

var builder = WebApplication.CreateBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.AddSimpleConsole(o => { o.SingleLine = true; o.TimestampFormat = "yyyy-MM-dd HH:mm:ss "; o.UseUtcTimestamp = true; o.IncludeScopes = true; o.ColorBehavior = LoggerColorBehavior.Disabled; });
builder.Logging.SetMinimumLevel(LogLevel.Information);
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(30));
if (args.Contains("--check-once") || args.Contains("--check-account") || args.Contains("--login") || args.Contains("--recovery-report")
    || args.Contains("--resolve-claim-attempt") || args.Contains("--resolve-claim-replacement"))
    builder.Configuration["Monitor:DryRun"] = "true";

try
{
    var settings = Settings.Load(builder.Configuration);
    var accountIndex = Array.IndexOf(args, "--account");
    var accountId = accountIndex >= 0 && accountIndex + 1 < args.Length ? args[accountIndex + 1] : "primary";
    var selected = settings.ConfiguredAccounts().SingleOrDefault(a => a.Id == accountId)
        ?? throw new SourceException("unknown_account");
    var accountSettings = settings.ForAccount(selected);
    if (args.Contains("--recovery-report"))
    {
        var candidates = new ClaimStore(settings.DatabasePath, accountId, selected.Name).RecoveryCandidates();
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new
        {
            note = "These are account sourcing links, not verified past claims. Link creation dates are not claim dates.",
            candidates = candidates.Select(c => new { c.Code, c.JobId, c.ShortUrl, c.LongUrl, LinkCreatedAt = c.CreatedAt, c.Job?.Title, c.Job?.Company })
        }));
        return;
    }
    if (args.Contains("--check-once") || args.Contains("--check-account") || args.Contains("--login"))
    {
        using var loggerFactory = LoggerFactory.Create(b => b.AddSimpleConsole());
        await using var source = new PlaywrightJobSource(accountSettings, loggerFactory.CreateLogger<PlaywrightJobSource>());
        if (args.Contains("--login")) await source.SaveInteractiveSessionAsync();
        else
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(settings.CheckTimeoutSeconds));
            if (args.Contains("--check-account"))
            {
                var assignments = await source.ReadClaimsAsync(timeout.Token);
                ClaimPolicy.Validate(assignments);
                if (assignments.Claims.Count > ClaimPolicy.Capacity) throw new SourceException("account_capacity_requires_review");
                Console.WriteLine($"Account {selected.Name}: {assignments.Claims.Count}/{ClaimPolicy.Capacity} current assignments.");
            }
            var snapshot = await source.CheckAsync(timeout.Token);
            Console.WriteLine($"Check complete={snapshot.Complete}; jobs={snapshot.Jobs.Count}; reason={snapshot.IncompleteReason ?? "none"}. Database unchanged; no notifications sent.");
            if (!snapshot.Complete) Environment.ExitCode = 1;
        }
        return;
    }

    // A second instance on the same local volume must not race outbox deliveries.
    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(settings.DatabasePath))!);
    using var instanceLock = new FileStream(settings.DatabasePath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    var store = new JobStore(settings.DatabasePath);
    store.Initialize();
    foreach (var account in settings.ConfiguredAccounts()) AccountHistoryImport.Apply(settings.DatabasePath, account);
    var claims = new ClaimStore(settings.DatabasePath, accountId, selected.Name);
    var replacementIndex = Array.IndexOf(args, "--resolve-claim-replacement");
    if (replacementIndex >= 0)
    {
        if (!args.Contains("--not-released") || replacementIndex + 1 >= args.Length
            || !Guid.TryParse(args[replacementIndex + 1], out var id))
            throw new SourceException("Use --resolve-claim-replacement <id> --not-released after verifying the original assignment is still held on Instaffo.");
        if (!claims.ResolveReleaseNotApplied(id.ToString("D"), DateTimeOffset.UtcNow))
            throw new SourceException("No pending release found for that replacement reference.");
        Console.WriteLine("Operator marked the release not applied. No Instaffo request was made.");
        return;
    }
    var resolveIndex = Array.IndexOf(args, "--resolve-claim-attempt");
    if (resolveIndex >= 0)
    {
        if (!args.Contains("--not-applied") || resolveIndex + 1 >= args.Length || !Guid.TryParse(args[resolveIndex + 1], out _))
            throw new InvalidOperationException("Use --resolve-claim-attempt <id> --not-applied after verifying the claim was not applied on Instaffo.");
        if (!claims.ResolveNotApplied(args[resolveIndex + 1])) throw new InvalidOperationException("Unresolved attempt not found.");
        Console.WriteLine("Operator marked the attempt not applied. No Instaffo request was made.");
        return;
    }
    builder.WebHost.UseUrls(settings.ListenUrl);
    ClaimWeb.ConfigureServices(builder, settings, store, claims);
    var app = builder.Build();
    ClaimWeb.Map(app);
    await app.RunAsync();
}
catch (Exception error)
{
    // Exception messages/stacks from HTTP and browser libraries can contain credentials or session URLs.
    Console.Error.WriteLine($"Startup/host failure ({(error is SourceException ? error.Message : error.GetType().Name)}). Check configuration, secret-file permissions, database lock, and browser installation.");
    Environment.ExitCode = 1;
}
