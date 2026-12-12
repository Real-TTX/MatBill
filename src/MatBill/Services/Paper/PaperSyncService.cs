using System.Globalization;
using MatBill.Configuration;
using MatBill.Domain.Billing;
using MatBill.Data;
using MatBill.Data.Entities;
using MatBill.Localization;
using MatBill.Storage;
using Microsoft.EntityFrameworkCore;

namespace MatBill.Services.Paper;

/// <summary>What one run did.</summary>
public sealed record PaperSyncResult(int Found, int Created, int Updated, int Changed, int Gone, int Back, IReadOnlyList<string> Problems)
{
    /// <summary>The run in words, for the settings page and the activity log.</summary>
    public string Summary => Text.T("Admin.Paper.Result", Found, Created, Updated + Changed, Gone, Back)
        + (Problems.Count == 0 ? "" : " " + Text.T("Admin.Paper.Result.Problems", Problems.Count));
}

/// <summary>
/// Keeps the expenses in step with the documents of MatPaper that carry the tags of the settings (Einstellungen › MatPaper), as MatPaper's docs/API.md
/// describes it. One rule above all: <b>what was booked stays booked</b>. MatBill never deletes an expense because of MatPaper.
/// <list type="bullet">
/// <item>A new document becomes an expense "zu prüfen" with its file as the receipt (<c>ImportSource</c> = matpaper, <c>ImportRef</c> = the document's id, so a
/// second run adds nothing). An e-invoice is read from the file itself (exact rate); otherwise MatPaper's amounts count.</item>
/// <item>A document that changed in MatPaper (a newer "modified"): an expense nobody has checked yet takes the changes over; a checked one keeps its values and is
/// marked "zu prüfen" again, with a note, when amount, date or invoice number changed in MatPaper.</item>
/// <item>A document that is no longer offered (the tag was removed, it was ignored, deleted or is no longer shared with the key's user): the expense stays, gets
/// <c>ImportGoneDate</c> and is marked "zu prüfen", so a person decides. When it comes back the mark goes.</item>
/// <item>An expense a person deleted in MatBill is not brought back.</item>
/// </list>
/// A run that cannot read the whole list changes nothing (a half list must not look like removals).
/// </summary>
public sealed class PaperSyncService(MbDbContext db, ConfigStore config, SecretProtector secrets, PaperClient client, NumberService numbers,
    FileStoreService files, ActivityLogger activity, TimeProvider clock)
{
    public const string Source = "matpaper";

    // the scheduler and the button must not run at the same time (both would add the same documents)
    private static readonly SemaphoreSlim OneAtATime = new(1, 1);

    /// <summary>The API of MatPaper with the address and key of the settings.</summary>
    public IPaperSource Connect()
    {
        var paper = config.Current.Paper;
        return client.Use(paper.Url, secrets.Unprotect(paper.KeyProtected));
    }

    /// <summary>Who the key belongs to in MatPaper, or a <see cref="PaperException"/>.</summary>
    public Task<PaperMe> TestAsync(CancellationToken ct) => Connect().MeAsync(ct);

    /// <summary>A run with the settings; its result (or what went wrong) is kept in the settings and the activity log. Never throws for MatPaper's sake.</summary>
    public async Task<(bool Ok, string Message)> RunAndRecordAsync(CancellationToken ct)
    {
        bool ok;
        string message;
        try
        {
            var result = await RunAsync(Connect(), ct);
            ok = true;
            message = result.Summary;
        }
        catch (PaperException ex)
        {
            ok = false;
            message = ex.Message;
        }

        config.Update(c =>
        {
            c.Paper.LastSyncUtc = clock.GetUtcNow().UtcDateTime;
            c.Paper.LastResult = message;
            c.Paper.LastOk = ok;
        });
        await activity.LogAsync(Text.T(ok ? "Admin.Paper.Log.Run" : "Admin.Paper.Log.Failed"), nameof(Expense), null, message);
        return (ok, message);
    }

    /// <summary>One run against <paramref name="source"/>.</summary>
    public async Task<PaperSyncResult> RunAsync(IPaperSource source, CancellationToken ct)
    {
        var paper = config.Current.Paper;
        if (paper.TagList.Count == 0)
        {
            throw new PaperException(Text.T("Admin.Paper.Error.NoTags"));
        }

        await OneAtATime.WaitAsync(ct);
        try
        {
            var documents = await source.DocumentsAsync(paper.TagList, paper.DocumentType, paper.OnlyConfirmed, ct);
            var today = Fmt.Today(clock);

            // every expense that came from MatPaper, also the deleted ones (a person deleted it: it does not come back)
            var known = (await db.Expense.IgnoreQueryFilters().Where(e => e.ImportSource == Source && e.ImportRef != null).ToListAsync(ct))
                .GroupBy(e => e.ImportRef!)
                .ToDictionary(g => g.Key, g => g.OrderBy(e => e.UpdateState == UpdateState.Deleted).First());

            int created = 0, updated = 0, changed = 0, gone = 0, back = 0;
            var problems = new List<string>();
            var offered = new HashSet<string>();

            foreach (var document in documents)
            {
                ct.ThrowIfCancellationRequested();
                var reference = document.Id.ToString(CultureInfo.InvariantCulture);
                offered.Add(reference);
                var version = Version(document);

                if (known.TryGetValue(reference, out var expense))
                {
                    if (expense.UpdateState == UpdateState.Deleted)
                    {
                        continue;
                    }

                    if (expense.ImportGoneDate is not null)
                    {
                        expense.ImportGoneDate = null;
                        back++;
                    }

                    if (expense.ImportVersion != version)
                    {
                        if (expense.NeedsReview)
                        {
                            Apply(expense, document, null);
                            updated++;
                        }
                        else if (Facts(expense.ImportVersion) != Facts(version))
                        {
                            expense.NeedsReview = true;
                            expense.Note = Join(expense.Note, Text.T("Finance.Paper.ChangedNote", Fmt.Date(today)));
                            changed++;
                        }

                        expense.ImportVersion = version;
                    }

                    continue;
                }

                byte[] bytes;
                try
                {
                    bytes = await source.FileAsync(document.Id, ct);
                }
                catch (PaperException ex)
                {
                    problems.Add($"{document.Title}: {ex.Message}");
                    continue;
                }

                var fileName = string.IsNullOrWhiteSpace(document.FileName) ? $"matpaper-{document.Id}.pdf" : document.FileName;
                var receipt = EInvoice.Read(bytes, fileName);
                var fresh = new Expense
                {
                    TaxRate = config.Current.Invoicing.DefaultTaxRate,
                    Category = !string.IsNullOrWhiteSpace(paper.Category) ? paper.Category : config.Current.Invoicing.ExpenseCategories.LastOrDefault() ?? "Sonstiges",
                    NeedsReview = true,
                    ImportSource = Source,
                    ImportRef = reference,
                    ImportVersion = version,
                };
                Apply(fresh, document, receipt);
                fresh.Number = await numbers.NextExpenseNumberAsync(fresh.ExpenseDate, ct);
                fresh.ReceiptFile = await files.SaveAsync(bytes, fileName, ExpenseService.ContentType(fileName), ct);
                db.Expense.Add(fresh);
                await db.SaveChangesAsync(ct);
                known[reference] = fresh;
                created++;
            }

            // what MatPaper no longer offers: kept, marked for a person
            foreach (var expense in known.Values.Where(e => e.UpdateState != UpdateState.Deleted && e.ImportGoneDate is null && !offered.Contains(e.ImportRef!)))
            {
                expense.ImportGoneDate = today;
                expense.NeedsReview = true;
                gone++;
            }

            await db.SaveChangesAsync(ct);
            return new PaperSyncResult(documents.Count, created, updated, changed, gone, back, problems);
        }
        finally
        {
            OneAtATime.Release();
        }
    }

    /// <summary>
    /// The version of a document: when it was last changed in MatPaper, and the facts a booking rests on (gross, date, invoice number). A checked expense is
    /// marked again only when those facts changed in MatPaper, not for a new title or tag, and not because the person booked another amount on purpose.
    /// </summary>
    public static string Version(PaperDocument document)
        => document.Modified.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)
           + "|" + document.Invoice?.Gross?.ToString(CultureInfo.InvariantCulture)
           + "|" + document.Date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
           + "|" + document.Invoice?.Number;

    /// <summary>The facts part of a version (everything after the moment); empty for a version of an older form.</summary>
    private static string Facts(string? version)
    {
        var at = version?.IndexOf('|') ?? -1;
        return at < 0 ? "" : version![(at + 1)..];
    }

    /// <summary>
    /// The facts of the document into the expense. The receipt's own e-invoice data (read from the file) wins for the amounts, as it gives the exact rate;
    /// else MatPaper's amounts: net and tax when it has them, else the gross split by the rate.
    /// </summary>
    private void Apply(Expense expense, PaperDocument document, ReceiptData? receipt)
    {
        var invoice = document.Invoice;
        expense.Supplier = Shorten(document.Correspondent?.Name ?? receipt?.Supplier ?? document.Title, 200);
        expense.ExpenseDate = document.Date ?? receipt?.Date ?? DateOnly.FromDateTime(document.Added);
        expense.SupplierInvoiceNumber = (invoice?.Number ?? receipt?.Number ?? expense.SupplierInvoiceNumber) is { } number ? Shorten(number, 100) : null;
        expense.SupplierIban = invoice?.SellerIban ?? receipt?.SupplierIban ?? expense.SupplierIban;
        expense.DueDate = invoice?.DueDate ?? receipt?.DueDate ?? expense.DueDate;
        expense.Description = Shorten(document.Title, 500);
        expense.FromEInvoice = invoice?.FromEInvoice == true || receipt?.FromEInvoice == true;

        if (receipt is { FromEInvoice: true, Gross: { } exactGross })
        {
            if (receipt.TaxRate is { } exactRate)
            {
                expense.TaxRate = exactRate;
            }

            expense.GrossAmount = exactGross;
            expense.NetAmount = receipt.Net ?? ExpenseService.Amounts(null, exactGross, expense.TaxRate).Net;
            expense.TaxAmount = receipt.Tax ?? exactGross - expense.NetAmount;
            return;
        }

        if (invoice?.Gross is not { } gross)
        {
            return; // no amount known: the person types it when checking
        }

        if (invoice.Net is { } net && invoice.Tax is { } tax)
        {
            if (net != 0 && RateOf(net, tax) is { } rate)
            {
                expense.TaxRate = rate;
            }

            expense.GrossAmount = gross;
            expense.NetAmount = net;
            expense.TaxAmount = tax;
            return;
        }

        var split = ExpenseService.Amounts(null, gross, expense.TaxRate);
        (expense.NetAmount, expense.TaxAmount, expense.GrossAmount) = split;
    }

    /// <summary>The usual rate (19, 7, 0) that tax / net comes to, within half a point; null for anything else (mixed rates).</summary>
    private static decimal? RateOf(decimal net, decimal tax)
    {
        var percent = tax / net * 100m;
        foreach (var rate in InvoiceMath.CommonTaxRates)
        {
            if (Math.Abs(percent - rate) <= 0.5m)
            {
                return rate;
            }
        }

        return null;
    }

    private static string Join(string? note, string line) => string.IsNullOrWhiteSpace(note) ? line : note.TrimEnd() + "\n" + line;

    private static string Shorten(string text, int length) => text.Length <= length ? text : text[..length];
}

/// <summary>Brings the expenses in step with MatPaper every <see cref="PaperConfig.SyncHours"/> hours (0 = only with the button on the settings page).</summary>
public sealed class PaperScheduler(IServiceScopeFactory scopes, ConfigStore config, TimeProvider clock, ILogger<PaperScheduler> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(2), stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                var paper = config.Current.Paper;
                var due = paper.IsConfigured && paper.SyncHours > 0
                    && (paper.LastSyncUtc is null || paper.LastSyncUtc.Value.AddHours(paper.SyncHours) <= clock.GetUtcNow().UtcDateTime);
                if (due)
                {
                    try
                    {
                        using var scope = scopes.CreateScope();
                        using (scope.ServiceProvider.GetRequiredService<ICurrentUser>().RunAs(null, Text.T("System.Automatic")))
                        {
                            await scope.ServiceProvider.GetRequiredService<PaperSyncService>().RunAndRecordAsync(stoppingToken);
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        logger.LogError(ex, "The MatPaper run failed.");
                    }
                }

                await Task.Delay(TimeSpan.FromMinutes(10), stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
            // the application is stopping
        }
    }
}
