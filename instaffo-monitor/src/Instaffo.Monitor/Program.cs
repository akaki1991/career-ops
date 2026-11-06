using Instaffo.Monitor;
using Microsoft.Extensions.Logging.Console;

var builder = Host.CreateApplicationBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.AddSimpleConsole(o => { o.SingleLine = true; o.TimestampFormat = "yyyy-MM-dd HH:mm:ss "; o.UseUtcTimestamp = true; o.ColorBehavior = LoggerColorBehavior.Disabled; });
builder.Logging.SetMinimumLevel(LogLevel.Information);
builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(30));
if (args.Contains("--check-once") || args.Contains("--login")) builder.Configuration["Monitor:DryRun"] = "true";

try
{
    var settings = Settings.Load(builder.Configuration);
    if (args.Contains("--check-once") || args.Contains("--login"))
    {
        using var loggerFactory = LoggerFactory.Create(b => b.AddSimpleConsole());
        await using var source = new PlaywrightJobSource(settings, loggerFactory.CreateLogger<PlaywrightJobSource>());
        if (args.Contains("--login")) await source.SaveInteractiveSessionAsync();
        else
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(settings.CheckTimeoutSeconds));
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
    builder.Services.AddSingleton(settings);
    builder.Services.AddSingleton(store);
    builder.Services.AddSingleton<IJobSource, PlaywrightJobSource>();
    builder.Services.AddSingleton(new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(30) });
    builder.Services.AddSingleton<INotifier, DiscordNotifier>();
    builder.Services.AddSingleton<OutboxDispatcher>();
    builder.Services.AddHostedService<PollingWorker>();
    builder.Services.AddHostedService<NotificationWorker>();
    await builder.Build().RunAsync();
}
catch (Exception error)
{
    // Exception messages/stacks from HTTP and browser libraries can contain credentials or session URLs.
    Console.Error.WriteLine($"Startup/host failure ({(error is SourceException ? error.Message : error.GetType().Name)}). Check configuration, secret-file permissions, database lock, and browser installation.");
    Environment.ExitCode = 1;
}
