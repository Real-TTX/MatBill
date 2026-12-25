using System.Globalization;
using System.Text;
using MatBill.Core.Banking;
using MatBill.Data;
using MatBill.Data.Entities;
using MatBill.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MatBill.Tests.Integration;

/// <summary>
/// Statement files against what is stored: nothing gets lost, nothing comes twice, also over bookings an earlier version stored with its keys, and what may be there already is
/// not booked by itself.
/// </summary>
[Collection(IntegrationCollection.Name)]
public sealed class BankImportTests : IClassFixture<AppFixture>
{
    private const string Own = "DE89370400440532013000";

    private const string Other = "DE02120300000000202051";

    private static readonly DateOnly Day = DateOnly.FromDateTime(DateTime.Today);

    private readonly AppFixture _app;

    public BankImportTests(AppFixture app) => _app = app;

    private static string Date(int daysAgo = 0) => Day.AddDays(-daysAgo).ToString("dd.MM.yyyy", CultureInfo.InvariantCulture);

    private static string Money(decimal amount) => amount.ToString("0.00", CultureInfo.InvariantCulture).Replace('.', ',');

    // ------------------------------------------------------------------------------------------------ what earlier versions stored

    /// <summary>What the version before stored of these bookings: the reference alone was the key, so every further booking with it was lost.</summary>
    private Task StoreAsBeforeAsync(long account, params StatementLine[] lines) => _app.WithScopeAsync(async sp =>
    {
        var db = sp.GetRequiredService<MbDbContext>();
        var keys = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var l in lines)
        {
            string key;
            if (!string.IsNullOrWhiteSpace(l.Reference))
            {
                key = "ref:" + l.Reference.Trim();
                if (!keys.TryAdd(key, 1))
                {
                    continue;
                }
            }
            else
            {
                var fingerprint = l.Fingerprint();
                keys[fingerprint] = keys.GetValueOrDefault(fingerprint) + 1;
                key = $"fp:{fingerprint}:{keys[fingerprint]}";
            }

            db.BankTransaction.Add(new BankTransaction
            {
                BankAccountId = account, BookingDate = l.BookingDate, ValueDate = l.ValueDate, Amount = l.Amount, Currency = l.Currency, CounterpartyName = l.CounterpartyName,
                CounterpartyIban = l.CounterpartyIban, Purpose = l.Purpose, EndToEndId = l.EndToEndId, ImportKey = key,
            });
        }

        await db.SaveChangesAsync();
    });

    [DatabaseFact]
    public async Task The_same_file_again_brings_only_the_bookings_that_were_lost()
    {
        await _app.EnsureAdminAsync();
        var account = await AccountAsync();
        await StoreAsBeforeAsync(account,
            new(Day.AddDays(-3), null, 50m, "EUR", "Anna", null, "Kurs", "NOTPROVIDED"),
            new(Day.AddDays(-3), null, 50m, "EUR", "Bernd", null, "Kurs", "NOTPROVIDED"), // lost
            new(Day.AddDays(-2), null, 60m, "EUR", "Carla", null, "Kurs", "NOTPROVIDED"), // lost
            new(Day.AddDays(-2), null, -3.5m, "EUR", "Café", null, "Kaffee"),
            new(Day.AddDays(-2), null, -3.5m, "EUR", "Café", null, "Kaffee"),
            new(Day.AddDays(-1), null, 70m, "EUR", "Doris", null, "Kurs", "4711"),
            new(Day, null, 70m, "EUR", "Doris", null, "Kurs", "4711")); // lost
        Assert.Equal(4, (await BookingsAsync(account)).Count);

        var csv = $"Buchungstag;Betrag;Name;Verwendungszweck;Kundenreferenz\n{Date(3)};50,00;Anna;Kurs;NOTPROVIDED\n{Date(3)};50,00;Bernd;Kurs;NOTPROVIDED\n{Date(2)};60,00;Carla;Kurs;NOTPROVIDED\n"
            + $"{Date(2)};-3,50;Café;Kaffee;\n{Date(2)};-3,50;Café;Kaffee;\n{Date(1)};70,00;Doris;Kurs;4711\n{Date()};70,00;Doris;Kurs;4711\n";
        var import = await ImportAsync(account, csv);
        Assert.Equal((3, 4), (import.Added, import.Duplicates));
        Assert.Equal(["Anna", "Bernd", "Café", "Café", "Carla", "Doris", "Doris"], (await BookingsAsync(account)).Select(b => b.CounterpartyName).Order(StringComparer.Ordinal));

        var again = await ImportAsync(account, csv);
        Assert.Equal((0, 7), (again.Added, again.Duplicates));
    }

    [DatabaseFact]
    public async Task A_file_that_overlaps_with_stored_bookings_pays_no_further_invoice()
    {
        await _app.EnsureAdminAsync();
        var account = await AccountAsync();
        var (customer, invoice, _) = await _app.CreateInvoiceWithPdfAsync("Bestand", 1000m);
        await StoreAsBeforeAsync(account, new StatementLine(Day, null, 1190m, "EUR", customer.Name, null, "Danke", "2026101500001"));

        var import = await ImportAsync(account, $"Buchungstag;Betrag;Name;Verwendungszweck;Kundenreferenz\n{Date()};1190,00;{customer.Name};Danke;2026101500001\n");
        Assert.Equal((0, 1, 0), (import.Added, import.Duplicates, import.Matched));
        Assert.Equal(InvoiceStatus.Open, await StatusAsync(invoice.Id));
    }

    [DatabaseFact]
    public async Task Bookings_that_were_stored_with_a_wrong_name_or_the_own_iban_are_known()
    {
        await _app.EnsureAdminAsync();
        var dkb = await AccountAsync();
        await StoreAsBeforeAsync(dkb, new StatementLine(Day, Day, 238m, "EUR", "Klangwerk HiFi GmbH", Other, "Danke"), new StatementLine(Day, Day, -59.95m, "EUR", "Funknetz GmbH", Other, "Beitrag"));
        var import = await ImportAsync(dkb, "Buchungsdatum;Wertstellung;Zahlungspflichtige*r;Zahlungsempfänger*in;Verwendungszweck;IBAN;Betrag (€)\n"
            + $"{Date()};{Date()};Studio Nord GmbH;Klangwerk HiFi GmbH;Danke;{Other};238,00\n{Date()};{Date()};Klangwerk HiFi GmbH;Funknetz GmbH;Beitrag;{Other};-59,95\n");
        Assert.Equal((0, 2), (import.Added, import.Duplicates));

        var commerzbank = await AccountAsync(Own);
        await StoreAsBeforeAsync(commerzbank, new StatementLine(Day, Day, 238m, "EUR", "532013000", Own, "Studio Nord GmbH Danke"));
        import = await ImportAsync(commerzbank, $"Buchungstag;Wertstellung;Umsatzart;Buchungstext;Betrag;Währung;Auftraggeberkonto;IBAN Auftraggeberkonto\n{Date()};{Date()};Gutschrift;Studio Nord GmbH Danke;238,00;EUR;532013000;{Own}\n");
        Assert.Equal((0, 1), (import.Added, import.Duplicates));
    }

    [DatabaseFact]
    public async Task A_batch_that_was_split_wrongly_is_known_as_a_whole()
    {
        await _app.EnsureAdminAsync();
        var account = await AccountAsync();
        await StoreAsBeforeAsync(account, new StatementLine(Day, null, -100m, "EUR", "A", null, "Sammler", "E1/1"), new StatementLine(Day, null, -120m, "EUR", "B", null, "Sammler", "E1/2"));
        static string Tx(string name, string amount) => $"<TxDtls><Amt Ccy=\"EUR\">{amount}</Amt><RltdPties><Cdtr><Nm>{name}</Nm></Cdtr></RltdPties></TxDtls>";
        var import = await ImportAsync(account, $"<Document xmlns=\"camt.053\"><BkToCstmrStmt><Stmt><Ntry><Amt Ccy=\"EUR\">500.00</Amt><CdtDbtInd>DBIT</CdtDbtInd><Sts>BOOK</Sts><BookgDt><Dt>{Day:yyyy-MM-dd}</Dt></BookgDt>"
            + $"<AcctSvcrRef>E1</AcctSvcrRef><AddtlNtryInf>Sammler</AddtlNtryInf><NtryDtls>{Tx("A", "100.00")}{Tx("B", "120.00")}</NtryDtls></Ntry></Stmt></BkToCstmrStmt></Document>");
        Assert.Equal((0, 1), (import.Added, import.Duplicates));
    }

    // ------------------------------------------------------------------------------------------------ whose bookings

    [DatabaseFact]
    public async Task A_file_of_another_account_or_of_several_unknown_ones_is_not_taken()
    {
        await _app.EnsureAdminAsync();
        static string Swift(params string[] ibans) => string.Concat(ibans.Select(i => $":20:A\n:25:{i}\n:61:{Day:yyMMdd}{Day:MMdd}C1,00NTRF\n:62F:C{Day:yyMMdd}EUR1,00\n-\n"));
        var account = await AccountAsync(Own);
        await Assert.ThrowsAsync<BankingException>(() => ImportAsync(account, Swift(Other)));
        await Assert.ThrowsAsync<BankingException>(() => ImportAsync(account, Swift(Other, "DE75512108001245126199")));
        var unnamed = await AccountAsync();
        await Assert.ThrowsAsync<BankingException>(() => ImportAsync(unnamed, Swift(Other, "DE75512108001245126199")));
        Assert.Empty(await BookingsAsync(account));
        Assert.Empty(await BookingsAsync(unnamed));
    }

    // ------------------------------------------------------------------------------------------------ when in doubt it waits

    [DatabaseFact]
    public async Task The_same_booking_of_another_export_waits_and_pays_nothing()
    {
        await _app.EnsureAdminAsync();
        var account = await AccountAsync();
        var (customer, first, _) = await _app.CreateInvoiceWithPdfAsync("Zweimal", 1000m);
        Assert.Equal(1, (await ImportAsync(account, $"Buchungstag;Betrag;Name;Verwendungszweck\n{Date()};1190,00;{customer.Name};Danke\n")).Matched);
        Assert.Equal(InvoiceStatus.Paid, await StatusAsync(first.Id));

        // another invoice of the same customer over the same amount is open now, and the bank writes the booking differently
        var second = await _app.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<MbDbContext>();
            var invoices = sp.GetRequiredService<InvoiceService>();
            var invoice = invoices.NewDraft(await db.Customer.FirstAsync(c => c.Id == customer.Id));
            invoice.Lines.Add(new InvoiceLine { Position = 1, Name = "Noch einmal", Quantity = 1, UnitPrice = 1000m, TaxRate = 19 });
            InvoiceService.Recalculate(invoice);
            db.Invoice.Add(invoice);
            await db.SaveChangesAsync();
            await invoices.IssueAsync(invoice);
            return invoice.Id;
        });
        var swift = $":20:A\n:25:X\n:61:{Day:yyMMdd}{Day:MMdd}C{Money(1190m)}NTRFNONREF\n:86:166?20SVWZ+Danke?32{customer.Name}\n-\n";
        var other = await ImportAsync(account, swift.Replace("SVWZ+Danke", "SVWZ+Vielen Dank", StringComparison.Ordinal));
        Assert.Equal((1, 0), (other.Added, other.Matched));
        Assert.Equal(InvoiceStatus.Open, await StatusAsync(second));

        // asking for the automatic matching does not book it either
        Assert.Equal(0, await _app.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<MbDbContext>();
            var ids = await db.BankTransaction.Where(t => t.BankAccountId == account).Select(t => t.Id).ToListAsync();
            return await sp.GetRequiredService<MatchingService>().AutoMatchAsync(ids);
        }));
    }

    [DatabaseFact]
    public async Task A_payment_that_names_another_invoice_leaves_the_open_one_alone()
    {
        await _app.EnsureAdminAsync();
        var account = await AccountAsync();
        var (customer, invoice, _) = await _app.CreateInvoiceWithPdfAsync("Verwechselt", 1000m);
        var import = await ImportAsync(account, $"Buchungstag;Betrag;Name;Verwendungszweck\n{Date()};1190,00;{customer.Name};Rechnung {invoice.Number![..^1]}{(invoice.Number[^1] == '9' ? '8' : '9')}\n");
        Assert.Equal((1, 0), (import.Added, import.Matched));
        Assert.Equal(InvoiceStatus.Open, await StatusAsync(invoice.Id));
    }

    [DatabaseFact]
    public async Task An_expense_does_not_learn_the_account_of_a_payment_service()
    {
        await _app.EnsureAdminAsync();
        var account = await AccountAsync();
        var expense = await _app.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<MbDbContext>();
            var e = new Expense { Number = "BE-I-" + Guid.NewGuid().ToString("N")[..6], ExpenseDate = Day.AddDays(-5), Supplier = "Werkzeughandel Berg", NetAmount = 163.17m, GrossAmount = 163.17m, TaxRate = 0 };
            db.Expense.Add(e);
            await db.SaveChangesAsync();
            return e.Id;
        });
        await ImportAsync(account, $"Buchungstag;Betrag;Name;Verwendungszweck;IBAN\n{Date(1)};-163,17;Bezahldienst;Ihr Einkauf;{Other}\n");
        var first = (await BookingsAsync(account)).Single().Id;

        // assigned by mistake and taken back: the next payment over this service is no payment of this expense
        await _app.WithScopeAsync(async sp =>
        {
            var matching = sp.GetRequiredService<MatchingService>();
            var t = await sp.GetRequiredService<MbDbContext>().BankTransaction.FirstAsync(x => x.Id == first);
            await matching.AssignAsync(t, "expense", expense, automatic: false, 100);
            await matching.UnassignAsync(t);
        });
        var next = await ImportAsync(account, $"Buchungstag;Betrag;Name;Verwendungszweck;IBAN\n{Date()};-163,17;Bezahldienst;Ihr Einkauf;{Other}\n");
        Assert.Equal((1, 0), (next.Added, next.Matched));

        // an account an earlier version has learned does not count either
        await _app.WithScopeAsync(sp => sp.GetRequiredService<MbDbContext>().Expense.Where(e => e.Id == expense).ExecuteUpdateAsync(s => s.SetProperty(e => e.SupplierIban, Other)));
        Assert.Equal(0, await _app.WithScopeAsync(sp => sp.GetRequiredService<MatchingService>().AutoMatchAsync([first])));
    }

    // ------------------------------------------------------------------------------------------------ helpers

    private Task<long> AccountAsync(string? iban = null) => _app.WithScopeAsync(async sp =>
    {
        var db = sp.GetRequiredService<MbDbContext>();
        var account = new BankAccount { Name = "Import " + Guid.NewGuid().ToString("N")[..6], Iban = iban };
        db.BankAccount.Add(account);
        await db.SaveChangesAsync();
        return account.Id;
    });

    private Task<BankImport> ImportAsync(long accountId, string text) => _app.WithScopeAsync(async sp =>
    {
        var account = await sp.GetRequiredService<MbDbContext>().BankAccount.FirstAsync(a => a.Id == accountId);
        var banking = sp.GetRequiredService<BankingService>();
        var p = banking.Read(Encoding.UTF8.GetBytes(text), account);
        return await banking.ImportAsync(account, p.Lines, p.Format.ToString(), "test", p.Info, p.Table, p.Mapping);
    });

    private Task<List<BankTransaction>> BookingsAsync(long account)
        => _app.WithScopeAsync(sp => sp.GetRequiredService<MbDbContext>().BankTransaction.AsNoTracking().Where(t => t.BankAccountId == account).OrderBy(t => t.Id).ToListAsync());

    private Task<InvoiceStatus> StatusAsync(long invoice)
        => _app.WithScopeAsync(sp => sp.GetRequiredService<MbDbContext>().Invoice.Where(i => i.Id == invoice).Select(i => i.Status).SingleAsync());
}
