using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Instaffo.Monitor.Pages;

public sealed class PoolExportsModel(AccountRegistry accounts) : PageModel
{
    [BindProperty(SupportsGet = true, Name = "account")]
    public string Account { get; set; } = "primary";
    private AccountRuntime Selected => accounts.Get(Account);
    public string AccountName => Selected.Settings.AccountName;
    public PoolExport? Export { get; private set; }

    public IActionResult OnGet(Guid? id)
    {
        if (!accounts.Accounts.Any(a => a.Settings.AccountId == Account)) return NotFound();
        Export = id is { } key ? Selected.Exports.Find(key) : Selected.Exports.Latest();
        return id.HasValue && Export is null ? NotFound() : Page();
    }

    public IActionResult OnPostStart()
    {
        if (!accounts.Accounts.Any(a => a.Settings.AccountId == Account)) return NotFound();
        var id = Selected.Exports.Start(Selected.Pool, DateTimeOffset.UtcNow);
        return RedirectToPage("/PoolExports", new { id, account = Account });
    }

    public IActionResult OnGetDownload(Guid id)
    {
        if (!accounts.Accounts.Any(a => a.Settings.AccountId == Account)) return NotFound();
        if (Selected.Exports.Find(id) is not { Status: "completed" } export) return NotFound();
        var path = Path.GetFullPath(Path.Combine(Selected.Settings.ExportDirectory, export.FileName));
        return System.IO.File.Exists(path)
            ? PhysicalFile(path, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", export.FileName)
            : NotFound();
    }
}
