using System.Globalization;
using System.Text.Json;
using MatBill.Configuration;
using MatBill.Data;
using MatBill.Data.Entities;
using MatBill.Domain.Billing;
using MatBill.Localization;
using MatBill.UiKit;
using Microsoft.EntityFrameworkCore;

namespace MatBill.Services;

/// <summary>One page of rows of the contract <c>data.tables</c> (docs/DATA-API.md).</summary>
public sealed record DataPage(IReadOnlyList<string> Columns, IReadOnlyList<object?[]> Rows, IReadOnlyList<object> Gone, string? Next, string? State, long? Total, bool Full);

/// <summary>
/// The tables an evaluation (MatBi) may read, docs/DATA-API.md: customers, products, invoices, their positions, payments and expenses, read only. Amounts leave as texts with a
/// point and are never a floating point number. Left out on purpose: bank details, tax numbers, streets, mail addresses, phone numbers, notes and every free text of a document.
/// All rows are ordered by their id, changes by (moment, id) up to an upper bound that stands in the cursor: nothing is missed and nothing comes twice within a run.
/// </summary>
public sealed class DataTableService(MbDbContext db, ConfigStore config, TimeProvider clock)
{
    public const int MostRows = 1000;

    /// <summary>How far the state stays behind the clock, so that a change whose transaction is still open is not lost (as in the change feed of the app API).</summary>
    private static readonly TimeSpan Overlap = AppLibraryService.FeedOverlap;

    private static readonly Table[] Tables =
    [
        new("customers", "id", null,
            [new("id", "whole", true), new("number", "text", Label: "customerNumber"), new("name", "text", Label: "customer"), new("kind", "text"), new("postalCode", "text"), new("city", "text"), new("country", "text"), new("since", "date")]),
        new("products", "id", null,
            [new("id", "whole", true), new("sku", "text"), new("name", "text", Label: "product"), new("kind", "text"), new("unit", "text"), new("price", "decimal"), new("taxRate", "decimal"), new("active", "yesno")]),
        new("invoices", "id", null,
            [
                new("id", "whole", true), new("customerId", "whole", true), new("number", "text", Label: "invoiceNumber"), new("kind", "text"), new("status", "text"), new("issued", "yesno"), new("open", "yesno"), new("cancelled", "yesno"),
                new("date", "date"), new("dueDate", "date"), new("paidDate", "date"), new("recipient", "text"), new("net", "decimal"), new("tax", "decimal"), new("gross", "decimal"), new("fromSeries", "yesno"),
            ]),
        new("invoiceLines", "id", "invoiceId",
            [
                new("id", "whole", true), new("invoiceId", "whole", true), new("productId", "whole", true), new("position", "whole"), new("name", "text"), new("quantity", "decimal"), new("unit", "text"),
                new("unitPrice", "decimal"), new("taxRate", "decimal"), new("net", "decimal"), new("issued", "yesno"),
            ]),
        new("payments", "id", null, [new("id", "text", true), new("invoiceId", "whole", true), new("date", "date"), new("amount", "decimal"), new("booked", "yesno")]),
        new("expenses", "id", null,
            [
                new("id", "whole", true), new("number", "text", Label: "expenseNumber"), new("date", "date"), new("supplier", "text"), new("category", "text"), new("net", "decimal"), new("tax", "decimal"), new("gross", "decimal"),
                new("paid", "yesno"), new("dueDate", "date"), new("paidDate", "date"), new("toReview", "yesno"),
            ]),
    ];

    /// <param name="Label">The text that names it, when its own name would say too little beside other tables.</param>
    private sealed record Column(string Name, string Type, bool Hidden = false, string? Label = null);

    private sealed record Table(string Name, string Key, string? ReplaceBy, Column[] Columns);

    /// <summary>Where a page goes on: everything up to <see cref="Until"/> that changed after <see cref="Since"/> (null: all rows), behind the row at (<see cref="Moment"/>, <see cref="Id"/>, <see cref="Line"/>).</summary>
    private sealed record Place(DateTime? Since, DateTime Until, DateTime Moment, long Id, long Line, int Part)
    {
        public override string ToString() => string.Join('.', new[] { Since?.Ticks ?? 0, Until.Ticks, Moment.Ticks, Id, Line, Part }.Select(x => x.ToString(CultureInfo.InvariantCulture)));

