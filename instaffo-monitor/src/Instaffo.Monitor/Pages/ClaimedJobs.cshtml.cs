using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Instaffo.Monitor.Pages;

public sealed class ClaimedJobsModel(ClaimStore store, Settings settings, AccountRegistry accounts) : PageModel
{
    [BindProperty(SupportsGet = true, Name = "account")]
    public string Account { get; set; } = "all";
    public IReadOnlyList<AccountRuntime> Accounts => accounts.Accounts;
    public string AccountName(string id) => accounts.Name(id);
    public string ExportAccount => Account == "all" ? "primary" : Account;
    public int SlotCapacity => Account == "all" ? Accounts.Count * ClaimPolicy.Capacity : ClaimPolicy.Capacity;
    [BindProperty(SupportsGet = true, Name = "status")]
    public string Status { get; set; } = "all";
    [BindProperty(SupportsGet = true, Name = "q")]
    public string? Search { get; set; }
    [BindProperty(SupportsGet = true, Name = "pageNumber")]
    public int PageNumber { get; set; } = 1;
    public ClaimHistoryPage History { get; private set; } = new([], 0, 1, 25, 0, 0, 0);
    public ClaimSyncState Sync { get; private set; } = new(null, null, null, [], 0, 0);
    public ClaimReplacement? Replacement { get; private set; }
    public bool AutomaticClaiming => settings.AutoClaimEnabled && !settings.DryRun;
    public bool AutomaticReplacement => settings.CanReplaceClaims;
    public bool ClaimingPaused => Stale || Sync.Unresolved.Count > 0 || Replacement is not null;
    public string ReplacementStep => Replacement?.Phase switch
    {
        ReplacementPhase.ReleasePending => "Checking whether Instaffo released the original assignment.",
        ReplacementPhase.Released => "The original assignment was released. The new claim is pending.",
        ReplacementPhase.ClaimPending => "Checking whether Instaffo assigned the new vacancy.",
        ReplacementPhase.RestoreNeeded => "Waiting to check whether the original vacancy can be restored.",
        ReplacementPhase.RestorePending => "Checking whether Instaffo restored the original vacancy.",
        _ => ""
    };
    public bool Stale => Sync.LastError is not null || Sync.LastSuccess is null
        || DateTimeOffset.UtcNow - Sync.LastSuccess > TimeSpan.FromSeconds(Math.Max(90, settings.PollSeconds * 3));
    public string Label => Status switch { "active" => "Currently claimed", "inactive" => "No longer claimed", _ => "All saved jobs" };

    public void OnGet()
    {
        if (Account != "all" && !Accounts.Any(a => a.Settings.AccountId == Account)) Account = "all";
        if (Status is not ("all" or "active" or "inactive")) Status = "all";
        Search = Search?.Trim();
        if (Search?.Length > 256) Search = Search[..256];
        var selected = Account == "all" ? Accounts : Accounts.Where(a => a.Settings.AccountId == Account).ToArray();
        History = Account == "all" ? store.History(Status, Search, PageNumber, allAccounts: true)
            : accounts.Get(Account).Claims.History(Status, Search, PageNumber);
        var states = selected.Select(a => a.Claims.SyncState()).ToArray();
        Sync = new(states.All(s => s.LastSuccess.HasValue) ? states.Min(s => s.LastSuccess) : null,
            states.FirstOrDefault(s => s.LastError is not null)?.LastError,
            states.All(s => s.AssignmentCount.HasValue) ? states.Sum(s => s.AssignmentCount!.Value) : null,
            store.Unresolved(allAccounts: true), states.Sum(s => s.PendingLinks), states.Sum(s => s.ArchiveCandidates));
        Replacement = selected.Select(a => a.Claims.PendingReplacement()).FirstOrDefault(r => r is not null);
    }
    public string Link(string status, int page = 1) => "/claimed-jobs?status=" + status
        + "&q=" + Uri.EscapeDataString(Search ?? "") + "&pageNumber=" + page + "&account=" + Uri.EscapeDataString(Account);
}
