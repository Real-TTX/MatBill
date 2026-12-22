using System.ComponentModel.DataAnnotations;
using MatBill.Domain.Billing;
using MatBill.Data;
using MatBill.Data.Entities;
using MatBill.Services;
using MatBill.UiKit;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace MatBill.Pages.Expenses;

/// <summary>One expense: the receipt beside the form, supplier, category, amounts (gross or net, the rest is worked out), paid or open, the bookings that paid it.</summary>
public sealed class EditModel(MbDbContext db, ExpenseService expenses, MatchingService matching, NavCounts nav, ActivityLogger log, Configuration.ConfigStore config) : PageModelBase
{
    /// <summary>The document in MatPaper this expense was taken from (opened in the browser), or null.</summary>
    public string? PaperLink => Expense is { ImportSource: Services.Paper.PaperSyncService.Source, ImportRef: { } reference } && config.Current.Paper.BrowserUrl is { Length: > 0 } url
        ? $"{url}/Documents/Edit?id={Uri.EscapeDataString(reference)}"
        : null;

    public sealed class InputModel
    {
        [Required(ErrorMessage = "Expenses.Edit.Supplier.Required"), StringLength(200)]
        [Display(Name = "Expenses.Supplier")]
        public string Supplier { get; set; } = "";

        public DateOnly? ExpenseDate { get; set; }

        [StringLength(100)]
        public string? SupplierInvoiceNumber { get; set; }

        public string Category { get; set; } = "Sonstiges";

        [StringLength(500)]
        public string? Description { get; set; }

        /// <summary>"gross" or "net": which amount was typed.</summary>
        public string Entry { get; set; } = "gross";

        public string? Amount { get; set; }

        public string TaxRate { get; set; } = "19";

        public bool Paid { get; set; }

        public DateOnly? PaidDate { get; set; }

        public DateOnly? DueDate { get; set; }

        [StringLength(4000)]
        public string? Note { get; set; }
    }

    private long? _id;

    [BindProperty(SupportsGet = true)]
    public long? Id { get => _id; set => _id = value > 0 ? value : null; }

    [BindProperty]
    public InputModel Input { get; set; } = new();

    [BindProperty]
    public IFormFile? Receipt { get; set; }

    public Expense? Expense { get; private set; }

    /// <summary>The bank bookings that pay this expense.</summary>
    public List<BankTransaction> Payments { get; private set; } = [];

    /// <summary>Where the expense stands with its bookings; null without one.</summary>
    public Settlement? Settlement => Expense is { } e && Payments.Count > 0 ? new(e.GrossAmount, -Payments.Sum(p => p.Amount), e.Status == ExpenseStatus.Paid) : null;

    public IReadOnlyList<string> Categories => expenses.Categories;

    public List<string> Suppliers { get; private set; } = [];

