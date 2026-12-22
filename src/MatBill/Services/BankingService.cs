using System.Text.Json;
using MatBill.Configuration;
using MatBill.Core.Banking;
using MatBill.Data;
using MatBill.Data.Entities;
using MatBill.Localization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace MatBill.Services;

/// <summary>A statement file as it was read, before it is imported: the format, the bookings and, for a CSV, the table and the columns it was read with.</summary>
public sealed record ImportPreview(StatementFormat Format, CsvTable? Table, CsvMapping? Mapping, List<StatementLine> Lines, StatementInfo Info, List<string> Problems);

/// <summary>The mapping of a CSV kept per account, with the headers it belongs to (a different file of the bank gets a new guess).</summary>
public sealed record SavedMapping(string[] Headers, CsvMapping Mapping);

/// <summary>
/// Bank accounts and their bookings: statement files (CSV of any bank, CAMT, MT940) are read, compared with what is there (nothing comes twice) and imported;
/// then <see cref="MatchingService"/> assigns what it can.
/// </summary>
public sealed class BankingService(MbDbContext db, MatchingService matching, ConfigStore config, ActivityLogger activity, TimeProvider clock)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public ImportPreview Read(byte[] bytes, BankAccount? account, CsvMapping? mapping = null)
    {
        var text = CsvStatement.Decode(bytes);
        var problems = new List<string>();
        switch (StatementFormats.Detect(text))
        {
            case StatementFormat.Camt:
                var (camt, camtInfo) = CamtStatement.Read(text);
                return new ImportPreview(StatementFormat.Camt, null, null, camt, camtInfo, problems);
            case StatementFormat.Mt940:
                var (mt, mtInfo) = Mt940Statement.Read(text);
                return new ImportPreview(StatementFormat.Mt940, null, null, mt, mtInfo, problems);
            default:
                var table = CsvStatement.Read(text);
                if (table.Headers.Count == 0)
                {
                    problems.Add(Text.T("Finance.Import.NoTable"));
                    return new ImportPreview(StatementFormat.Csv, table, null, [], new StatementInfo(null, null, null), problems);
                }

                mapping ??= Saved(account, table) ?? CsvStatement.Guess(table);
                var lines = CsvStatement.Lines(table, mapping, problems, account?.Currency ?? "EUR");
                return new ImportPreview(StatementFormat.Csv, table, mapping, lines, new StatementInfo(null, null, null), problems);
        }
    }

    private static CsvMapping? Saved(BankAccount? account, CsvTable table)
    {
        if (string.IsNullOrWhiteSpace(account?.CsvMapping))
        {
            return null;
        }

        try
        {
            var saved = JsonSerializer.Deserialize<SavedMapping>(account.CsvMapping, Json);
            return saved is not null && saved.Headers.SequenceEqual(table.Headers) ? saved.Mapping : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Imports the bookings into <paramref name="account"/>: new ones are added, known ones are counted as duplicates; then the matcher runs.</summary>
    public async Task<BankImport> ImportAsync(BankAccount account, IReadOnlyList<StatementLine> lines, string source, string? fileName, StatementInfo? info, CsvTable? table = null, CsvMapping? mapping = null, CancellationToken ct = default)
    {
        var keys = StatementDedup.Keys(lines);
        var known = (await db.BankTransaction.Where(t => t.BankAccountId == account.Id && keys.Contains(t.ImportKey)).Select(t => t.ImportKey).ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
        var import = new BankImport { BankAccountId = account.Id, Source = source, FileName = fileName, ImportDate = clock.GetUtcNow().UtcDateTime, Total = lines.Count };
        db.BankImport.Add(import);
        await db.SaveChangesAsync(ct);

        var added = new List<BankTransaction>();
        for (var i = 0; i < lines.Count; i++)
        {
            if (!known.Add(keys[i]))
            {
                import.Duplicates++;
                continue;
            }

            var l = lines[i];
            var t = new BankTransaction
            {
                BankAccountId = account.Id,
                BookingDate = l.BookingDate,
                ValueDate = l.ValueDate,
                Amount = l.Amount,
                Currency = l.Currency,
                CounterpartyName = Cut(l.CounterpartyName, 300),
                CounterpartyIban = Cut(l.CounterpartyIban?.Replace(" ", "", StringComparison.Ordinal), 40),
                Purpose = Cut(l.Purpose, 2000),
                EndToEndId = Cut(l.EndToEndId, 100),
                ImportKey = keys[i],
                BankImportId = import.Id,
            };
            db.BankTransaction.Add(t);
            added.Add(t);
        }

        import.Added = added.Count;
        if (info?.Balance is { } balance && (account.BalanceDate is null || info.BalanceDate >= account.BalanceDate))
        {
            account.Balance = balance;
            account.BalanceDate = info.BalanceDate;
        }

        if (string.IsNullOrWhiteSpace(account.Iban) && info?.Iban is { } iban)
        {
            account.Iban = iban;
        }

        if (table is not null && mapping is not null)
        {
            account.CsvMapping = JsonSerializer.Serialize(new SavedMapping([.. table.Headers], mapping), Json);
        }

        await db.SaveChangesAsync(ct);
        if (config.Current.Banking.AutoMatch && added.Count > 0)
        {
            import.Matched = await matching.AutoMatchAsync([.. added.Select(a => a.Id)], ct);
            await db.SaveChangesAsync(ct);
        }

        await activity.LogAsync(Text.T("Finance.Activity.TransactionsImported"), nameof(BankAccount), account.Id,
            Text.T("Finance.Activity.ImportSummary", account.Name, import.Added, import.Duplicates, import.Matched));
        return import;
    }

    /// <summary>The balance of an account that has none from its bank: the sum of its bookings.</summary>
    public async Task<decimal> SumAsync(long accountId, CancellationToken ct = default)
        => await db.BankTransaction.Where(t => t.BankAccountId == accountId).SumAsync(t => t.Amount, ct);

    private static string? Cut(string? text, int max) => text is null ? null : text.Length > max ? text[..max] : text;
}

/// <summary>Where an invoice or an expense stands: its amount, what its bookings paid of it, and whether it is marked as paid.</summary>
public sealed record Settlement(decimal Total, decimal Paid, bool IsPaid);

/// <summary>
/// Assigns bookings: money that came in to open invoices, money that went out to open expenses (<see cref="PaymentMatcher"/> scores them). The bookings of an
/// invoice or an expense add up: when they settle its amount it is paid, on the day of the last one; until then it stays open. Taking a booking back opens it
/// again unless the others pay all of it.
/// </summary>
public sealed class MatchingService(MbDbContext db, NumberService numbers, ExpenseService expenses, NotificationService notifications, ActivityLogger activity)
{
    public async Task<List<OpenItem>> OpenInvoicesAsync(CancellationToken ct = default)
    {
        var open = await db.Invoice.AsNoTracking().Include(i => i.Customer)
            .Where(i => i.Status == InvoiceStatus.Open && i.Kind == InvoiceKind.Invoice)
            .Select(i => new { i.Id, i.Number, i.GrossTotal, i.RecipientName, i.InvoiceDate, Iban = (string?)null })
            .ToListAsync(ct);
        var received = await ReceivedAsync([.. open.Select(i => i.Id)], ct);
        return [.. open.Select(i => new OpenItem(i.Id, "invoice", i.Number, i.GrossTotal, i.RecipientName, i.InvoiceDate, i.Iban, PaidOfOpen(i.GrossTotal, received.GetValueOrDefault(i.Id))))];
    }

    public async Task<List<OpenItem>> OpenExpensesAsync(CancellationToken ct = default)
    {
        var open = await db.Expense.AsNoTracking().Where(e => e.Status == ExpenseStatus.Open).ToListAsync(ct);
        var spent = await SpentAsync([.. open.Select(e => e.Id)], ct);
        return [.. open.Select(e => new OpenItem(e.Id, "expense", e.SupplierInvoiceNumber, e.GrossAmount, e.Supplier, e.ExpenseDate, e.SupplierIban, PaidOfOpen(e.GrossAmount, spent.GetValueOrDefault(e.Id))))];
    }

    /// <summary>Where the invoices and the expenses of these bookings stand, by booking (they come with both included; a cancelled invoice has no entry).</summary>
    public async Task<Dictionary<long, Settlement>> SettlementsAsync(IReadOnlyCollection<BankTransaction> bookings, CancellationToken ct = default)
    {
        var received = await ReceivedAsync([.. bookings.Where(t => t.InvoiceId is not null).Select(t => t.InvoiceId!.Value).Distinct()], ct);
        var spent = await SpentAsync([.. bookings.Where(t => t.ExpenseId is not null).Select(t => t.ExpenseId!.Value).Distinct()], ct);
        var result = new Dictionary<long, Settlement>();
        foreach (var t in bookings)
        {
            if (t.Invoice is { Status: InvoiceStatus.Open or InvoiceStatus.Paid } i)
            {
                result[t.Id] = new Settlement(i.GrossTotal, received.GetValueOrDefault(i.Id), i.Status == InvoiceStatus.Paid);
            }
            else if (t.Expense is { } e)
            {
                result[t.Id] = new Settlement(e.GrossAmount, spent.GetValueOrDefault(e.Id), e.Status == ExpenseStatus.Paid);
            }
        }

        return result;
    }

    /// <summary>
    /// The invoices and the expenses that are marked as paid although their bookings add up to another amount: a list to check, nothing is changed. Earlier
    /// versions marked them without comparing the amount; discounts and overpayments are in it as well. The same as scripts/check-bank-matches.sql.
    /// </summary>
    public async Task<(List<long> Invoices, List<long> Expenses)> PaidWithAnotherAmountAsync(CancellationToken ct = default)
    {
        var invoices = await Bookings.Where(t => t.Invoice!.Status == InvoiceStatus.Paid).GroupBy(t => new { t.Invoice!.Id, t.Invoice.GrossTotal })
            .Where(g => g.Sum(t => t.Amount) != g.Key.GrossTotal).Select(g => g.Key.Id).ToListAsync(ct);
        var expensesPaid = await Bookings.Where(t => t.Expense!.Status == ExpenseStatus.Paid).GroupBy(t => new { t.Expense!.Id, t.Expense.GrossAmount })
            .Where(g => -g.Sum(t => t.Amount) != g.Key.GrossAmount).Select(g => g.Key.Id).ToListAsync(ct);
        return (invoices, expensesPaid);
    }

    /// <summary>The bookings of an invoice, the first one first.</summary>
    public Task<List<BankTransaction>> BookingsOfInvoiceAsync(long id, CancellationToken ct = default)
        => Bookings.AsNoTracking().Include(t => t.BankAccount).Where(t => t.InvoiceId == id).OrderBy(t => t.BookingDate).ThenBy(t => t.Id).ToListAsync(ct);

    /// <summary>The bookings of an expense, the first one first.</summary>
    public Task<List<BankTransaction>> BookingsOfExpenseAsync(long id, CancellationToken ct = default)
        => Bookings.AsNoTracking().Include(t => t.BankAccount).Where(t => t.ExpenseId == id).OrderBy(t => t.BookingDate).ThenBy(t => t.Id).ToListAsync(ct);

    // An account that was removed keeps its assignments: what came in on it paid all the same.
    private IQueryable<BankTransaction> Bookings => db.BankTransaction.IgnoreQueryFilters();

    private Task<Dictionary<long, decimal>> ReceivedAsync(IReadOnlyCollection<long> invoiceIds, CancellationToken ct)
        => Bookings.Where(t => t.InvoiceId != null && invoiceIds.Contains(t.InvoiceId.Value)).GroupBy(t => t.InvoiceId!.Value)
            .Select(g => new { g.Key, Sum = g.Sum(t => t.Amount) }).ToDictionaryAsync(g => g.Key, g => g.Sum, ct);

    private Task<Dictionary<long, decimal>> SpentAsync(IReadOnlyCollection<long> expenseIds, CancellationToken ct)
        => Bookings.Where(t => t.ExpenseId != null && expenseIds.Contains(t.ExpenseId.Value)).GroupBy(t => t.ExpenseId!.Value)
            .Select(g => new { g.Key, Sum = -g.Sum(t => t.Amount) }).ToDictionaryAsync(g => g.Key, g => g.Sum, ct);

    private static bool PaysAll(decimal total, decimal paid) => paid > 0 && paid >= total;

    /// <summary>What was paid of an open item. Bookings that pay all of it although it is open no longer count: a person took that payment back.</summary>
    public static decimal PaidOfOpen(decimal total, decimal paid) => PaysAll(total, paid) ? 0 : paid;

    public async Task<IReadOnlyList<MatchCandidate>> CandidatesAsync(BankTransaction t, CancellationToken ct = default)
    {
        var items = t.Amount >= 0 ? await OpenInvoicesAsync(ct) : await OpenExpensesAsync(ct);
        return PaymentMatcher.Candidates(Info(t), items);
    }

    private static PaymentInfo Info(BankTransaction t) => new(t.Amount, t.BookingDate, t.CounterpartyName, t.CounterpartyIban, $"{t.Purpose} {t.EndToEndId}");

    /// <summary>Assigns every open booking (or the given ones) whose best match is clear. Returns how many were assigned.</summary>
    public async Task<int> AutoMatchAsync(IReadOnlyCollection<long>? ids = null, CancellationToken ct = default)
    {
        var open = await db.BankTransaction.Where(t => t.State == MatchState.Open && (ids == null || ids.Contains(t.Id))).OrderBy(t => t.BookingDate).ToListAsync(ct);
        if (open.Count == 0)
        {
            return 0;
        }

        var invoices = await OpenInvoicesAsync(ct);
        var expensesOpen = await OpenExpensesAsync(ct);
        var matched = 0;
        foreach (var t in open)
        {
            var pool = t.Amount >= 0 ? invoices : expensesOpen;
            if (PaymentMatcher.Auto(PaymentMatcher.Candidates(Info(t), pool)) is not { } best)
            {
                continue;
            }

            pool.Remove(best.Item);
            try
            {
                await AssignAsync(t, best.Item.Kind, best.Item.Id, automatic: true, best.Score, ct);
                matched++;
            }
            catch (InvoiceException)
            {
                // somebody paid, cancelled or deleted it since the list was read: the booking stays open
            }
        }

        if (matched > 0)
        {
            await notifications.NotifyAllAsync(NotificationTone.Success,
                () => (matched == 1 ? Text.T("Notify.Matched.TitleOne", matched) : Text.T("Notify.Matched.TitleMany", matched), Text.T("Notify.Matched.Text")),
                "/Banking?status=matched", null, ct);
        }

        return matched;
    }

    /// <summary>
    /// Assigns a booking and says where the invoice or the expense stands with it: paid when all its bookings together settle it
    /// (<see cref="PaymentMatcher.Settles"/>), still open when they do not. What a person marked as paid stays paid. An automatic assignment that does not fit
    /// (<see cref="PaymentMatcher.Fits"/>) is refused.
    /// </summary>
    public async Task<Settlement> AssignAsync(BankTransaction t, string kind, long id, bool automatic, int score, CancellationToken ct = default)
    {
        await using var transaction = await BeginAsync(ct);
        if (t.State == MatchState.Matched)
        {
            await UnassignAsync(t, ct);
        }

        Settlement settlement;
        if (kind == "invoice")
        {
            var invoice = await LockInvoiceAsync(id, ct) ?? throw new InvoiceException(Text.T("Finance.Match.InvoiceGone"));
            if (invoice.Status is not (InvoiceStatus.Open or InvoiceStatus.Paid))
            {
                throw new InvoiceException(Text.T("Billing.Invoice.OnlyOpenCanBePaid"));
            }

            var others = await Bookings.Where(o => o.InvoiceId == id && o.Id != t.Id).ToListAsync(ct);
            settlement = Add(new Settlement(invoice.GrossTotal, others.Sum(o => o.Amount), invoice.Status == InvoiceStatus.Paid), t.Amount, others, automatic);
            if (settlement.IsPaid && invoice.Status == InvoiceStatus.Open)
            {
                invoice.Status = InvoiceStatus.Paid;
                invoice.PaidDate = others.Append(t).Max(o => o.BookingDate);
            }

            t.InvoiceId = id;
            t.ExpenseId = null;
        }
        else
        {
            var expense = await LockExpenseAsync(id, ct) ?? throw new InvoiceException(Text.T("Finance.Match.ExpenseGone"));
            var others = await Bookings.Where(o => o.ExpenseId == id && o.Id != t.Id).ToListAsync(ct);
            settlement = Add(new Settlement(expense.GrossAmount, -others.Sum(o => o.Amount), expense.Status == ExpenseStatus.Paid), -t.Amount, others, automatic);
            if (settlement.IsPaid && expense.Status == ExpenseStatus.Open)
            {
                expense.Status = ExpenseStatus.Paid;
                expense.PaidDate = others.Append(t).Max(o => o.BookingDate);
            }

            if (string.IsNullOrWhiteSpace(expense.SupplierIban) && !string.IsNullOrWhiteSpace(t.CounterpartyIban))
            {
                expense.SupplierIban = t.CounterpartyIban;
            }

            t.ExpenseId = id;
            t.InvoiceId = null;
        }

        t.State = MatchState.Matched;
        t.MatchedAutomatically = automatic;
        t.MatchScore = score;
        await db.SaveChangesAsync(ct);
        await CommitAsync(transaction, ct);
        await activity.LogAsync(automatic ? Text.T("Finance.Activity.PaymentMatchedAutomatically") : Text.T("Finance.Activity.PaymentMatched"), nameof(BankTransaction), t.Id, $"{Fmt.Money(t.Amount)} {t.CounterpartyName} → {kind} {id}");
        return settlement;
    }

    /// <summary>
    /// Where an item stands with one more booking. Bookings that pay all of an open item are a payment a person took back: they are released and wait for an
    /// assignment again, the new one takes their place.
    /// </summary>
    private static Settlement Add(Settlement before, decimal amount, List<BankTransaction> others, bool automatic)
    {
        var paid = before.IsPaid ? before.Paid : PaidOfOpen(before.Total, before.Paid);
        if (automatic && (before.IsPaid || !PaymentMatcher.Fits(before.Total, paid, amount)))
        {
            throw new InvoiceException(Text.T("Finance.Match.Changed"));
        }

        if (paid != before.Paid)
        {
            others.ForEach(Release);
            others.Clear();
        }

        return new Settlement(before.Total, paid + amount, before.IsPaid || PaymentMatcher.Settles(before.Total, paid, amount));
    }

    /// <summary>Takes an assignment back: the invoice or the expense is open again, unless its other bookings pay all of it.</summary>
    public async Task UnassignAsync(BankTransaction t, CancellationToken ct = default)
    {
        await using var transaction = await BeginAsync(ct);
        if (t.InvoiceId is { } invoiceId)
        {
            var invoice = await LockInvoiceAsync(invoiceId, ct);
            var left = await Bookings.Where(o => o.InvoiceId == invoiceId && o.Id != t.Id).SumAsync(o => o.Amount, ct);
            if (invoice is { Status: InvoiceStatus.Paid } && !PaysAll(invoice.GrossTotal, left))
            {
                invoice.Status = InvoiceStatus.Open;
                invoice.PaidDate = null;
            }
        }

        if (t.ExpenseId is { } expenseId)
        {
            var expense = await LockExpenseAsync(expenseId, ct);
            var left = -await Bookings.Where(o => o.ExpenseId == expenseId && o.Id != t.Id).SumAsync(o => o.Amount, ct);
            if (expense is not null && !PaysAll(expense.GrossAmount, left))
            {
                expense.Status = ExpenseStatus.Open;
                expense.PaidDate = null;
            }
        }

        Release(t);
        await db.SaveChangesAsync(ct);
        await CommitAsync(transaction, ct);
    }

    private static void Release(BankTransaction t)
    {
        t.InvoiceId = null;
        t.ExpenseId = null;
        t.State = MatchState.Open;
        t.MatchedAutomatically = false;
        t.MatchScore = 0;
    }

    // The status follows from the sum of several bookings: whoever works it out holds the row of the invoice or the expense until the status is saved and reads
    // it again once it holds it, so that two assignments at the same moment (a person and the scheduler) see each other.
    private async Task<IDbContextTransaction?> BeginAsync(CancellationToken ct) => db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(ct) : null;

    private static Task CommitAsync(IDbContextTransaction? transaction, CancellationToken ct) => transaction?.CommitAsync(ct) ?? Task.CompletedTask;

    private async Task<Invoice?> LockInvoiceAsync(long id, CancellationToken ct)
    {
        await db.Database.ExecuteSqlAsync($"SELECT 1 FROM \"Invoice\" WHERE \"Id\" = {id} FOR UPDATE", ct);
        return await FreshAsync(await db.Invoice.FirstOrDefaultAsync(i => i.Id == id, ct), ct);
    }

    private async Task<Expense?> LockExpenseAsync(long id, CancellationToken ct)
    {
        await db.Database.ExecuteSqlAsync($"SELECT 1 FROM \"Expense\" WHERE \"Id\" = {id} FOR UPDATE", ct);
        return await FreshAsync(await db.Expense.FirstOrDefaultAsync(e => e.Id == id, ct), ct);
    }

    private async Task<T?> FreshAsync<T>(T? row, CancellationToken ct) where T : class
    {
        if (row is not null)
        {
            await db.Entry(row).ReloadAsync(ct);
        }

        return row;
    }

    public async Task IgnoreAsync(BankTransaction t, string? note, CancellationToken ct = default)
    {
        if (t.State == MatchState.Matched)
        {
            await UnassignAsync(t, ct);
        }

        t.State = MatchState.Ignored;
        t.Note = string.IsNullOrWhiteSpace(note) ? t.Note : note.Trim();
        await db.SaveChangesAsync(ct);
    }

    /// <summary>An expense from a booking that went out (a card payment, a direct debit without a receipt yet), assigned to it.</summary>
    public async Task<Expense> CreateExpenseAsync(BankTransaction t, string category, CancellationToken ct = default)
    {
        var expense = expenses.New();
        expense.ExpenseDate = t.BookingDate;
        expense.Supplier = string.IsNullOrWhiteSpace(t.CounterpartyName) ? Text.T("Finance.Expense.UnknownSupplier") : t.CounterpartyName;
        expense.SupplierIban = t.CounterpartyIban;
        expense.Description = t.Purpose is { Length: > 200 } p ? p[..200] : t.Purpose;
        expense.Category = category;
        var (net, tax, gross) = ExpenseService.Amounts(null, Math.Abs(t.Amount), expense.TaxRate);
        expense.NetAmount = net;
        expense.TaxAmount = tax;
        expense.GrossAmount = gross;
        expense.NeedsReview = true;
        expense.Number = await numbers.NextExpenseNumberAsync(expense.ExpenseDate, ct);
        db.Expense.Add(expense);
        await db.SaveChangesAsync(ct);
        await AssignAsync(t, "expense", expense.Id, automatic: false, 100, ct);
        return expense;
    }
}
