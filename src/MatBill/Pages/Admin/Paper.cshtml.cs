using MatBill.Configuration;
using MatBill.Services;
using MatBill.Services.Paper;
using Microsoft.AspNetCore.Mvc;

namespace MatBill.Pages.Admin;

/// <summary>
/// Receipts from MatPaper: the address, a personal key of a MatPaper user and which documents become expenses (tags, type, only confirmed ones), how often
/// the expenses are brought in step, a test of the connection and a run by hand. What a run does is <see cref="PaperSyncService"/>.
/// </summary>
public sealed class PaperModel(ConfigStore config, SecretProtector secrets, PaperSyncService sync, ActivityLogger log) : PageModelBase
{
    public sealed class InputModel
    {
        public string? Url { get; set; }

        public string? PublicUrl { get; set; }

        /// <summary>The key (mp_…); empty keeps the stored one.</summary>
        public string? Key { get; set; }

        public string? Tags { get; set; }

        public string? DocumentType { get; set; }

        public bool OnlyConfirmed { get; set; } = true;

        public string? Category { get; set; }

        public int SyncHours { get; set; } = 6;
    }

    [BindProperty]
    public InputModel Input { get; set; } = new();

    public bool HasKey => !string.IsNullOrEmpty(config.Current.Paper.KeyProtected);

    public PaperConfig Current => config.Current.Paper;

    public IReadOnlyList<string> Categories => config.Current.Invoicing.ExpenseCategories;

    public string? TestResult { get; private set; }

    public bool TestOk { get; private set; }

    public void OnGet()
    {
        var p = config.Current.Paper;
        Input = new InputModel
        {
            Url = p.Url, PublicUrl = p.PublicUrl, Tags = p.Tags, DocumentType = p.DocumentType, OnlyConfirmed = p.OnlyConfirmed, Category = p.Category, SyncHours = p.SyncHours,
        };
        Prepare();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        Prepare();
        if (!Validate())
        {
            return Page();
        }

        Save();
        await log.LogAsync(L["Admin.Paper.Log.Changed"], "Paper");
        Flash(L["Admin.Saved"]);
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostTestAsync()
    {
        Prepare();
        if (!Validate())
        {
            return Page();
        }

        Save();
        try
        {
            var me = await sync.TestAsync(HttpContext.RequestAborted);
            TestOk = true;
            TestResult = L["Admin.Paper.Test.Ok", string.IsNullOrWhiteSpace(me.DisplayName) ? me.Username : me.DisplayName, me.KeyName].Value;
        }
        catch (PaperException ex)
        {
            TestResult = ex.Message;
        }

        return Page();
    }

    public async Task<IActionResult> OnPostRunAsync()
    {
        Prepare();
        if (!Validate())
        {
            return Page();
        }

        Save();
        if (!config.Current.Paper.IsConfigured)
        {
            ModelState.AddModelError("Input.Url", L["Admin.Paper.Error.Missing"]);
            return Page();
        }

        var (ok, message) = await sync.RunAndRecordAsync(HttpContext.RequestAborted);
        if (ok)
        {
            Flash(message);
        }
        else
        {
            FlashError(message);
        }

        return RedirectToPage();
    }

    private bool Validate()
    {
        if (!string.IsNullOrWhiteSpace(Input.Url) && !IsHttp(Input.Url))
        {
            ModelState.AddModelError("Input.Url", L["Admin.Paper.Url.Invalid"]);
        }

        if (!string.IsNullOrWhiteSpace(Input.PublicUrl) && !IsHttp(Input.PublicUrl))
        {
            ModelState.AddModelError("Input.PublicUrl", L["Admin.Paper.Url.Invalid"]);
        }

        if (!string.IsNullOrWhiteSpace(Input.Key) && !Input.Key.Trim().StartsWith("mp_", StringComparison.Ordinal))
        {
            ModelState.AddModelError("Input.Key", L["Admin.Paper.Key.Invalid"]);
        }

        if (!string.IsNullOrWhiteSpace(Input.Url) && string.IsNullOrWhiteSpace(Input.Tags))
        {
            ModelState.AddModelError("Input.Tags", L["Admin.Paper.Error.NoTags"]);
        }

        if (Input.SyncHours is < 0 or > 168)
        {
            ModelState.AddModelError("Input.SyncHours", L["Admin.Paper.SyncHours.Range"]);
        }

        return ModelState.IsValid;
    }

    private static bool IsHttp(string url)
        => Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    private void Save() => config.Update(c =>
    {
        c.Paper.Url = Input.Url?.Trim().TrimEnd('/') ?? "";
        c.Paper.PublicUrl = Input.PublicUrl?.Trim().TrimEnd('/') ?? "";
        c.Paper.Tags = string.Join(", ", (Input.Tags ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        c.Paper.DocumentType = Input.DocumentType?.Trim() ?? "";
        c.Paper.OnlyConfirmed = Input.OnlyConfirmed;
        c.Paper.Category = Input.Category?.Trim() ?? "";
        c.Paper.SyncHours = Input.SyncHours;
        if (!string.IsNullOrWhiteSpace(Input.Key))
        {
            c.Paper.KeyProtected = secrets.Protect(Input.Key.Trim());
        }
    });

    private void Prepare()
    {
        Head(L["Admin.Paper.Title"], L["Admin.Paper.Sub"], (L["Admin.Settings"], null), (L["Admin.Paper.Title"], null));
        ViewData["Width"] = "narrow";
    }
}
