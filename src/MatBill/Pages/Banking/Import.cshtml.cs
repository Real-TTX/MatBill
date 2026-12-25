using MatBill.Configuration;
using MatBill.Core.Banking;
using MatBill.Data;
using MatBill.Data.Entities;
using MatBill.Services;
using MatBill.UiKit;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace MatBill.Pages.Banking;

/// <summary>
/// Imports a statement file in two steps: the file is read and shown (format, bookings, for a CSV the columns as they were recognized, changeable), then imported.
/// The file waits in the scratch folder of the data volume between the steps, named by a random token.
/// </summary>
public sealed class ImportModel(MbDbContext db, BankingService banking, ConfigStore config, NavCounts nav) : PageModelBase
{
    public sealed class MappingInput
    {
        public int? BookingDate { get; set; }

        public int? ValueDate { get; set; }

        public int? Amount { get; set; }

        public int? Debit { get; set; }

        public int? Credit { get; set; }

        public int? DebitCreditMark { get; set; }

        public int? Name { get; set; }

        public int? Payee { get; set; }

        public int? Iban { get; set; }

        public List<int> Purpose { get; set; } = [];

        public int? Currency { get; set; }

        public int? Reference { get; set; }

        public int? Status { get; set; }

        public bool InvertSign { get; set; }

        public CsvMapping ToMapping() => new()
        {
            BookingDate = BookingDate, ValueDate = ValueDate, Amount = Amount, Debit = Debit, Credit = Credit, DebitCreditMark = DebitCreditMark, Name = Name, Payee = Payee, Iban = Iban,
            Purpose = Purpose, Currency = Currency, Reference = Reference, Status = Status, InvertSign = InvertSign,
        };

        public static MappingInput From(CsvMapping m) => new()
        {
            BookingDate = m.BookingDate, ValueDate = m.ValueDate, Amount = m.Amount, Debit = m.Debit, Credit = m.Credit, DebitCreditMark = m.DebitCreditMark, Name = m.Name, Payee = m.Payee, Iban = m.Iban,
            Purpose = m.Purpose, Currency = m.Currency, Reference = m.Reference, Status = m.Status, InvertSign = m.InvertSign,
        };
    }

    [BindProperty(SupportsGet = true, Name = "account")]
    public long? AccountId { get; set; }

    [BindProperty]
    public IFormFile? Statement { get; set; }

    [BindProperty]
    public string? Token { get; set; }

    [BindProperty]
    public string? FileName { get; set; }

    [BindProperty]
    public MappingInput Mapping { get; set; } = new();

    public List<BankAccount> Accounts { get; private set; } = [];

    public ImportPreview? Preview { get; private set; }

    /// <summary>The bookings of the file next to what is stored: this shows what an import would add without importing.</summary>
    public IReadOnlyList<ComparedLine> Compared { get; private set; } = [];

    /// <summary>Why the file must not go into the chosen account (<see cref="ProblemText"/>).</summary>
    public string? Refusal { get; private set; }

    public void OnGet() => Prepare();

    private void Prepare()
    {
        Head(L["Banking.ImportStatement"], L["Banking.Import.Sub"], (L["Banking.Title"], "/Banking"), (L["Banking.Import"], null));
        ViewData["ActiveHref"] = "/Banking";
        ViewData["Width"] = "wide";
        Accounts = [.. db.BankAccount.AsNoTracking().Where(a => a.IsActive).OrderBy(a => a.Name)];
    }

