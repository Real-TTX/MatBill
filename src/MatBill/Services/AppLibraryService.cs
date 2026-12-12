using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using MatBill.Configuration;
using MatBill.Data;
using MatBill.Data.Entities;
using MatBill.Localization;
using MatBill.Storage;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace MatBill.Services;

/// <summary>
/// MatBill as the library of an app (ThixBill): the logic of <c>/api/app/v1</c> (docs/APP-API.md), testable without HTTP. Records are known by their
/// <see cref="IAppRecord.AppId"/>, their revision is the ticks of <see cref="AuditedEntity.UpdateDate"/>: a PUT that started from another revision is
/// refused with the record as it is now. Everything goes through the services the pages use (InvoiceService, QuoteService, RecurringService,
/// ExpenseService, NumberService), so numbers, issuing, cancelling and payments follow exactly the rules of the interface.
/// Messages of <see cref="ApiRequestException"/> are English (like /api/v1); problems of the input come from the services in the language of the request.
/// </summary>
public sealed class AppLibraryService(MbDbContext db, ConfigStore config, InvoiceService invoices, QuoteService quotes, RecurringService recurring,
    ExpenseService expenses, MatchingService matching, NumberService numbers, BrandingService branding, FileStoreService files, ActivityLogger activity,
    TimeProvider clock)
{
    /// <summary>At most this many records per answer of the change feed (records changed at the same moment as the last one come along).</summary>
    public const int FeedLimit = 2000;

    /// <summary>
    /// The cursor of the change feed stays this far behind the clock: a save that took its time stamp before and committed after an answer is still found
    /// by the next one. What changed within this time comes again (with the same revision), which an app takes as no change.
    /// </summary>
    public static readonly TimeSpan FeedOverlap = TimeSpan.FromSeconds(30);

    /// <summary>The name of a change that was made by nobody of MatBill (the API, the scheduler).</summary>
    private const string Nobody = "MatBill";

    public DateOnly Today => Fmt.Today(clock);

    public static long RevisionOf(AuditedEntity record) => record.UpdateDate.Ticks;

    // ------------------------------------------------------------------------------------------------ info, company

    public AppInfo Info(ApiClient client)
        => new("MatBill", UiKit.AppVersion.Current, client.Name, config.Current.Company.SmallBusiness);

    public async Task<AppCompany> CompanyAsync(CancellationToken ct = default)
    {
        var c = config.Current.Company;
        var i = config.Current.Invoicing;
        var logo = await LogoAsync(ct);
        var file = Path.Combine(config.DataDir, "config", "app.json");
        var changed = File.Exists(file) ? File.GetLastWriteTimeUtc(file) : DateTime.MinValue;
        return new AppCompany
        {
            Name = c.Name,
            NameLine2 = c.NameLine2 ?? "",
            Manager = c.Manager ?? "",
            Street = c.Street ?? "",
            PostalCode = c.PostalCode ?? "",
            City = c.City ?? "",
            Country = c.Country,
            Email = c.Email ?? "",
            Phone = c.Phone ?? "",
            Website = c.Website ?? "",
            TaxNumber = c.TaxNumber ?? "",
            VatId = c.VatId ?? "",
            Register = c.Register ?? "",
            BankName = c.BankName ?? "",
            Iban = c.Iban ?? "",
            Bic = c.Bic ?? "",
            AccountHolder = c.AccountHolder ?? "",
            SmallBusiness = c.SmallBusiness,
            SmallBusinessNote = i.SmallBusinessNote,
            DefaultTaxRate = i.DefaultTaxRate,
            AccentColor = c.AccentColor,
            LogoFile = logo is null ? "" : "Logo" + logo.Value.Extension,
            LogoPosition = c.Layout switch { DocumentLayouts.Centered => AppLogoPosition.Center, DocumentLayouts.Right => AppLogoPosition.Right, _ => AppLogoPosition.Left },
            LogoSize = c.LogoSize switch { DocumentLogoSizes.Small => AppLogoSize.Small, DocumentLogoSizes.Large => AppLogoSize.Large, _ => AppLogoSize.Medium },
            Design = c.Design switch { DocumentDesigns.Lines => AppDocumentDesign.Lines, DocumentDesigns.Accent => AppDocumentDesign.Accent, _ => AppDocumentDesign.Classic },
            Signature = c.Signature ?? "",
            ZugferdPdf = i.ZugferdPdf,
            InvoiceNumberPattern = i.InvoiceNumberPattern,
            QuoteNumberPattern = i.QuoteNumberPattern,
            CustomerNumberPattern = i.CustomerNumberPattern,
            PaymentTermDays = i.PaymentTermDays,
            InvoiceIntroText = i.IntroText,
            InvoiceTerms = i.PaymentTerms,
            InvoiceClosingText = i.ClosingText,
            QuoteValidityDays = i.QuoteValidityDays,
            QuoteIntroText = i.QuoteIntroText,
            QuoteTerms = i.QuoteTerms,
            // MatBill closes quotes with the closing text of the invoices
            QuoteClosingText = i.ClosingText,
            ExpenseCategories = [.. i.ExpenseCategories],
            Revision = changed.Ticks,
            UpdatedAt = changed == DateTime.MinValue ? default : new DateTimeOffset(changed, TimeSpan.Zero),
            UpdatedBy = Nobody,
        };
    }

    /// <summary>The logo of the company with its type and the extension of its file name; null when there is none.</summary>
    public async Task<(byte[] Bytes, string ContentType, string Extension)?> LogoAsync(CancellationToken ct = default)
    {
        if (await branding.GetLogoAsync(ct) is not { } logo)
        {
            return null;
        }

        var type = logo.IsSvg ? "image/svg+xml" : BrandingService.Sniff(logo.Bytes) ?? "application/octet-stream";
        var extension = type switch { "image/svg+xml" => ".svg", "image/png" => ".png", "image/jpeg" => ".jpg", _ => "" };
        return (logo.Bytes, type, extension);
    }

    // ------------------------------------------------------------------------------------------------ the change feed

    /// <summary>
    /// What changed after <paramref name="since"/> (the cursor of the last answer): records changed or made, and the ids of records deleted (soft deletes,
    /// and test invoices deleted for good through <see cref="DeletedDocument"/>). Without a cursor, or with one the server does not know (not a number, in
    /// the future), the whole library (<see cref="AppChanges.Full"/>, no deletions). At most <see cref="FeedLimit"/> records, then
    /// <see cref="AppChanges.HasMore"/> and the cursor of the last one.
    /// </summary>
    public async Task<AppChanges> ChangesAsync(string? since, CancellationToken ct = default)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        DateTime? from = null;
        if (long.TryParse(since, NumberStyles.None, CultureInfo.InvariantCulture, out var ticks) && ticks > 0 && ticks <= now.AddMinutes(5).Ticks)
        {
            from = new DateTime(ticks, DateTimeKind.Utc);
        }

        var take = FeedLimit + 1;
        var customers = await Changed(db.Customer, from).Take(take).ToListAsync(ct);
        var products = await Changed(db.Product, from).Take(take).ToListAsync(ct);
        var invoiceRows = await Changed(db.Invoice.Include(i => i.Lines), from).Take(take).ToListAsync(ct);
        var quoteRows = await Changed(db.Quote.Include(q => q.Lines), from).Take(take).ToListAsync(ct);
        var series = await Changed(db.RecurringInvoice.Include(s => s.Lines), from).Take(take).ToListAsync(ct);
        var expenseRows = await Changed(db.Expense.Include(e => e.ReceiptFile), from).Take(take).ToListAsync(ct);
        var gone = from is { } after
            ? await db.DeletedDocument.AsNoTracking().Where(d => d.AppId != null && d.CreateDate > after).OrderBy(d => d.CreateDate).ThenBy(d => d.Id).Take(take).ToListAsync(ct)
            : [];

        // One time line over all tables: the first FeedLimit changes, and every change at the moment of the last one (so that a cursor never splits a moment).
        var moments = customers.Select(x => x.UpdateDate).Concat(products.Select(x => x.UpdateDate)).Concat(invoiceRows.Select(x => x.UpdateDate))
            .Concat(quoteRows.Select(x => x.UpdateDate)).Concat(series.Select(x => x.UpdateDate)).Concat(expenseRows.Select(x => x.UpdateDate))
            .Concat(gone.Select(x => x.CreateDate)).Order().ToList();
        var hasMore = moments.Count > FeedLimit;
        string cursor;
        if (hasMore)
        {
            var last = moments[FeedLimit - 1];
            customers = await UpToAsync(customers, db.Customer, from, last, take, ct);
            products = await UpToAsync(products, db.Product, from, last, take, ct);
            invoiceRows = await UpToAsync(invoiceRows, db.Invoice.Include(i => i.Lines), from, last, take, ct);
            quoteRows = await UpToAsync(quoteRows, db.Quote.Include(q => q.Lines), from, last, take, ct);
            series = await UpToAsync(series, db.RecurringInvoice.Include(s => s.Lines), from, last, take, ct);
            expenseRows = await UpToAsync(expenseRows, db.Expense.Include(e => e.ReceiptFile), from, last, take, ct);
            gone = gone.Count == take && gone[^1].CreateDate == last
                ? [.. gone.Where(d => d.CreateDate < last), .. await db.DeletedDocument.AsNoTracking().Where(d => d.AppId != null && d.CreateDate == last).ToListAsync(ct)]
                : [.. gone.Where(d => d.CreateDate <= last)];
            cursor = last.Ticks.ToString(CultureInfo.InvariantCulture);
        }
        else
        {
            var horizon = now - FeedOverlap;
            cursor = (from is { } f && f > horizon ? f : horizon).Ticks.ToString(CultureInfo.InvariantCulture);
        }

        var deleted = new List<AppDeleted>();
        void Split<T>(List<T> rows, AppRecordKind kind) where T : AuditedEntity, ISoftDeletable, IAppRecord
        {
            deleted.AddRange(rows.Where(r => r.UpdateState == UpdateState.Deleted).Select(r => new AppDeleted(kind, r.AppId)));
            rows.RemoveAll(r => r.UpdateState == UpdateState.Deleted);
        }

        Split(customers, AppRecordKind.Customer);
        Split(products, AppRecordKind.Product);
        Split(invoiceRows, AppRecordKind.Document);
        Split(quoteRows, AppRecordKind.Document);
        Split(series, AppRecordKind.Recurring);
        Split(expenseRows, AppRecordKind.Expense);
        deleted.AddRange(gone.Select(d => new AppDeleted(AppRecordKind.Document, d.AppId!.Value)));

        var refs = await RefsAsync(invoiceRows, quoteRows, series, [.. customers, .. products, .. expenseRows], ct);
        return new AppChanges
        {
            Cursor = cursor,
            Full = from is null,
            HasMore = hasMore,
            Customers = [.. customers.Select(c => ToApp(c, refs))],
            Products = [.. products.Select(p => ToApp(p, refs))],
            Documents = [.. invoiceRows.Select(i => (i.UpdateDate, ToApp(i, refs))).Concat(quoteRows.Select(q => (q.UpdateDate, ToApp(q, refs)))).OrderBy(d => d.UpdateDate).Select(d => d.Item2)],
            Recurring = [.. series.Select(s => ToApp(s, refs))],
            Expenses = [.. expenseRows.Select(e => ToApp(e, refs))],
            Deleted = deleted,
        };
    }

    /// <summary>The rows of a table changed after <paramref name="from"/> (deleted ones too), oldest first; without it every row that is not deleted.</summary>
    private static IQueryable<T> Changed<T>(IQueryable<T> rows, DateTime? from) where T : AuditedEntity, ISoftDeletable
        => (from is { } after ? rows.IgnoreQueryFilters().Where(x => x.UpdateDate > after) : rows).AsNoTracking().OrderBy(x => x.UpdateDate).ThenBy(x => x.Id);

    /// <summary>The rows up to the moment <paramref name="last"/>; when the table had more, also the rows of that very moment that did not fit.</summary>
    private static async Task<List<T>> UpToAsync<T>(List<T> rows, IQueryable<T> table, DateTime? from, DateTime last, int take, CancellationToken ct)
        where T : AuditedEntity, ISoftDeletable
    {
        if (rows.Count < take || rows[^1].UpdateDate != last)
        {
            return [.. rows.Where(r => r.UpdateDate <= last)];
        }

        var atLast = await Changed(table, from).Where(x => x.UpdateDate == last).ToListAsync(ct);
        return [.. rows.Where(r => r.UpdateDate < last), .. atLast];
    }

    // ------------------------------------------------------------------------------------------------ customers

    public async Task<AppCustomer> PutCustomerAsync(Guid id, AppCustomer input, CancellationToken ct = default)
    {
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(input.Name))
        {
            problems.Add("name: a customer needs a name.");
        }

        if (!string.IsNullOrWhiteSpace(input.Email) && !new EmailAddressAttribute().IsValid(input.Email.Trim()))
        {
            problems.Add("email: not an e-mail address.");
        }

        if (input.PaymentTermDays is < 0 or > 365)
        {
            problems.Add("paymentTermDays: 0 to 365 days.");
        }

        Invalid(problems);
        return await SaveAsync(id, input.Revision, db.Customer, nameof(Customer), async (customer, created) =>
        {
            if (customer is null)
            {
                customer = new Customer { AppId = id, Number = await numbers.NextCustomerNumberAsync(Today, ct) };
                db.Customer.Add(customer);
            }

            customer.Kind = input.Kind;
            customer.Name = input.Name.Trim();
            customer.ContactName = Clean(input.ContactName);
            customer.Email = Clean(input.Email);
            customer.Phone = Clean(input.Phone);
            customer.Street = Clean(input.Street);
            customer.PostalCode = Clean(input.PostalCode);
            customer.City = Clean(input.City);
            customer.Country = Clean(input.Country) ?? "Deutschland";
            customer.VatId = Clean(input.VatId);
            customer.BuyerReference = Clean(input.BuyerReference);
            customer.PaymentTermDays = input.PaymentTermDays;
            customer.Note = InvoiceService.CleanText(input.Note);
            return (customer, async () => await activity.LogAsync(Text.T(created ? "Customers.Log.Created" : "Customers.Log.Changed"), nameof(Customer), customer.Id, customer.Name));
        }, CustomerAsync, ct);
    }

    /// <summary>Deletes a customer (softly; its documents keep their copy of the address) unless a draft or a running series uses it.</summary>
    public async Task DeleteCustomerAsync(Guid id, CancellationToken ct = default)
    {
        var customer = await db.Customer.FirstOrDefaultAsync(c => c.AppId == id, ct) ?? throw NotFound("customer");
        if (await db.Invoice.AnyAsync(i => i.CustomerId == customer.Id && i.Status == InvoiceStatus.Draft, ct)
            || await db.Quote.AnyAsync(q => q.CustomerId == customer.Id && q.Status == QuoteStatus.Draft, ct)
            || await db.RecurringInvoice.AnyAsync(s => s.CustomerId == customer.Id && s.Status != RecurringStatus.Ended, ct))
        {
            throw new ApiRequestException(409, "in_use", "A draft or a series that is not ended uses this customer.");
        }

        db.Customer.Remove(customer);
        await db.SaveChangesAsync(ct);
        await activity.LogAsync(Text.T("Customers.Log.Deleted"), nameof(Customer), customer.Id, customer.Name);
    }

    private async Task<AppCustomer> CustomerAsync(Guid id, CancellationToken ct)
    {
        var customer = await db.Customer.AsNoTracking().FirstAsync(c => c.AppId == id, ct);
        return ToApp(customer, await RefsAsync([], [], [], [customer], ct));
    }

    // ------------------------------------------------------------------------------------------------ products

    public async Task<AppProduct> PutProductAsync(Guid id, AppProduct input, CancellationToken ct = default)
    {
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(input.Name))
        {
            problems.Add("name: a product needs a name.");
        }

        if (input.UnitPrice is < -99_999_999 or > 99_999_999)
        {
            problems.Add("unitPrice: out of range.");
        }

        if (input.TaxRate is < 0 or > 100)
        {
            problems.Add("taxRate: 0 to 100 percent.");
        }

        Invalid(problems);
        return await SaveAsync(id, input.Revision, db.Product, nameof(Product), (product, created) =>
        {
            if (product is null)
            {
                product = new Product { AppId = id };
                db.Product.Add(product);
            }

            product.Kind = input.Kind;
            product.Name = input.Name.Trim();
            product.Description = InvoiceService.CleanText(input.Description);
            product.Unit = Clean(input.Unit);
            product.UnitPrice = Math.Round(input.UnitPrice, 4, MidpointRounding.AwayFromZero);
            product.TaxRate = input.TaxRate;
            product.Sku = Clean(input.Number);
            product.IsActive = input.IsActive;
            return Task.FromResult<(Product, Func<Task>)>((product, async () =>
                await activity.LogAsync(Text.T(created ? "Products.Log.Created" : "Products.Log.Changed"), nameof(Product), product.Id, product.Name)));
        }, ProductAsync, ct);
    }

    public async Task DeleteProductAsync(Guid id, CancellationToken ct = default)
    {
        var product = await db.Product.FirstOrDefaultAsync(p => p.AppId == id, ct) ?? throw NotFound("product");
        db.Product.Remove(product);
        await db.SaveChangesAsync(ct);
        await activity.LogAsync(Text.T("Products.Log.Deleted"), nameof(Product), product.Id, product.Name);
    }

    private async Task<AppProduct> ProductAsync(Guid id, CancellationToken ct)
    {
        var product = await db.Product.AsNoTracking().FirstAsync(p => p.AppId == id, ct);
        return ToApp(product, await RefsAsync([], [], [], [product], ct));
    }

    // ------------------------------------------------------------------------------------------------ documents: invoices and quotes

    /// <summary>Creates or changes a draft invoice or quote, the way the editor saves it (a typed recipient becomes a customer).</summary>
    public async Task<AppDocument> PutDocumentAsync(Guid id, AppDocument input, CancellationToken ct = default)
    {
        if (input.Type == AppDocumentType.Cancellation)
        {
            throw new ApiRequestException(422, "invalid_request", "A cancellation invoice is made by cancelling an invoice (POST /documents/{id}/cancel).");
        }

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(nameof(Invoice), id, ct);
        await LockAsync(nameof(Quote), id, ct);
        var invoice = await db.Invoice.IgnoreQueryFilters().Include(i => i.Lines.OrderBy(l => l.Position)).Include(i => i.Customer).FirstOrDefaultAsync(i => i.AppId == id, ct);
        var quote = invoice is null ? await db.Quote.IgnoreQueryFilters().Include(q => q.Lines.OrderBy(l => l.Position)).Include(q => q.Customer).FirstOrDefaultAsync(q => q.AppId == id, ct) : null;
        AuditedEntity? existing = (AuditedEntity?)invoice ?? quote;
        if (existing is ISoftDeletable { UpdateState: UpdateState.Deleted })
        {
            throw Deleted();
        }

        if (existing is not null)
        {
            if ((invoice is not null) != (input.Type == AppDocumentType.Invoice))
            {
                throw new ApiRequestException(422, "type_mismatch", $"The document is {(invoice is not null ? "an invoice" : "a quote")}: its type cannot change.");
            }

            if (input.Revision != RevisionOf(existing))
            {
                throw Conflict(await DocumentAsync(id, ct));
            }

            if (invoice is { IsDraft: false } || quote is { IsDraft: false })
            {
                throw new ApiRequestException(409, "not_draft", "The document is issued: it never changes again.");
            }
        }

        var form = await InputOfAsync(input, ct);
        var created = existing is null;
        List<FieldProblem> problems;
        if (input.Type == AppDocumentType.Invoice)
        {
            invoice ??= invoices.NewDraft();
            invoice.AppId = id;
            problems = invoices.Apply(invoice, form);
            invoice.BuyerReference = Clean(input.BuyerReference);
            await invoices.LinkCustomerAsync(invoice, ct);
            Invalid(problems);
            if (created)
            {
                db.Invoice.Add(invoice);
            }
        }
        else
        {
            quote ??= quotes.NewDraft();
            quote.AppId = id;
            // the editor's field of days is the validity of a quote
            form.PaymentTermDays = input.ValidUntil is { } until ? until.DayNumber - (form.InvoiceDate ?? Today).DayNumber : null;
            problems = quotes.Apply(quote, form);
            await quotes.LinkCustomerAsync(quote, ct);
            Invalid(problems);
            if (created)
            {
                db.Quote.Add(quote);
            }
        }

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (IsAppIdTaken(ex))
        {
            await transaction.RollbackAsync(ct);
            db.ChangeTracker.Clear();
            throw Conflict(await DocumentAsync(id, ct));
        }

        await transaction.CommitAsync(ct);
        if (invoice is not null)
        {
            await activity.LogAsync(Text.T("App.Activity.InvoiceDraftSaved"), nameof(Invoice), invoice.Id, $"{invoice.RecipientName} · {Fmt.Money(invoice.GrossTotal)}");
        }
        else
        {
            await activity.LogAsync(Text.T("App.Activity.QuoteDraftSaved"), nameof(Quote), quote!.Id, $"{quote.RecipientName} · {Fmt.Money(quote.GrossTotal)}");
        }

        return await DocumentAsync(id, ct);
    }

    public async Task DeleteDocumentAsync(Guid id, CancellationToken ct = default)
    {
        var (invoice, quote) = await FindDocumentAsync(id, ct);
        try
        {
            if (invoice is not null)
            {
                await invoices.DeleteDraftAsync(invoice, ct);
                await activity.LogAsync(Text.T("App.Activity.DraftDeleted"), nameof(Invoice), invoice.Id, invoice.RecipientName);
            }
            else
            {
                await quotes.DeleteDraftAsync(quote!, ct);
                await activity.LogAsync(Text.T("App.Activity.DraftDeleted"), nameof(Quote), quote!.Id, quote.RecipientName);
            }
        }
        catch (InvoiceException)
        {
            throw new ApiRequestException(409, "not_draft", "The document is issued: it is cancelled (an invoice), never deleted.");
        }
    }

    /// <summary>Issues a draft: number, date, the stored PDF (a ZUGFeRD PDF as set in MatBill).</summary>
    public async Task<AppDocument> IssueAsync(Guid id, CancellationToken ct = default)
    {
        var (invoice, quote) = await FindDocumentAsync(id, ct);
        if (invoice is { IsDraft: false } || quote is { IsDraft: false })
        {
            throw new ApiRequestException(409, "not_draft", "The document is issued already.");
        }

        if (invoice is not null && InvoiceService.CheckIssuable(invoice) is { Count: > 0 } problems)
        {
            throw new ApiRequestException(422, "not_issuable", "The draft cannot be issued yet.", [.. problems.Select(p => p.Message).Distinct()]);
        }

        try
        {
            if (invoice is not null)
            {
                await invoices.IssueAsync(invoice, ct);
            }
            else
            {
                await quotes.IssueAsync(quote!, ct);
            }
        }
        catch (InvoiceException ex)
        {
            throw new ApiRequestException(422, "not_issuable", "The draft cannot be issued yet.", [ex.Message]);
        }

        return await DocumentAsync(id, ct);
    }

    /// <summary>Cancels an issued invoice: a cancellation invoice with its own number, the invoice is cancelled.</summary>
    public async Task<AppCancelled> CancelAsync(Guid id, string? reason, CancellationToken ct = default)
    {
        var invoice = await InvoiceAsync(id, ct);
        if (invoice.Kind != InvoiceKind.Invoice || invoice.Status is not (InvoiceStatus.Open or InvoiceStatus.Paid))
        {
            throw new ApiRequestException(409, "not_cancellable", "Only an issued invoice (open or paid) is cancelled; a cancellation invoice never.");
        }

        var cancellation = await invoices.CancelAsync(invoice, reason, ct);
        return new AppCancelled(await DocumentAsync(id, ct), await DocumentAsync(cancellation.AppId, ct));
    }

    /// <summary>A payment: MatBill knows no part payments, so it must cover what is open; it marks the invoice paid on its date.</summary>
    public async Task<AppDocument> AddPaymentAsync(Guid id, AppPayment payment, CancellationToken ct = default)
    {
        var invoice = await InvoiceAsync(id, ct);
        if (invoice.Kind != InvoiceKind.Invoice || invoice.Status != InvoiceStatus.Open)
        {
            throw new ApiRequestException(409, "not_open", "Only an open invoice takes a payment.");
        }

        if (payment.Amount < invoice.GrossTotal)
        {
            throw new ApiRequestException(422, "partial_not_supported",
                $"MatBill knows no part payments: the payment must cover the open amount of {invoice.GrossTotal.ToString("0.00", CultureInfo.InvariantCulture)}.");
        }

        await invoices.MarkPaidAsync(invoice, payment.Date == default ? Today : payment.Date, ct);
        return await DocumentAsync(id, ct);
    }

    /// <summary>Takes the payment back: the invoice is open again.</summary>
    public async Task<AppDocument> RemovePaymentAsync(Guid id, Guid paymentId, CancellationToken ct = default)
    {
        var invoice = await InvoiceAsync(id, ct);
        if (invoice.Status != InvoiceStatus.Paid || invoice.Kind != InvoiceKind.Invoice || paymentId != PaymentIdOf(invoice.AppId))
        {
            throw NotFound("payment");
        }

        await invoices.ReopenAsync(invoice, ct);
        return await DocumentAsync(id, ct);
    }

    /// <summary>The answer to a quote: accepted, declined, or open again.</summary>
    public async Task<AppDocument> SetStatusAsync(Guid id, AppDocumentStatus? status, CancellationToken ct = default)
    {
        var (_, quote) = await FindDocumentAsync(id, ct);
        if (quote is null)
        {
            throw new ApiRequestException(409, "not_a_quote", "Only a quote takes an answer; an invoice is paid or cancelled.");
        }

        if (status is not (AppDocumentStatus.Accepted or AppDocumentStatus.Declined or AppDocumentStatus.Open))
        {
            throw new ApiRequestException(422, "invalid_request", "The status of a quote is Accepted, Declined or Open.");
        }

        try
        {
            if (status == AppDocumentStatus.Open)
            {
                if (quote.Status != QuoteStatus.Open)
                {
                    await quotes.ReopenAsync(quote, ct);
                }
            }
            else
            {
                await quotes.AnswerAsync(quote, status == AppDocumentStatus.Accepted, ct);
            }
        }
        catch (InvoiceException)
        {
            throw new ApiRequestException(409, "not_answerable", "Only an issued quote that was not invoiced takes an answer.");
        }

        return await DocumentAsync(id, ct);
    }

    /// <summary>A draft invoice made from an issued quote (once; the quote becomes Invoiced).</summary>
    public async Task<AppDocument> ToInvoiceAsync(Guid id, CancellationToken ct = default)
    {
        var (_, quote) = await FindDocumentAsync(id, ct);
        if (quote is null)
        {
            throw new ApiRequestException(409, "not_a_quote", "Only a quote becomes an invoice.");
        }

        if (quote.IsDraft)
        {
            throw new ApiRequestException(409, "not_issued", "Issue the quote first.");
        }

        if (quote.InvoiceId is { } made && await db.Invoice.AnyAsync(i => i.Id == made, ct))
        {
            throw new ApiRequestException(409, "already_invoiced", "An invoice was made from this quote already.");
        }

        var invoice = await quotes.ToInvoiceAsync(quote, ct);
        return await DocumentAsync(invoice.AppId, ct);
    }

    /// <summary>Notes that an issued document was sent.</summary>
    public async Task<AppDocument> MarkSentAsync(Guid id, CancellationToken ct = default)
    {
        var (invoice, quote) = await FindDocumentAsync(id, ct);
        try
        {
            if (invoice is not null)
            {
                await invoices.MarkSentAsync(invoice, ct);
            }
            else
            {
                await quotes.MarkSentAsync(quote!, ct);
            }
        }
        catch (InvoiceException)
        {
            throw new ApiRequestException(409, "not_issued", "A draft is not sent: issue it first.");
        }

        return await DocumentAsync(id, ct);
    }

    /// <summary>Whether MatBill can send mail now, and which way (<see cref="MailService.Way"/>).</summary>
    public static AppMailStatus MailStatus(MailService mail) => new(mail.Way != MailWay.None, mail.Way.ToString().ToLowerInvariant());

    /// <summary>
    /// Sends an issued invoice or quote with its stored PDF through MatBill (MatDesign docs/CLOUD.md section 3: ThixBill sends through the server of its library), with the
    /// same service as the send page: the attempt is in the invoice's history and the activity log, the document counts as sent. Empty subject or text take the
    /// texts of the settings; an empty address takes the address of the document.
    /// </summary>
    public async Task<AppDocument> SendMailAsync(Guid id, AppMailInput input, MailService mail, CancellationToken ct = default)
    {
        var (invoice, quote) = await FindDocumentAsync(id, ct);
        if (invoice?.IsDraft == true || quote?.IsDraft == true)
        {
            throw new ApiRequestException(409, "not_issued", "A draft is not sent: issue it first.");
        }

        if (mail.Way == MailWay.None)
        {
            throw new ApiRequestException(503, "mail_unavailable", "MatBill sends no mail: neither a mail server nor MatCloud is set up.");
        }

        var standard = invoice is not null ? mail.DefaultMail(invoice) : mail.DefaultMail(quote!);
        var message = new InvoiceMail(
            string.IsNullOrWhiteSpace(input.To) ? standard.To : input.To.Trim(),
            string.IsNullOrWhiteSpace(input.Cc) ? null : input.Cc.Trim(),
            string.IsNullOrWhiteSpace(input.Subject) ? standard.Subject : input.Subject.Trim(),
            string.IsNullOrWhiteSpace(input.Text) ? standard.Body : input.Text);
        if (string.IsNullOrWhiteSpace(message.To))
        {
            throw new ApiRequestException(422, "no_address", "The document has no mail address: send one in to.");
        }

        var error = invoice is not null
            ? await mail.SendAsync(invoice, message, automatic: false, ct)
            : await mail.SendAsync(quote!, message, await quotes.PdfAsync(quote!, ct), ct);
        if (error is not null)
        {
            throw new ApiRequestException(502, "send_failed", error);
        }

        return await DocumentAsync(id, ct);
    }

    /// <summary>The stored PDF of an issued document (it never changes), a fresh one with the stamp ENTWURF of a draft.</summary>
    public async Task<(byte[] Bytes, string Name)> PdfAsync(Guid id, CancellationToken ct = default)
    {
        var (invoice, quote) = await FindDocumentAsync(id, ct);
        return invoice is not null
            ? (await invoices.PdfAsync(invoice, ct), InvoiceService.PdfName(invoice))
            : (await quotes.PdfAsync(quote!, ct), QuoteService.PdfName(quote!));
    }

    public async Task<AppDocument> DocumentAsync(Guid id, CancellationToken ct = default)
    {
        var invoice = await db.Invoice.AsNoTracking().Include(i => i.Lines).FirstOrDefaultAsync(i => i.AppId == id, ct);
        if (invoice is not null)
        {
            return ToApp(invoice, await RefsAsync([invoice], [], [], [], ct));
        }

        var quote = await db.Quote.AsNoTracking().Include(q => q.Lines).FirstOrDefaultAsync(q => q.AppId == id, ct) ?? throw NotFound("document");
        return ToApp(quote, await RefsAsync([], [quote], [], [], ct));
    }

    /// <summary>The invoice or the quote of an id, tracked with positions, customer and stored PDF.</summary>
    private async Task<(Invoice? Invoice, Quote? Quote)> FindDocumentAsync(Guid id, CancellationToken ct)
    {
        var invoiceId = await db.Invoice.Where(i => i.AppId == id).Select(i => (long?)i.Id).FirstOrDefaultAsync(ct);
        if (invoiceId is { } found)
        {
            return (await invoices.FindAsync(found, ct), null);
        }

        var quoteId = await db.Quote.Where(q => q.AppId == id).Select(q => (long?)q.Id).FirstOrDefaultAsync(ct) ?? throw NotFound("document");
        return (null, await quotes.FindAsync(quoteId, ct));
    }

    private async Task<Invoice> InvoiceAsync(Guid id, CancellationToken ct)
    {
        var (invoice, _) = await FindDocumentAsync(id, ct);
        return invoice ?? throw new ApiRequestException(409, "not_an_invoice", "This is a quote, not an invoice.");
    }

    /// <summary>The id of the one payment of a paid invoice: made from the invoice's id, so it is the same in every answer.</summary>
    public static Guid PaymentIdOf(Guid documentId)
        => new(SHA256.HashData(Encoding.UTF8.GetBytes("matbill-payment:" + documentId.ToString("D")))[..16]);

    /// <summary>What the editor would post for this document: amounts written the German way (the editor's input is read with Amount).</summary>
    private async Task<DocumentInput> InputOfAsync(AppDocument input, CancellationToken ct)
    {
        long? customerId = null;
        if (input.CustomerId is { } customerAppId)
        {
            customerId = await db.Customer.Where(c => c.AppId == customerAppId).Select(c => (long?)c.Id).FirstOrDefaultAsync(ct)
                ?? throw new ApiRequestException(422, "unknown_customer", "There is no customer with this customerId.");
        }

        var r = input.Recipient ?? new AppRecipient();
        return new DocumentInput
        {
            CustomerId = customerId,
            RecipientName = r.Name,
            RecipientContact = r.Contact,
            RecipientStreet = r.Street,
            RecipientPostalCode = r.PostalCode,
            RecipientCity = r.City,
            RecipientCountry = r.Country,
            RecipientEmail = r.Email,
            Title = input.Title,
            InvoiceDate = input.Date == default ? null : input.Date,
            ServiceFrom = input.ServiceFrom,
            ServiceTo = input.ServiceTo,
            PaymentTermDays = input.PaymentTermDays,
            IntroText = input.IntroText,
            PaymentTerms = input.Terms,
            ClosingText = input.ClosingText,
            Lines = await LinesOfAsync(input.Lines, ct),
        };
    }

    private async Task<List<LineInput>> LinesOfAsync(List<AppLine>? lines, CancellationToken ct)
    {
        lines ??= [];
        var productAppIds = lines.Where(l => l.ProductId is not null).Select(l => l.ProductId!.Value).Distinct().ToList();
        var products = await db.Product.IgnoreQueryFilters().Where(p => productAppIds.Contains(p.AppId)).Select(p => new { p.AppId, p.Id }).ToDictionaryAsync(p => p.AppId, p => p.Id, ct);
        return [.. lines.Select(l => new LineInput
        {
            ProductId = l.ProductId is { } p && products.TryGetValue(p, out var productId) ? productId : null,
            Name = l.Name,
            Description = l.Description,
            Quantity = Number(l.Quantity),
            Unit = l.Unit,
            UnitPrice = Number(l.UnitPrice),
            TaxRate = Number(l.TaxRate),
        })];
    }

    /// <summary>A number as the editor posts it: German, without grouping ("1234,5"), so that Amount reads it back exactly.</summary>
    private static string Number(decimal value) => value.ToString("0.############", CultureInfo.GetCultureInfo("de-DE"));

    // ------------------------------------------------------------------------------------------------ series

    /// <summary>Creates or changes the template of a series; MatBill runs it (RecurringService), never the app.</summary>
    public async Task<AppRecurring> PutRecurringAsync(Guid id, AppRecurring input, CancellationToken ct = default)
    {
        long? customerId = input.CustomerId is { } customerAppId
            ? await db.Customer.Where(c => c.AppId == customerAppId).Select(c => (long?)c.Id).FirstOrDefaultAsync(ct)
            : null;
        if (customerId is null)
        {
            throw new ApiRequestException(422, "unknown_customer", "A series needs the customerId of an existing customer.");
        }

        RecurringInvoice? saved = null;
        var result = await SaveAsync(id, input.Revision, db.RecurringInvoice.Include(s => s.Lines.OrderBy(l => l.Position)).Include(s => s.Customer), nameof(RecurringInvoice),
            async (series, created) =>
            {
                series ??= new RecurringInvoice { AppId = id };
                var form = new DocumentInput
                {
                    CustomerId = customerId,
                    Title = input.Title,
                    IntroText = input.IntroText,
                    PaymentTerms = input.Terms,
                    ClosingText = input.ClosingText,
                    PaymentTermDays = input.PaymentTermDays,
                    Lines = await LinesOfAsync(input.Lines, ct),
                    Interval = input.Interval,
                    RepeatStart = input.StartDate == default ? null : input.StartDate,
                    RepeatRuns = input.EndDate is null ? "open" : "until",
                    RepeatEnd = input.EndDate,
                    AutoSend = series.AutoSend,
                };
                Invalid(await recurring.ApplyAsync(series, form, input.Name, input.StatePeriod, ct));
                // as the page saves a template: whoever saves it has looked at it, a series that waited after failures may try again at once
                series.FailedAttempts = 0;
                series.RetryAfterDate = null;
                await recurring.RescheduleAsync(series, ct);
                if (created)
                {
                    db.RecurringInvoice.Add(series);
                }

                saved = series;
                return (series, async () => await activity.LogAsync(Text.T("App.Activity.SeriesSaved"), nameof(RecurringInvoice), series.Id, series.Name));
            }, RecurringAsync, ct);

        // pausing, going on and ending as the buttons of the series page do it
        if (saved is not null && saved.Status != input.Status)
        {
            var series = await recurring.LoadAsync(saved.Id, ct) ?? throw NotFound("series");
            switch (input.Status)
            {
                case RecurringStatus.Paused:
                    await recurring.PauseAsync(series, ct);
                    break;
                case RecurringStatus.Active:
                    await recurring.ResumeAsync(series, ct);
                    break;
                case RecurringStatus.Ended:
                    await recurring.EndAsync(series, ct);
                    break;
            }

            return await RecurringAsync(id, ct);
        }

        return result;
    }

    public async Task DeleteRecurringAsync(Guid id, CancellationToken ct = default)
    {
        var series = await db.RecurringInvoice.FirstOrDefaultAsync(s => s.AppId == id, ct) ?? throw NotFound("series");
        db.RecurringInvoice.Remove(series);
        await db.SaveChangesAsync(ct);
        await activity.LogAsync(Text.T("App.Activity.SeriesDeleted"), nameof(RecurringInvoice), series.Id, series.Name);
    }

    private async Task<AppRecurring> RecurringAsync(Guid id, CancellationToken ct)
    {
        var series = await db.RecurringInvoice.AsNoTracking().Include(s => s.Lines).FirstAsync(s => s.AppId == id, ct);
        return ToApp(series, await RefsAsync([], [], [series], [], ct));
    }

    // ------------------------------------------------------------------------------------------------ expenses

    public async Task<AppExpense> PutExpenseAsync(Guid id, AppExpense input, CancellationToken ct = default)
    {
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(input.Supplier))
        {
            problems.Add("supplier: an expense needs a supplier.");
        }

        if (input.TaxRate is < 0 or > 100)
        {
            problems.Add("taxRate: 0 to 100 percent.");
        }

        Invalid(problems);
        return await SaveAsync(id, input.Revision, db.Expense.Include(e => e.ReceiptFile), nameof(Expense), async (expense, created) =>
        {
            if (expense is null)
            {
                expense = expenses.New();
                expense.AppId = id;
            }

            // the amounts as sent when they fit each other (a supplier's own figures), else worked out from the gross (from the net without one)
            var (net, tax, gross) = input.NetAmount + input.TaxAmount == input.GrossAmount
                ? (input.NetAmount, input.TaxAmount, input.GrossAmount)
                : ExpenseService.Amounts(input.GrossAmount == 0 ? input.NetAmount : null, input.GrossAmount == 0 ? null : input.GrossAmount, input.TaxRate);
            expense.Supplier = input.Supplier.Trim();
            expense.ExpenseDate = input.Date == default ? Today : input.Date;
            expense.SupplierInvoiceNumber = Clean(input.ReceiptNumber);
            expense.Category = expenses.Categories.Contains(input.Category) ? input.Category : "Sonstiges";
            expense.Description = Clean(input.Description);
            expense.TaxRate = input.TaxRate;
            expense.NetAmount = net;
            expense.TaxAmount = tax;
            expense.GrossAmount = gross;
            expense.Note = InvoiceService.CleanText(input.Note);
            expense.Status = input.Status;
            expense.PaidDate = input.Status == ExpenseStatus.Paid ? input.PaidDate ?? expense.PaidDate ?? Today : null;
            await expenses.SaveAsync(expense, ct, reviewed: !input.NeedsReview);
            return (expense, async () => await activity.LogAsync(Text.T(created ? "Expenses.Log.Created" : "Expenses.Log.Changed"), nameof(Expense), expense.Id,
                $"{expense.Number} · {expense.Supplier} · {Fmt.Money(expense.GrossAmount)}"));
        }, ExpenseAsync, ct);
    }

    /// <summary>Deletes an expense; a bank transaction that paid it is open again (as the page does it).</summary>
    public async Task DeleteExpenseAsync(Guid id, CancellationToken ct = default)
    {
        var expense = await db.Expense.FirstOrDefaultAsync(e => e.AppId == id, ct) ?? throw NotFound("expense");
        foreach (var t in await db.BankTransaction.Where(t => t.ExpenseId == expense.Id).ToListAsync(ct))
        {
            await matching.UnassignAsync(t, ct);
        }

        db.Expense.Remove(expense);
        await db.SaveChangesAsync(ct);
        await activity.LogAsync(Text.T("Expenses.Log.Deleted"), nameof(Expense), expense.Id, expense.Number);
    }

    /// <summary>Stores a receipt file for an expense. MatBill keeps one per expense: a new one takes the place of the one before.</summary>
    public async Task<AppExpense> AddReceiptAsync(Guid id, IFormFile? file, CancellationToken ct = default)
    {
        if (file is null)
        {
            throw new ApiRequestException(400, "file_required", "Send the receipt as the multipart field \"file\".");
        }

        var expense = await db.Expense.Include(e => e.ReceiptFile).FirstOrDefaultAsync(e => e.AppId == id, ct) ?? throw NotFound("expense");
        if (await expenses.AttachAsync(expense, file, ct) is { } problem)
        {
            throw new ApiRequestException(422, "invalid_file", "The file cannot be a receipt.", [problem]);
        }

        await db.SaveChangesAsync(ct);
        await activity.LogAsync(Text.T("App.Activity.ReceiptAdded"), nameof(Expense), expense.Id, $"{expense.Number} · {file.FileName}");
        return await ExpenseAsync(id, ct);
    }

    /// <summary>The file of a receipt by its name (as <see cref="AppExpense.Receipts"/> names it).</summary>
    public async Task<(byte[] Bytes, string ContentType, string Name)> ReceiptAsync(Guid id, string name, CancellationToken ct = default)
    {
        var expense = await db.Expense.AsNoTracking().Include(e => e.ReceiptFile).FirstOrDefaultAsync(e => e.AppId == id, ct) ?? throw NotFound("expense");
        if (expense.ReceiptFile is not { } file || !string.Equals(file.FileName, name, StringComparison.Ordinal))
        {
            throw NotFound("receipt");
        }

        try
        {
            return (await files.ReadAllAsync(file, ct), file.ContentType, file.FileName);
        }
        catch (Exception ex) when (ex is StorageException or IOException)
        {
            throw new ApiRequestException(404, "not_found", "The file of the receipt is not in the store.");
        }
    }

    private async Task<AppExpense> ExpenseAsync(Guid id, CancellationToken ct)
    {
        var expense = await db.Expense.AsNoTracking().Include(e => e.ReceiptFile).FirstAsync(e => e.AppId == id, ct);
        return ToApp(expense, await RefsAsync([], [], [], [expense], ct));
    }

    // ------------------------------------------------------------------------------------------------ saving with a revision

    /// <summary>
    /// The frame of every PUT of a simple record: in one transaction the row is locked, a deleted one refused, another revision refused with the record as
    /// it is now; <paramref name="apply"/> changes (or makes, when it gets null) the record and returns it with what is to be logged after the commit.
    /// Two creates of the same id at once end in the unique index: the loser gets the conflict with the winner's record.
    /// </summary>
    private async Task<TApp> SaveAsync<T, TApp>(Guid id, long revision, IQueryable<T> rows, string table, Func<T?, bool, Task<(T Record, Func<Task> Log)>> apply,
        Func<Guid, CancellationToken, Task<TApp>> answer, CancellationToken ct)
        where T : AuditedEntity, ISoftDeletable, IAppRecord
    {
        Func<Task> log;
        await using (var transaction = await db.Database.BeginTransactionAsync(ct))
        {
            await LockAsync(table, id, ct);
            var record = await rows.IgnoreQueryFilters().FirstOrDefaultAsync(r => r.AppId == id, ct);
            if (record is { UpdateState: UpdateState.Deleted })
            {
                throw Deleted();
            }

            if (record is not null && revision != RevisionOf(record))
            {
                throw Conflict(await answer(id, ct));
            }

            try
            {
                (_, log) = await apply(record, record is null);
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException ex) when (IsAppIdTaken(ex))
            {
                await transaction.RollbackAsync(ct);
                db.ChangeTracker.Clear();
                throw Conflict(await answer(id, ct));
            }

            await transaction.CommitAsync(ct);
        }

        await log();
        return await answer(id, ct);
    }

    /// <summary>The same app id made twice at once: the unique index refused the second.</summary>
    private static bool IsAppIdTaken(DbUpdateException ex)
        => ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } pg && pg.ConstraintName?.Contains("AppId", StringComparison.Ordinal) == true;

    /// <summary>Locks the row of an app id until the transaction ends (nothing when there is none yet: the unique index guards a create).</summary>
    private async Task LockAsync(string table, Guid id, CancellationToken ct)
        => await (table switch
        {
            nameof(Customer) => db.Database.ExecuteSqlAsync($"SELECT 1 FROM \"Customer\" WHERE \"AppId\" = {id} FOR UPDATE", ct),
            nameof(Product) => db.Database.ExecuteSqlAsync($"SELECT 1 FROM \"Product\" WHERE \"AppId\" = {id} FOR UPDATE", ct),
            nameof(Invoice) => db.Database.ExecuteSqlAsync($"SELECT 1 FROM \"Invoice\" WHERE \"AppId\" = {id} FOR UPDATE", ct),
            nameof(Quote) => db.Database.ExecuteSqlAsync($"SELECT 1 FROM \"Quote\" WHERE \"AppId\" = {id} FOR UPDATE", ct),
            nameof(RecurringInvoice) => db.Database.ExecuteSqlAsync($"SELECT 1 FROM \"RecurringInvoice\" WHERE \"AppId\" = {id} FOR UPDATE", ct),
            nameof(Expense) => db.Database.ExecuteSqlAsync($"SELECT 1 FROM \"Expense\" WHERE \"AppId\" = {id} FOR UPDATE", ct),
            _ => throw new ArgumentOutOfRangeException(nameof(table)),
        });

    // ------------------------------------------------------------------------------------------------ errors

    private static void Invalid(IReadOnlyCollection<string> problems)
    {
        if (problems.Count > 0)
        {
            throw new ApiRequestException(422, "invalid_request", "The record has problems: " + string.Join(" ", problems), [.. problems]);
        }
    }

    private static void Invalid(List<FieldProblem> problems) => Invalid(problems.Select(p => p.Message).Distinct().ToList());

    private static ApiRequestException NotFound(string what) => new(404, "not_found", $"There is no such {what}.");

    private static ApiRequestException Deleted() => new(409, "deleted", "The record with this id was deleted in MatBill; a deleted id is not used again.");

    private static ApiRequestException Conflict(object? current)
        => new(409, "conflict", "The record was changed meanwhile: nothing was saved. \"current\" is the record as it is now.", current: current);

    private static string? Clean(string? value) => InvoiceService.Clean(value);

    // ------------------------------------------------------------------------------------------------ MatBill → ThixBill's shapes

    /// <summary>What the records of an answer refer to by their database ids: customers, products, documents, series, and who changed them.</summary>
    private sealed record Refs(Dictionary<long, Customer> Customers, Dictionary<long, Guid> Products, Dictionary<long, Guid> Invoices, Dictionary<long, Guid> Quotes,
        Dictionary<long, Guid> Series, Dictionary<long, string> Users)
    {
        public Guid? Invoice(long? id) => id is { } i && Invoices.TryGetValue(i, out var g) ? g : null;

        public string By(long? userId) => userId is { } u && Users.TryGetValue(u, out var name) ? name : Nobody;
    }

    private async Task<Refs> RefsAsync(IReadOnlyCollection<Invoice> invoiceRows, IReadOnlyCollection<Quote> quoteRows, IReadOnlyCollection<RecurringInvoice> series,
        IReadOnlyCollection<AuditedEntity> others, CancellationToken ct)
    {
        var customerIds = invoiceRows.Select(i => i.CustomerId).Concat(quoteRows.Select(q => q.CustomerId)).Concat(series.Select(s => (long?)s.CustomerId))
            .OfType<long>().Distinct().ToList();
        var productIds = invoiceRows.SelectMany(i => i.Lines).Select(l => l.ProductId).Concat(quoteRows.SelectMany(q => q.Lines).Select(l => l.ProductId))
            .Concat(series.SelectMany(s => s.Lines).Select(l => l.ProductId)).OfType<long>().Distinct().ToList();
        var invoiceIds = invoiceRows.SelectMany(i => new[] { i.CancelsInvoiceId, i.CancellationInvoiceId }).Concat(quoteRows.Select(q => q.InvoiceId)).OfType<long>().Distinct().ToList();
        var quoteIds = invoiceRows.Select(i => i.QuoteId).OfType<long>().Distinct().ToList();
        var seriesIds = invoiceRows.Select(i => i.RecurringInvoiceId).OfType<long>().Distinct().ToList();
        var userIds = invoiceRows.Concat<AuditedEntity>(quoteRows).Concat(series).Concat(others).Select(r => r.UpdateUserId).OfType<long>().Distinct().ToList();

        return new Refs(
            customerIds.Count == 0 ? [] : await db.Customer.IgnoreQueryFilters().AsNoTracking().Where(c => customerIds.Contains(c.Id)).ToDictionaryAsync(c => c.Id, ct),
            productIds.Count == 0 ? [] : await db.Product.IgnoreQueryFilters().Where(p => productIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id, p => p.AppId, ct),
            invoiceIds.Count == 0 ? [] : await db.Invoice.IgnoreQueryFilters().Where(i => invoiceIds.Contains(i.Id)).ToDictionaryAsync(i => i.Id, i => i.AppId, ct),
            quoteIds.Count == 0 ? [] : await db.Quote.IgnoreQueryFilters().Where(q => quoteIds.Contains(q.Id)).ToDictionaryAsync(q => q.Id, q => q.AppId, ct),
            seriesIds.Count == 0 ? [] : await db.RecurringInvoice.IgnoreQueryFilters().Where(s => seriesIds.Contains(s.Id)).ToDictionaryAsync(s => s.Id, s => s.AppId, ct),
            userIds.Count == 0 ? [] : await db.User.IgnoreQueryFilters().Where(u => userIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.DisplayName, ct));
    }

    private static DateTimeOffset Utc(DateTime value) => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));

    private static DateTimeOffset? Utc(DateTime? value) => value is { } v ? Utc(v) : null;

    private static AppCustomer ToApp(Customer c, Refs refs) => new()
    {
        Id = c.AppId,
        Number = c.Number,
        Kind = c.Kind,
        Name = c.Name,
        ContactName = c.ContactName ?? "",
        Email = c.Email ?? "",
        Phone = c.Phone ?? "",
        Street = c.Street ?? "",
        PostalCode = c.PostalCode ?? "",
        City = c.City ?? "",
        Country = c.Country,
        VatId = c.VatId ?? "",
        BuyerReference = c.BuyerReference ?? "",
        PaymentTermDays = c.PaymentTermDays,
        Note = c.Note ?? "",
        Revision = RevisionOf(c),
        UpdatedAt = Utc(c.UpdateDate),
        UpdatedBy = refs.By(c.UpdateUserId),
    };

    private static AppProduct ToApp(Product p, Refs refs) => new()
    {
        Id = p.AppId,
        Number = p.Sku ?? "",
        Name = p.Name,
        Description = p.Description ?? "",
        Kind = p.Kind,
        Unit = p.Unit ?? "",
        UnitPrice = p.UnitPrice,
        TaxRate = p.TaxRate,
        IsActive = p.IsActive,
        Revision = RevisionOf(p),
        UpdatedAt = Utc(p.UpdateDate),
        UpdatedBy = refs.By(p.UpdateUserId),
    };

    private static List<AppLine> LinesOf(IEnumerable<LineBase> lines, Refs refs)
        => [.. lines.OrderBy(l => l.Position).Select(l => new AppLine
        {
            ProductId = l.ProductId is { } p && refs.Products.TryGetValue(p, out var g) ? g : null,
            Name = l.Name,
            Description = l.Description ?? "",
            Quantity = l.Quantity,
            Unit = l.Unit ?? "",
            UnitPrice = l.UnitPrice,
            TaxRate = l.TaxRate,
        })];

    private static AppRecipient RecipientOf(string? name, string? contact, string? street, string? postalCode, string? city, string? country, string? email, Customer? customer) => new()
    {
        Name = name ?? "",
        Contact = contact ?? "",
        Street = street ?? "",
        PostalCode = postalCode ?? "",
        City = city ?? "",
        Country = country ?? "Deutschland",
        Email = email ?? "",
        VatId = customer?.VatId ?? "",
        CustomerNumber = customer?.Number ?? "",
    };

    private static AppDocument ToApp(Invoice i, Refs refs)
    {
        var customer = i.CustomerId is { } cid ? refs.Customers.GetValueOrDefault(cid) : null;
        var paid = i.Kind == InvoiceKind.Invoice && i.Status == InvoiceStatus.Paid;
        return new AppDocument
        {
            Id = i.AppId,
            Type = i.Kind == InvoiceKind.Cancellation ? AppDocumentType.Cancellation : AppDocumentType.Invoice,
            Number = i.Number ?? "",
            Status = i.Status switch
            {
                InvoiceStatus.Open => AppDocumentStatus.Open,
                InvoiceStatus.Paid => AppDocumentStatus.Paid,
                InvoiceStatus.Cancelled => AppDocumentStatus.Cancelled,
                _ => AppDocumentStatus.Draft,
            },
            CustomerId = customer?.AppId,
            Recipient = RecipientOf(i.RecipientName, i.RecipientContact, i.RecipientStreet, i.RecipientPostalCode, i.RecipientCity, i.RecipientCountry, i.RecipientEmail, customer),
            Title = i.Title,
            Date = i.InvoiceDate,
            ServiceFrom = i.ServiceFrom,
            ServiceTo = i.ServiceTo,
            PaymentTermDays = i.PaymentTermDays,
            DueDate = i.DueDate,
            IntroText = i.IntroText ?? "",
            Terms = i.PaymentTerms ?? "",
            ClosingText = i.ClosingText ?? "",
            BuyerReference = i.BuyerReference ?? "",
            TaxExempt = i.TaxExempt,
            Lines = LinesOf(i.Lines, refs),
            NetTotal = i.NetTotal,
            TaxTotal = i.TaxTotal,
            GrossTotal = i.GrossTotal,
            Payments = paid ? [new AppPayment { Id = PaymentIdOf(i.AppId), Date = i.PaidDate ?? i.InvoiceDate, Amount = i.GrossTotal }] : [],
            IssuedAt = Utc(i.IssuedDate),
            PaidDate = i.PaidDate,
            CancelledAt = Utc(i.CancelledDate),
            CancelReason = i.CancelReason ?? "",
            CancelsId = refs.Invoice(i.CancelsInvoiceId),
            CancelsNumber = i.CancelsNumber ?? "",
            CancellationId = refs.Invoice(i.CancellationInvoiceId),
            QuoteId = i.QuoteId is { } q && refs.Quotes.TryGetValue(q, out var quote) ? quote : null,
            RecurringId = i.RecurringInvoiceId is { } s && refs.Series.TryGetValue(s, out var series) ? series : null,
            RecurringDate = i.RecurringDate,
            SentAt = Utc(i.SentDate),
            Revision = RevisionOf(i),
            UpdatedAt = Utc(i.UpdateDate),
            UpdatedBy = refs.By(i.UpdateUserId),
        };
    }

    private AppDocument ToApp(Quote q, Refs refs)
    {
        var customer = q.CustomerId is { } cid ? refs.Customers.GetValueOrDefault(cid) : null;
        return new AppDocument
        {
            Id = q.AppId,
            Type = AppDocumentType.Quote,
            Number = q.Number ?? "",
            Status = q.Status switch
            {
                QuoteStatus.Open => AppDocumentStatus.Open,
                QuoteStatus.Accepted => AppDocumentStatus.Accepted,
                QuoteStatus.Declined => AppDocumentStatus.Declined,
                QuoteStatus.Invoiced => AppDocumentStatus.Invoiced,
                _ => AppDocumentStatus.Draft,
            },
            CustomerId = customer?.AppId,
            Recipient = RecipientOf(q.RecipientName, q.RecipientContact, q.RecipientStreet, q.RecipientPostalCode, q.RecipientCity, q.RecipientCountry, q.RecipientEmail, customer),
            Title = q.Title,
            Date = q.QuoteDate,
            PaymentTermDays = config.Current.Invoicing.PaymentTermDays,
            ValidUntil = q.ValidUntil,
            IntroText = q.IntroText ?? "",
            Terms = q.Terms ?? "",
            ClosingText = q.ClosingText ?? "",
            TaxExempt = q.TaxExempt,
            Lines = LinesOf(q.Lines, refs),
            NetTotal = q.NetTotal,
            TaxTotal = q.TaxTotal,
            GrossTotal = q.GrossTotal,
            IssuedAt = Utc(q.IssuedDate),
            InvoiceId = refs.Invoice(q.InvoiceId),
            SentAt = Utc(q.SentDate),
            Revision = RevisionOf(q),
            UpdatedAt = Utc(q.UpdateDate),
            UpdatedBy = refs.By(q.UpdateUserId),
        };
    }

    private static AppRecurring ToApp(RecurringInvoice s, Refs refs)
    {
        var customer = refs.Customers.GetValueOrDefault(s.CustomerId);
        return new AppRecurring
        {
            Id = s.AppId,
            Name = s.Name,
            CustomerId = customer?.AppId,
            Recipient = RecipientOf(customer?.Name, customer?.ContactName, customer?.Street, customer?.PostalCode, customer?.City, customer?.Country, customer?.Email, customer),
            Interval = s.Interval,
            StartDate = s.StartDate,
            EndDate = s.EndDate,
            NextRunDate = s.NextRunDate,
            Status = s.Status,
            IssueAutomatically = true,
            Title = s.Title,
            IntroText = s.IntroText ?? "",
            Terms = s.PaymentTerms ?? "",
            ClosingText = s.ClosingText ?? "",
            PaymentTermDays = s.PaymentTermDays,
            StatePeriod = s.StatePeriod,
            Lines = LinesOf(s.Lines, refs),
            CreatedCount = s.CreatedCount,
            LastRunAt = Utc(s.LastRunDate),
            LastError = s.LastError ?? "",
            Revision = RevisionOf(s),
            UpdatedAt = Utc(s.UpdateDate),
            UpdatedBy = refs.By(s.UpdateUserId),
        };
    }

    private static AppExpense ToApp(Expense e, Refs refs) => new()
    {
        Id = e.AppId,
        Date = e.ExpenseDate,
        Supplier = e.Supplier,
        Description = e.Description ?? "",
        Category = e.Category,
        ReceiptNumber = e.SupplierInvoiceNumber ?? "",
        NetAmount = e.NetAmount,
        TaxRate = e.TaxRate,
        TaxAmount = e.TaxAmount,
        GrossAmount = e.GrossAmount,
        Status = e.Status,
        PaidDate = e.PaidDate,
        Receipts = e.ReceiptFile is { } file ? [file.FileName] : [],
        NeedsReview = e.NeedsReview,
        Note = e.Note ?? "",
        Revision = RevisionOf(e),
        UpdatedAt = Utc(e.UpdateDate),
        UpdatedBy = refs.By(e.UpdateUserId),
    };
}