        public static Place? Read(string text)
        {
            var parts = text.Split('.').Select(x => long.TryParse(x, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value <= DateTime.MaxValue.Ticks ? value : -1).ToArray();
            return parts.Length == 6 && !parts.Contains(-1) && parts[5] <= 1 ? new Place(parts[0] == 0 ? null : At(parts[0]), At(parts[1]), At(parts[2]), parts[3], parts[4], (int)parts[5]) : null;
        }

        private static DateTime At(long ticks) => new(ticks, DateTimeKind.Utc);
    }

    /// <summary>What there is to read, with the names in the language of the request, and what MatBill proposes to do with it.</summary>
    public object Schema(string account)
    {
        var small = config.Current.Company.SmallBusiness;
        object Sum(string id, string table, string column, string? only = null, string format = "money") =>
            new { Id = id, Name = Text.T($"Data.Measure.{id}"), Description = Text.T($"Data.Measure.{id}.Text"), Kind = "sum", Table = table, Column = column, Only = Only(only), Format = format, Currency = "EUR", Decimals = 2 };
        object Count(string id, string table, string? only) =>
            new { Id = id, Name = Text.T($"Data.Measure.{id}"), Description = Text.T($"Data.Measure.{id}.Text"), Kind = "count", Table = table, Only = Only(only), Format = "number", Decimals = 0 };
        static object? Only(string? column) => column is null ? null : new { Column = column, Values = new[] { "true" } };
        static object By(string column, string? step = null) => new { Column = column, Step = step };
        static string Title(string tile) => Text.T($"Data.Tile.{tile}");
        object Year(string title, string measure, string column, string? wanted = null) =>
            new { Kind = "number", Title = Title(title), Measures = new[] { measure }, Period = "thisYear", PeriodColumn = column, Compare = "previousYear", Trend = column, Wanted = wanted };

        return new
        {
            Version = 1,
            App = new { Id = "matbill", Name = "MatBill", Version = AppVersion.Current },
            Account = account,
            Tables = Tables.Select(t => new
            {
                t.Name, Label = Text.T($"Data.Table.{t.Name}"), Description = Text.T($"Data.Table.{t.Name}.Text"), t.Key, t.ReplaceBy,
                Columns = t.Columns.Select(c => new { c.Name, Label = Text.T($"Data.Column.{c.Label ?? c.Name}"), c.Type, c.Hidden }),
            }),
            Relationships = new[]
            {
                new { From = "invoices.customerId", To = "customers.id" }, new { From = "invoiceLines.invoiceId", To = "invoices.id" },
                new { From = "invoiceLines.productId", To = "products.id" }, new { From = "payments.invoiceId", To = "invoices.id" },
            },
            Measures = new[]
            {
                Sum("revenue", "invoices", "net", "issued"), Sum("revenueGross", "invoices", "gross", "issued"), Sum("revenueByProduct", "invoiceLines", "net", "issued"), Sum("open", "invoices", "gross", "open"),
                Count("openCount", "invoices", "open"), Sum("received", "payments", "amount"), Sum("expenses", "expenses", small ? "gross" : "net"),
            },
            Dashboards = new[]
            {
                new
                {
                    Id = "revenue", Name = Text.T("Data.Dashboard.revenue"), Description = Text.T("Data.Dashboard.revenue.Text"), Filters = new[] { "invoices.date", "customers.name", "products.name" },
                    Tiles = new object[]
                    {
                        Year("year", "revenue", "invoices.date", "more"),
                        new { Kind = "number", Title = Title("open"), Measures = new[] { "open" }, Wanted = "less" },
                        Year("received", "received", "payments.date"),
                        Year("expenses", "expenses", "expenses.date", "less"),
                        new { Kind = "bar", Title = Title("months"), Measures = new[] { "revenue" }, Rows = new[] { By("invoices.date", "month") }, Period = "thisYear", PeriodColumn = "invoices.date", Compare = "previousYear" },
                        new { Kind = "bar", Title = Title("customers"), Measures = new[] { "revenue" }, Rows = new[] { By("customers.name") }, Period = "thisYear", PeriodColumn = "invoices.date", Top = 10, Lying = true },
                        new { Kind = "bar", Title = Title("products"), Measures = new[] { "revenueByProduct" }, Rows = new[] { By("products.name") }, Period = "thisYear", PeriodColumn = "invoices.date", Top = 10, Lying = true },
                        new { Kind = "table", Title = Title("table"), Measures = new[] { "revenue", "revenueGross" }, Rows = new[] { By("customers.name") }, Period = "thisYear", PeriodColumn = "invoices.date", Compare = "previousYear" },
                        new { Kind = "table", Title = Title("openItems"), Measures = new[] { "open", "openCount" }, Rows = new[] { By("customers.name"), By("invoices.number"), By("invoices.dueDate") }, Only = new[] { By2("invoices.open", "true") } },
                    },
                },
            },
        };

