using Microsoft.Extensions.Configuration;

namespace Instaffo.Monitor;

public sealed class Settings
{
    public string DatabasePath { get; set; } = "/data/jobs.db";
    public int PollSeconds { get; set; } = 20;
    public int CheckTimeoutSeconds { get; set; } = 180;
    public int MaxPages { get; set; } = 100;
    public int MaxBackoffSeconds { get; set; } = 900;
    public bool Headless { get; set; } = true;
    public string PoolUrl { get; set; } = "https://app.instaffo.com/flexsourcer/job-pool";
    public string? Username { get; set; }
    public string? Password { get; set; }
    public string? StorageStatePath { get; set; }
    public string? WebhookUrl { get; set; }
    public bool DryRun { get; set; }
    public string? BrowserExecutablePath { get; set; }

    public static Settings Load(IConfiguration config)
    {
        var settings = new Settings();
        config.GetSection("Monitor").Bind(settings);
        settings.Username = ReadSecret(config, "Username", settings.Username);
        settings.Password = ReadSecret(config, "Password", settings.Password);
        settings.WebhookUrl = ReadSecret(config, "WebhookUrl", settings.WebhookUrl);
        settings.Validate();
        return settings;
    }

    private static string? ReadSecret(IConfiguration config, string name, string? fallback)
    {
        var file = config[$"Monitor:{name}File"];
        return string.IsNullOrWhiteSpace(file) ? fallback : File.ReadAllText(file).TrimEnd('\r', '\n');
    }

    public void Validate()
    {
        if (PollSeconds < 1 || CheckTimeoutSeconds < 1 || MaxPages < 1 || MaxBackoffSeconds < PollSeconds)
            throw new InvalidOperationException("Invalid polling, timeout, page limit, or backoff settings.");
        if (string.IsNullOrWhiteSpace(DatabasePath)) throw new InvalidOperationException("DatabasePath is required.");
        if (!Uri.TryCreate(PoolUrl, UriKind.Absolute, out var pool) || pool.Scheme != "https" || pool.Host != "app.instaffo.com")
            throw new InvalidOperationException("PoolUrl must be an HTTPS URL on app.instaffo.com.");
        if (!DryRun && !IsDiscordWebhook(WebhookUrl))
            throw new InvalidOperationException("Configure Monitor__WebhookUrl or Monitor__WebhookUrlFile with a Discord webhook (or use Monitor__DryRun=true).");
    }

    public static bool IsDiscordWebhook(string? value) => Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && uri.Scheme == "https" && uri.Port == 443 && string.IsNullOrEmpty(uri.UserInfo)
        && uri.Host is "discord.com" or "canary.discord.com" or "ptb.discord.com"
        && System.Text.RegularExpressions.Regex.IsMatch(uri.AbsolutePath, @"^/api(?:/v\d+)?/webhooks/\d+/[A-Za-z0-9_-]+/?$");
}