    public async Task<IActionResult> OnPostPreviewAsync()
    {
        Prepare();
        var account = await AccountAsync();
        if (account is null)
        {
            ModelState.AddModelError(nameof(AccountId), L["Banking.Import.ChooseAccount"]);
        }

        byte[]? bytes = null;
        if (Statement is { Length: > 0 and <= 20 * 1024 * 1024 })
        {
            using var buffer = new MemoryStream();
            await Statement.CopyToAsync(buffer);
            bytes = buffer.ToArray();
            Token = Guid.NewGuid().ToString("N");
            FileName = Path.GetFileName(Statement.FileName);
            await System.IO.File.WriteAllBytesAsync(PathOf(Token), bytes);
        }
        else if (!string.IsNullOrEmpty(Token) && Guid.TryParseExact(Token, "N", out _) && System.IO.File.Exists(PathOf(Token)))
        {
            bytes = await System.IO.File.ReadAllBytesAsync(PathOf(Token));
        }
        else
        {
            ModelState.AddModelError(nameof(Statement), L["Banking.Import.ChooseFile"]);
        }

        if (!ModelState.IsValid || bytes is null)
        {
            return Page();
        }

        // A second round keeps the columns the person chose; the first one takes the saved or guessed ones.
        await ShowAsync(account!, banking.Read(bytes, account, Request.Form.ContainsKey("Mapping.BookingDate") ? Mapping.ToMapping() : null));
        if (Preview!.Mapping is not null)
        {
            Mapping = MappingInput.From(Preview.Mapping);
        }

        return Page();
    }

    private async Task ShowAsync(BankAccount account, ImportPreview preview)
    {
        Preview = preview;
        Refusal = await banking.RefusalAsync(account, preview.Info, HttpContext.RequestAborted);
        Compared = Refusal is null ? await banking.CompareAsync(account, preview.Lines, HttpContext.RequestAborted) : [];
    }

    public async Task<IActionResult> OnPostImportAsync()
    {
        Prepare();
        var account = await AccountAsync();
        if (account is null || string.IsNullOrEmpty(Token) || !Guid.TryParseExact(Token, "N", out _) || !System.IO.File.Exists(PathOf(Token)))
        {
            FlashError(L["Banking.Import.FileGone"]);
            return RedirectToPage(new { account = AccountId });
        }

        var bytes = await System.IO.File.ReadAllBytesAsync(PathOf(Token));
        var preview = banking.Read(bytes, account, Request.Form.ContainsKey("Mapping.BookingDate") ? Mapping.ToMapping() : null);
        await ShowAsync(account, preview);
        if (Refusal is not null)
        {
            return Page();
        }

        if (preview.Lines.Count == 0)
        {
            ModelState.AddModelError(string.Empty, L["Banking.Import.NoLinesError"]);
            return Page();
        }

        var import = await banking.ImportAsync(account, preview.Lines, preview.Format.ToString().ToUpperInvariant(), FileName, preview.Info, preview.Table, preview.Mapping);
        System.IO.File.Delete(PathOf(Token));
        nav.Invalidate();
        string done = import.Duplicates > 0 ? L["Banking.Import.DoneWithDuplicates", import.Added, import.Duplicates, import.Matched] : L["Banking.Import.Done", import.Added, import.Matched];
        var twice = await db.BankTransaction.CountAsync(t => t.BankImportId == import.Id && t.MaybeTwice);
        Flash(twice == 0 ? done : $"{done} {L["Banking.Import.DoneTwice", twice].Value}");
        return RedirectToPage("/Banking/Index", twice == 0 ? new { account = account.Id, status = (string?)null } : new { account = account.Id, status = (string?)"twice" });
    }

    private async Task<BankAccount?> AccountAsync() => AccountId is { } id ? await db.BankAccount.FirstOrDefaultAsync(a => a.Id == id) : null;

    private string PathOf(string token)
    {
        var folder = Path.Combine(config.DataDir, "tmp");
        Directory.CreateDirectory(folder);
        return Path.Combine(folder, $"import-{token}.bin");
    }

    public string FormatName => Preview?.Format switch
    {
        StatementFormat.Camt => "CAMT (ISO 20022, XML)",
        StatementFormat.Mt940 => "MT940 (SWIFT)",
        _ => "CSV",
    };

    /// <summary>A problem of the file in the language of the page: the reader names it by a text key and its arguments (<see cref="StatementProblem"/>); other texts stay as they are.</summary>
    public string ProblemText(string problem)
    {
        var (key, arguments) = StatementProblem.Split(problem);
        var text = arguments.Length == 0 ? L[key] : L[key, [.. arguments.Cast<object>()]];
        return text.ResourceNotFound ? problem : text.Value;
    }
}