        static object By2(string column, string value) => new { Column = column, Values = new[] { value } };
    }

    /// <summary>A page of a table; null when there is no such table.</summary>
    /// <param name="since">The state of an earlier run: only what has changed, <see cref="DataPage.Gone"/> names what is not there any more. Without it: every row.</param>
    /// <exception cref="ApiRequestException">The cursor is not one of this service.</exception>
    public async Task<DataPage?> RowsAsync(string name, int? take, string? since, string? cursor, CancellationToken ct = default)
    {
        if (Tables.FirstOrDefault(t => t.Name == name) is not { } table)
        {
            return null;
        }

        var count = Math.Clamp(take ?? MostRows, 1, MostRows);
        var now = clock.GetUtcNow().UtcDateTime;
        if (cursor is not null)
        {
            var place = Place.Read(cursor) ?? throw new ApiRequestException(400, "invalid_cursor", "This cursor is not one this server gave.");
            return await PageAsync(table, place, count, null, [], false, ct);
        }

        // a state this server cannot use (garbage, from the future: the clock or the database went back) means everything again
        DateTime? from = long.TryParse(since, NumberStyles.None, CultureInfo.InvariantCulture, out var ticks) && ticks > 0 && ticks <= now.AddMinutes(5).Ticks ? new DateTime(ticks, DateTimeKind.Utc) : null;
        var horizon = now - Overlap;
        var state = (from is { } f && f > horizon ? f : horizon).Ticks.ToString(CultureInfo.InvariantCulture);
        // the clock of a change may be a step ahead of ours (MbDbContext.Stamp counts on when two fall together)
        var start = new Place(from, now.AddSeconds(1), from ?? DateTime.UnixEpoch, 0, 0, 0);
        return await PageAsync(table, start, count, state, from is null ? [] : await GoneAsync(name, from.Value, start.Until, ct), since is not null && from is null, ct);
    }

    private async Task<DataPage> PageAsync(Table table, Place at, int take, string? state, IReadOnlyList<object> gone, bool full, CancellationToken ct)
    {
        var (rows, next) = table.Name switch
        {
            "customers" => await RecordsAsync(db.Customer, at, take, c => [c.Id, c.Number, c.Name, Labels.Of(c.Kind), c.PostalCode, c.City, c.Country, Day(DateOnly.FromDateTime(Fmt.Local(c.CreateDate)))], ct),
            "products" => await RecordsAsync(db.Product, at, take, p => [p.Id, p.Sku, p.Name, Labels.Of(p.Kind), p.Unit, Amount(p.UnitPrice), Amount(p.TaxRate), p.IsActive], ct),
            "invoices" => await RecordsAsync(db.Invoice, at, take, i =>
            [
                i.Id, i.CustomerId, i.Number, Text.T(i.Kind == InvoiceKind.Cancellation ? "Data.Kind.Cancellation" : "Data.Kind.Invoice"), Labels.Of(i.Status), i.Status != InvoiceStatus.Draft, i.Status == InvoiceStatus.Open,
                i.Status == InvoiceStatus.Cancelled, Day(i.InvoiceDate), Day(i.DueDate), Day(i.PaidDate), i.RecipientName, Amount(i.NetTotal), Amount(i.TaxTotal), Amount(i.GrossTotal), i.RecurringInvoiceId is not null,
            ], ct),
            "invoiceLines" => await LinesAsync(at, take, ct),
            "payments" => await PaymentsAsync(at, take, ct),
            _ => await RecordsAsync(db.Expense, at, take, e =>
                [e.Id, e.Number, Day(e.ExpenseDate), e.Supplier, e.Category, Amount(e.NetAmount), Amount(e.TaxAmount), Amount(e.GrossAmount), e.Status == ExpenseStatus.Paid, Day(e.DueDate), Day(e.PaidDate), e.NeedsReview], ct),
        };
        return new DataPage([.. table.Columns.Select(c => c.Name)], rows, gone, next?.ToString(), state, next is null ? await CountAsync(table.Name, ct) : null, full);
    }

