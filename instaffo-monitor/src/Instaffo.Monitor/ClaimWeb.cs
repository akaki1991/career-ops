using Microsoft.AspNetCore.DataProtection;

namespace Instaffo.Monitor;

public static class ClaimWeb
{
    public static void ConfigureServices(WebApplicationBuilder builder, Settings settings, JobStore pool,
        ClaimStore claims, bool workers = true)
    {
        var keyDirectory = new DirectoryInfo(Path.GetFullPath(settings.DatabasePath) + ".keys");
        builder.Services.AddDataProtection().PersistKeysToFileSystem(keyDirectory);
        builder.Services.AddRazorPages().AddApplicationPart(typeof(ClaimWeb).Assembly);
        builder.Services.AddSingleton(settings);
        builder.Services.AddSingleton(pool);
        builder.Services.AddSingleton(claims);
        builder.Services.AddSingleton<PoolExportStore>();
        builder.Services.AddSingleton(_ => new InstaffoPollingState());
        builder.Services.AddSingleton<AccountRegistry>();
        if (!workers) return;
        builder.Services.AddSingleton<RateLimitRecorder>();
        builder.Services.AddSingleton<AccountCoordinator>();
        builder.Services.AddSingleton<INotificationStore, AccountNotificationStore>();
        builder.Services.AddSingleton(new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(30) });
        builder.Services.AddSingleton<INotifier, DiscordNotifier>();
        builder.Services.AddSingleton<OutboxDispatcher>();
        builder.Services.AddHostedService<AccountFullWorker>();
        builder.Services.AddHostedService<AccountRemoteWorker>();
        builder.Services.AddHostedService<NotificationWorker>();
        builder.Services.AddHttpClient("pool-descriptions", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(20);
            client.MaxResponseContentBufferSize = 8 * 1024 * 1024;
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = System.Net.DecompressionMethods.All
        }).RemoveAllLoggers();
        builder.Services.AddHostedService<AccountExportWorker>();
    }

    public static void Map(WebApplication app)
    {
        app.Use(async (context, next) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers.XContentTypeOptions = "nosniff";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            context.Response.Headers.ContentSecurityPolicy = "default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self' data:; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'";
            await next(context);
        });
        app.UseStaticFiles();
        app.MapRazorPages();
        app.MapGet("/", () => Results.Redirect("/claimed-jobs"));
        app.MapGet("/health", () => Results.Ok(new { status = "running" }));
    }
}
