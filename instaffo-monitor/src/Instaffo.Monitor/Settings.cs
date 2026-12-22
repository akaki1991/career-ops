using Microsoft.Extensions.Configuration;

namespace Instaffo.Monitor;

public sealed class Settings
{
    public string DatabasePath { get; set; } = "/data/jobs.db";
    public string ExportDirectory { get; set; } = "/exports";
    public int PollSeconds { get; set; } = 20;
    public int RemotePollSeconds { get; set; } = 2;
    public int RemoteNightPollSeconds { get; set; } = 4;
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
    public bool AutoClaimEnabled { get; set; }
    public bool AutoReplaceEnabled { get; set; }
    public bool CanReplaceClaims => AutoClaimEnabled && AutoReplaceEnabled && !DryRun;
    public string ListenUrl { get; set; } = "http://127.0.0.1:8080";
    public string? BrowserExecutablePath { get; set; }
    public string AccountId { get; set; } = "primary";
    public string AccountName { get; set; } = "Primary";
    public List<AccountSettings> Accounts { get; set; } = [];

    public static Settings Load(IConfiguration config)
    {
        var settings = new Settings();
        config.GetSection("Monitor").Bind(settings);
        settings.Username = ReadSecret(config, "Username", settings.Username);
        settings.Password = ReadSecret(config, "Password", settings.Password);
        settings.WebhookUrl = ReadSecret(config, "WebhookUrl", settings.WebhookUrl);
        foreach (var account in settings.Accounts)
        {
            account.Username = ReadFile(account.UsernameFile, account.Username);
            account.Password = ReadFile(account.PasswordFile, account.Password);
        }
        settings.Validate();
        return settings;
    }

    private static string? ReadSecret(IConfiguration config, string name, string? fallback)
    {
        var file = config[$"Monitor:{name}File"];
        return string.IsNullOrWhiteSpace(file) ? fallback : File.ReadAllText(file).TrimEnd('\r', '\n');
    }

    private static string? ReadFile(string? file, string? fallback) =>
        string.IsNullOrWhiteSpace(file) ? fallback : File.ReadAllText(file).TrimEnd('\r', '\n');

    public IReadOnlyList<AccountSettings> ConfiguredAccounts() => Accounts.Count > 0 ? Accounts
        : [new() { Id = "primary", Name = AccountName, Username = Username, Password = Password, StorageStatePath = StorageStatePath }];

    public Settings ForAccount(AccountSettings account)
    {
        var result = (Settings)MemberwiseClone();
        result.AccountId = account.Id;
        result.AccountName = account.Name;
        result.Username = account.Username ?? (account.Id == "primary" ? Username : null);
        result.Password = account.Password ?? (account.Id == "primary" ? Password : null);
        result.StorageStatePath = account.StorageStatePath ?? (account.Id == "primary" ? StorageStatePath : null);
        result.Accounts = [];
        return result;
    }

    public void Validate()
    {
        if (Accounts.Count > 0 && (Accounts[0].Id != "primary"
            || Accounts.Select(a => a.Id).Distinct(StringComparer.Ordinal).Count() != Accounts.Count
            || Accounts.Any(a => a.Id == "all" || !System.Text.RegularExpressions.Regex.IsMatch(a.Id, "^[a-z][a-z0-9_-]{0,31}$")
                || string.IsNullOrWhiteSpace(a.Name))))
            throw new InvalidOperationException("Accounts require unique stable IDs, display names and primary as the first account.");
        var users = ConfiguredAccounts().Select(a => ForAccount(a).Username?.Trim()).Where(u => !string.IsNullOrWhiteSpace(u)).ToArray();
        if (users.Distinct(StringComparer.OrdinalIgnoreCase).Count() != users.Length)
            throw new InvalidOperationException("Each configured account must use a different login.");
        var sessions = Accounts.Select(a => a.StorageStatePath ?? (a.Id == "primary" ? StorageStatePath : null))
            .Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => Path.GetFullPath(s!)).ToArray();
        if (sessions.Distinct(StringComparer.OrdinalIgnoreCase).Count() != sessions.Length)
            throw new InvalidOperationException("Each account requires a separate session-state file.");
        if (PollSeconds < 1 || RemotePollSeconds < 1 || RemoteNightPollSeconds < 1
            || CheckTimeoutSeconds < 1 || MaxPages < 1
            || MaxBackoffSeconds < Math.Max(PollSeconds, Math.Max(RemotePollSeconds, RemoteNightPollSeconds)))
            throw new InvalidOperationException("Invalid polling, timeout, page limit, or backoff settings.");
        if (string.IsNullOrWhiteSpace(DatabasePath)) throw new InvalidOperationException("DatabasePath is required.");
        if (!Uri.TryCreate(ListenUrl, UriKind.Absolute, out var listener) || listener.Scheme != "http")
            throw new InvalidOperationException("ListenUrl must be an HTTP listening address.");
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

public sealed class AccountSettings
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Username { get; set; }
    public string? Password { get; set; }
    public string? UsernameFile { get; set; }
    public string? PasswordFile { get; set; }
    public string? StorageStatePath { get; set; }
    public string? HistoryDatabasePath { get; set; }
}