    /// <summary>Records of one kind: all by their id, or what changed by (moment, id).</summary>
    private static async Task<(List<object?[]> Rows, Place? Next)> RecordsAsync<T>(IQueryable<T> source, Place at, int take, Func<T, object?[]> read, CancellationToken ct) where T : AuditedEntity
    {
        var query = source.AsNoTracking();
        var ordered = at.Since is null
            ? query.Where(x => x.Id > at.Id).OrderBy(x => x.Id)
            : query.Where(x => x.UpdateDate <= at.Until && (x.UpdateDate > at.Moment || x.UpdateDate == at.Moment && x.Id > at.Id && at.Id != 0)).OrderBy(x => x.UpdateDate).ThenBy(x => x.Id);
        var found = await ordered.Take(take + 1).ToListAsync(ct);
        var more = found.Count > take;
        var page = more ? found[..take] : found;
        return ([.. page.Select(read)], more ? at with { Moment = page[^1].UpdateDate, Id = page[^1].Id } : null);
    }

    /// <summary>Positions. When one of an invoice changed the invoice was touched too (MbDbContext), so all of its positions come again.</summary>
    private async Task<(List<object?[]> Rows, Place? Next)> LinesAsync(Place at, int take, CancellationToken ct)
    {
        var query = db.InvoiceLine.AsNoTracking().Include(l => l.Invoice).Where(l => l.Invoice!.UpdateState != UpdateState.Deleted);
        var ordered = at.Since is null
            ? query.Where(l => l.Id > at.Line).OrderBy(l => l.Id)
            : query.Where(l => l.Invoice!.UpdateDate <= at.Until && (l.Invoice.UpdateDate > at.Moment || l.Invoice.UpdateDate == at.Moment && at.Id != 0 && (l.InvoiceId > at.Id || l.InvoiceId == at.Id && l.Id > at.Line)))
                .OrderBy(l => l.Invoice!.UpdateDate).ThenBy(l => l.InvoiceId).ThenBy(l => l.Id);
        var found = await ordered.Take(take + 1).ToListAsync(ct);
        var more = found.Count > take;
        var page = more ? found[..take] : found;
        return ([.. page.Select(l => new object?[]
        {
            l.Id, l.InvoiceId, l.ProductId, l.Position, l.Name, Amount(l.Quantity), l.Unit, Amount(l.UnitPrice), Amount(l.TaxRate), Amount(l.Net), l.Invoice!.Status != InvoiceStatus.Draft,
        })], more ? at with { Moment = page[^1].Invoice!.UpdateDate, Id = page[^1].InvoiceId, Line = page[^1].Id } : null);
    }