    public async Task<IActionResult> OnGetAsync()
    {
        if (Id is { } id)
        {
            var e = await expenses.FindAsync(id);
            if (e is null)
            {
                return NotFound();
            }

            Expense = e;
            Input = new InputModel
            {
                Supplier = e.Supplier, ExpenseDate = e.ExpenseDate, SupplierInvoiceNumber = e.SupplierInvoiceNumber, Category = e.Category, Description = e.Description,
                Entry = "gross", Amount = e.GrossAmount == 0 ? null : Amount.Edit(e.GrossAmount), TaxRate = Amount.Quantity(e.TaxRate),
                Paid = e.Status == ExpenseStatus.Paid, PaidDate = e.PaidDate, DueDate = e.DueDate, Note = e.Note,
            };
        }
        else
        {
            var fresh = expenses.New();
            Input = new InputModel { ExpenseDate = fresh.ExpenseDate, Category = fresh.Category, TaxRate = Amount.Quantity(fresh.TaxRate) };
        }

        await LoadAsync();
        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        var expense = Id is { } id ? await expenses.FindAsync(id) : expenses.New();
        if (expense is null)
        {
            return NotFound();
        }

        Expense = expense.Id == 0 ? null : expense;
        if (!Amount.TryParse(Input.Amount, out var amount))
        {
            ModelState.AddModelError("Input.Amount", L["Expenses.Edit.Amount.Required"]);
        }

        if (!Amount.TryParse(Input.TaxRate, out var rate) || rate is < 0 or > 100)
        {
            ModelState.AddModelError("Input.TaxRate", L["Expenses.Edit.TaxRate.Range"]);
        }

        if (Receipt is { Length: > 0 })
        {
            var problem = await expenses.AttachAsync(expense, Receipt);
            if (problem is not null)
            {
                ModelState.AddModelError(nameof(Receipt), problem);
            }
        }

        if (!ModelState.IsValid)
        {
            await LoadAsync();
            return Page();
        }

        var (net, tax, gross) = ExpenseService.Amounts(Input.Entry == "net" ? amount : null, Input.Entry == "net" ? null : amount, rate);
        expense.Supplier = Input.Supplier.Trim();
        expense.ExpenseDate = Input.ExpenseDate ?? expenses.Today;
        expense.SupplierInvoiceNumber = string.IsNullOrWhiteSpace(Input.SupplierInvoiceNumber) ? null : Input.SupplierInvoiceNumber.Trim();
        expense.Category = Categories.Contains(Input.Category) ? Input.Category : "Sonstiges";
        expense.Description = string.IsNullOrWhiteSpace(Input.Description) ? null : Input.Description.Trim();
        expense.TaxRate = rate;
        expense.NetAmount = net;
        expense.TaxAmount = tax;
        expense.GrossAmount = gross;
        expense.DueDate = Input.DueDate;
        expense.Note = string.IsNullOrWhiteSpace(Input.Note) ? null : Input.Note.Trim();
        expense.Status = Input.Paid ? ExpenseStatus.Paid : ExpenseStatus.Open;
        expense.PaidDate = Input.Paid ? Input.PaidDate ?? expense.PaidDate ?? expenses.Today : null;
        var isNew = expense.Id == 0;
        await expenses.SaveAsync(expense);
        nav.Invalidate();
        await log.LogAsync(isNew ? L["Expenses.Log.Created"] : L["Expenses.Log.Changed"], nameof(Expense), expense.Id, $"{expense.Number} · {expense.Supplier} · {Fmt.Money(expense.GrossAmount)}");
        Flash(isNew ? L["Expenses.Edit.Created", expense.Number] : L["Expenses.Edit.Saved"]);
        var next = await db.Expense.Where(e => e.NeedsReview && e.Id != expense.Id).OrderBy(e => e.Id).Select(e => (long?)e.Id).FirstOrDefaultAsync();
        return next is { } nextId ? RedirectToPage(new { id = nextId }) : RedirectToPage("/Expenses/Index");
    }

    public async Task<IActionResult> OnPostDeleteAsync()
    {
        var expense = Id is { } id ? await expenses.FindAsync(id) : null;
        if (expense is not null)
        {
            foreach (var t in await db.BankTransaction.Where(t => t.ExpenseId == expense.Id).ToListAsync())
            {
                await matching.UnassignAsync(t);
            }

            db.Expense.Remove(expense);
            await db.SaveChangesAsync();
            nav.Invalidate();
            await log.LogAsync(L["Expenses.Log.Deleted"], nameof(Expense), expense.Id, expense.Number);
            Flash(L["Expenses.Edit.Deleted"]);
        }

        return RedirectToPage("/Expenses/Index");
    }

    private async Task LoadAsync()
    {
        var title = Expense is null ? L["Expenses.Edit.NewTitle"].Value : Expense.Supplier;
        Head(title, Expense is null ? null : Expense.FromEInvoice ? L["Expenses.Edit.Sub.EInvoice", Expense.Number].Value : L["Expenses.Edit.Sub", Expense.Number].Value, (L["Expenses.Title"], "/Expenses"), (Expense?.Number ?? L["Common.New"].Value, null));
        ViewData["ActiveHref"] = "/Expenses";
        ViewData["Width"] = "wide";
        Suppliers = await expenses.SuppliersAsync();
        if (Expense is not null)
        {
            Payments = await matching.BookingsOfExpenseAsync(Expense.Id);
        }
    }

    public bool ReceiptIsImage => Expense?.ReceiptFile?.ContentType is "image/png" or "image/jpeg" or "image/webp";

    public bool ReceiptIsPdf => Expense?.ReceiptFile?.ContentType == "application/pdf";
}