    /// <summary>
    /// What came in for invoices. Part 0: the bookings of the bank that are assigned to one (b17), also those of a removed account, as MatchingService counts them; date and amount only.
    /// Part 1: invoices somebody marked as paid without any booking (i5), with their whole amount on that day.
    /// </summary>
    private async Task<(List<object?[]> Rows, Place? Next)> PaymentsAsync(Place at, int take, CancellationToken ct)
    {
        var rows = new List<object?[]>();
        if (at.Part == 0)
        {
            var (bookings, next) = await RecordsAsync(Bookings, at, take, t => ["b" + t.Id.ToString(CultureInfo.InvariantCulture), t.InvoiceId, Day(t.BookingDate), Amount(t.Amount), true], ct);
            if (next is not null)
            {
                return (bookings, next);
            }

            rows = bookings;
            at = at with { Moment = at.Since ?? DateTime.UnixEpoch, Id = 0, Part = 1 };
            if (rows.Count == take)
            {
                return (rows, at);
            }
        }

        var (byHand, last) = await RecordsAsync(PaidByHand, at, take - rows.Count, i => ["i" + i.Id.ToString(CultureInfo.InvariantCulture), i.Id, Day(i.PaidDate ?? i.InvoiceDate), Amount(i.GrossTotal), false], ct);
        return ([.. rows, .. byHand], last);
    }

    private IQueryable<BankTransaction> Bookings => db.BankTransaction.IgnoreQueryFilters().Where(t => t.InvoiceId != null);

    private IQueryable<Invoice> PaidByHand => db.Invoice.Where(i => i.Status == InvoiceStatus.Paid && i.Kind == InvoiceKind.Invoice && !db.BankTransaction.IgnoreQueryFilters().Any(t => t.InvoiceId == i.Id));

    /// <summary>What may have to go: a value too many is harmless, its rows come again on the pages.</summary>
    private async Task<IReadOnlyList<object>> GoneAsync(string table, DateTime since, DateTime until, CancellationToken ct)
    {
        async Task<IReadOnlyList<object>> DeletedAsync<T>(IQueryable<T> source) where T : AuditedEntity, ISoftDeletable
            => [.. (await source.IgnoreQueryFilters().Where(x => x.UpdateState == UpdateState.Deleted && x.UpdateDate > since && x.UpdateDate <= until).Select(x => x.Id).ToListAsync(ct)).Cast<object>()];

        switch (table)
        {
            case "customers":
                return await DeletedAsync(db.Customer);
            case "products":
                return await DeletedAsync(db.Product);
            case "invoices":
                return await DeletedAsync(db.Invoice);
            case "expenses":
                return await DeletedAsync(db.Expense);
            case "invoiceLines":
                // every changed invoice: one that lost its last position has no row to say so
                return [.. (await ChangedInvoicesAsync()).Cast<object>()];
            default:
                var bookings = await db.BankTransaction.IgnoreQueryFilters().Where(t => t.UpdateDate > since && t.UpdateDate <= until).Select(t => new { t.Id, t.InvoiceId }).ToListAsync(ct);
                return
                [
                    .. bookings.Where(t => t.InvoiceId is null).Select(t => FormattableString.Invariant($"b{t.Id}")),
                    .. (await ChangedInvoicesAsync()).Concat(bookings.Where(t => t.InvoiceId is not null).Select(t => t.InvoiceId!.Value)).Distinct().Select(id => FormattableString.Invariant($"i{id}")),
                ];
        }

        Task<List<long>> ChangedInvoicesAsync() => db.Invoice.IgnoreQueryFilters().Where(i => i.UpdateDate > since && i.UpdateDate <= until).Select(i => i.Id).ToListAsync(ct);
    }

    private async Task<long> CountAsync(string table, CancellationToken ct) => table switch
    {
        "customers" => await db.Customer.LongCountAsync(ct),
        "products" => await db.Product.LongCountAsync(ct),
        "invoices" => await db.Invoice.LongCountAsync(ct),
        "invoiceLines" => await db.InvoiceLine.LongCountAsync(l => l.Invoice!.UpdateState != UpdateState.Deleted, ct),
        "payments" => await Bookings.LongCountAsync(ct) + await PaidByHand.LongCountAsync(ct),
        _ => await db.Expense.LongCountAsync(ct),
    };

    private static string Amount(decimal value) => value.ToString("0.00##", CultureInfo.InvariantCulture);

    private static string? Day(DateOnly? day) => day?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
