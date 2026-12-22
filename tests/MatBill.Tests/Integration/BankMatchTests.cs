using System.Globalization;
using System.Net;
using MatBill.Core.Banking;
using MatBill.Data;
using MatBill.Data.Entities;
using MatBill.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace MatBill.Tests.Integration;

/// <summary>
/// Bank matching and amounts: a booking is assigned by itself only when its amount fits, an invoice or an expense is paid when its bookings together reach
/// its amount, taking a booking back opens it again, and the pages say what an amount is off by.
/// </summary>
[Collection(IntegrationCollection.Name)]
public sealed class BankMatchTests : IClassFixture<AppFixture>
{
    private static readonly DateOnly Day = DateOnly.FromDateTime(DateTime.Today);

    private readonly AppFixture _app;

    public BankMatchTests(AppFixture app) => _app = app;

    // ------------------------------------------------------------------------------------------------ by itself

    /// <summary>Transfers that name the number and the customer of an invoice over 1,190.00 €: only the amount decides.</summary>
    [DatabaseTheory]
    [InlineData("1190.00", true)]
    [InlineData("1154.30", true)] // 3 % cash discount
    [InlineData("1154.29", false)] // a cent below it
    [InlineData("10.00", false)]
    [InlineData("1190.01", false)]
    [InlineData("11900.00", false)]
    public async Task A_transfer_pays_an_invoice_by_itself_only_when_its_amount_fits(string transferred, bool pays)
    {
        await _app.EnsureAdminAsync();
        var (customer, invoice, _) = await _app.CreateInvoiceWithPdfAsync("Automatik", 1000m);
        Assert.Equal(1190m, invoice.GrossTotal);

        var (import, booking) = await ImportAsync(Money(transferred), customer.Name, $"Rechnung {invoice.Number}");

        Assert.Equal(pays ? 1 : 0, import.Matched);
        await AssertBookingAsync(booking, pays ? MatchState.Matched : MatchState.Open, invoiceId: pays ? invoice.Id : null);
        await AssertInvoiceAsync(invoice.Id, pays ? InvoiceStatus.Paid : InvoiceStatus.Open, paidOn: pays ? Day : null);
    }

    /// <summary>The same for an expense over 47.11 €.</summary>
    [DatabaseTheory]
    [InlineData("-47.11", true)]
    [InlineData("-45.70", true)] // 3 % cash discount
    [InlineData("-45.00", false)]
    [InlineData("-4.71", false)]
    [InlineData("-471.10", false)]
    public async Task A_payment_settles_an_expense_by_itself_only_when_its_amount_fits(string paid, bool settles)
    {
        await _app.EnsureAdminAsync();
        var expense = await ExpenseAsync(47.11m);

        var (import, booking) = await ImportAsync(Money(paid), expense.Supplier, $"Rechnung {expense.SupplierInvoiceNumber}");

        Assert.Equal(settles ? 1 : 0, import.Matched);
        await AssertBookingAsync(booking, settles ? MatchState.Matched : MatchState.Open, expenseId: settles ? expense.Id : null);
        await AssertExpenseAsync(expense.Id, settles ? ExpenseStatus.Paid : ExpenseStatus.Open, paidOn: settles ? Day : null);
    }

    // ------------------------------------------------------------------------------------------------ by hand

    [DatabaseFact]
    public async Task Part_payments_add_up_and_pay_the_invoice_when_they_reach_its_amount()
    {
        await _app.EnsureAdminAsync();
        var (customer, invoice, _) = await _app.CreateInvoiceWithPdfAsync("Teilzahlung", 1000m);
        var (_, first) = await ImportAsync(400m, customer.Name, $"Rechnung {invoice.Number}, Teil 1", Day.AddDays(-3));

        await AssignAsync(first, "invoice", invoice.Id);
        await AssertBookingAsync(first, MatchState.Matched, invoiceId: invoice.Id);
        await AssertInvoiceAsync(invoice.Id, InvoiceStatus.Open);

        // the rest is the amount the next transfer has to have: it pays the invoice by itself, on its own day
        var (import, second) = await ImportAsync(790m, customer.Name, $"Rechnung {invoice.Number}, Teil 2");
        Assert.Equal(1, import.Matched);
        await AssertBookingAsync(second, MatchState.Matched, invoiceId: invoice.Id);
        await AssertInvoiceAsync(invoice.Id, InvoiceStatus.Paid, paidOn: Day);

        // without one of the two the sum no longer reaches: open again, and the other one stays assigned
        await UnassignAsync(first);
        await AssertBookingAsync(first, MatchState.Open);
        await AssertBookingAsync(second, MatchState.Matched, invoiceId: invoice.Id);
        await AssertInvoiceAsync(invoice.Id, InvoiceStatus.Open);
    }

    [DatabaseFact]
    public async Task Part_payments_of_an_expense_add_up_too()
    {
        await _app.EnsureAdminAsync();
        var expense = await ExpenseAsync(100m);
        var (_, first) = await ImportAsync(-60m, expense.Supplier, "Rate 1", Day.AddDays(-3));
        var (_, second) = await ImportAsync(-40m, expense.Supplier, "Rate 2");

        await AssignAsync(first, "expense", expense.Id);
        await AssertExpenseAsync(expense.Id, ExpenseStatus.Open);
        await AssignAsync(second, "expense", expense.Id);
        await AssertExpenseAsync(expense.Id, ExpenseStatus.Paid, paidOn: Day);

        await UnassignAsync(second);
        await AssertBookingAsync(first, MatchState.Matched, expenseId: expense.Id);
        await AssertExpenseAsync(expense.Id, ExpenseStatus.Open);
    }

    /// <summary>A booking of a stranger without the number is assigned on its page, to an invoice over 1,190.00 €: the message says what became of the invoice.</summary>
    [DatabaseTheory]
    [InlineData("1190.00", true, "Zugeordnet: die Rechnung ist bezahlt.\"")]
    [InlineData("1154.30", true, "Zugeordnet: die Rechnung ist bezahlt. Betrag weicht ab: 35,70 € Abzug (Skonto).\"")]
    [InlineData("1200.00", true, "Zugeordnet: die Rechnung ist bezahlt. Betrag weicht ab: 10,00 € zu viel.\"")]
    [InlineData("10.00", false, "Teilzahlung zugeordnet: noch 1.180,00 € offen.\"")]
    public async Task Assigning_by_hand_pays_the_invoice_only_with_enough_and_says_what_differs(string transferred, bool pays, string message)
    {
        using var client = await SignedInAsync();
        var (_, invoice, _) = await _app.CreateInvoiceWithPdfAsync("Handarbeit", 1000m);
        var (import, booking) = await ImportAsync(Money(transferred), "Jemand", "Überweisung");
        Assert.Equal(0, import.Matched);

        var page = $"/Banking/Transaction?id={booking}";
        var posted = await AppFixture.PostFormAsync(client, page, new Dictionary<string, string> { ["kind"] = "invoice", ["itemId"] = invoice.Id.ToString(CultureInfo.InvariantCulture) }, page + "&handler=Assign");
        Assert.Equal(HttpStatusCode.Redirect, posted.StatusCode);
        Assert.Contains(message, await AppFixture.TextAsync(client, posted.Headers.Location!.ToString()));
        await AssertBookingAsync(booking, MatchState.Matched, invoiceId: invoice.Id);
        await AssertInvoiceAsync(invoice.Id, pays ? InvoiceStatus.Paid : InvoiceStatus.Open, paidOn: pays ? Day : null);

        // and back
        await UnassignAsync(booking);
        await AssertBookingAsync(booking, MatchState.Open);
        await AssertInvoiceAsync(invoice.Id, InvoiceStatus.Open);
    }

    [DatabaseFact]
    public async Task An_overpaid_invoice_stays_paid_while_the_other_bookings_pay_all_of_it()
    {
        await _app.EnsureAdminAsync();
        var (customer, invoice, _) = await _app.CreateInvoiceWithPdfAsync("Doppelt", 1000m);
        var (_, all) = await ImportAsync(1190m, customer.Name, $"Rechnung {invoice.Number}");
        var (_, extra) = await ImportAsync(10m, customer.Name, "Trinkgeld");
        await AssignAsync(extra, "invoice", invoice.Id);

        await UnassignAsync(extra);
        await AssertInvoiceAsync(invoice.Id, InvoiceStatus.Paid, paidOn: Day);
        await UnassignAsync(all);
        await AssertInvoiceAsync(invoice.Id, InvoiceStatus.Open);
    }

    // ------------------------------------------------------------------------------------------------ what a person decided counts

    [DatabaseFact]
    public async Task An_invoice_a_person_marked_as_paid_stays_paid_and_a_cancelled_one_takes_no_booking()
    {
        await _app.EnsureAdminAsync();
        var (_, invoice, _) = await _app.CreateInvoiceWithPdfAsync("Bar", 1000m);
        var (_, booking) = await ImportAsync(10m, "Jemand", "Überweisung");
        await InvoiceAsync(invoice.Id, (invoices, i) => invoices.MarkPaidAsync(i, Day.AddDays(-1)));
        await AssignAsync(booking, "invoice", invoice.Id);
        await AssertInvoiceAsync(invoice.Id, InvoiceStatus.Paid, paidOn: Day.AddDays(-1));

        var (_, cancelled, _) = await _app.CreateInvoiceWithPdfAsync("Storniert", 1000m);
        await InvoiceAsync(cancelled.Id, (invoices, i) => invoices.CancelAsync(i, null));
        var (_, late) = await ImportAsync(1190m, "Jemand", "Überweisung");
        await Assert.ThrowsAsync<InvoiceException>(() => AssignAsync(late, "invoice", cancelled.Id));
        await AssertBookingAsync(late, MatchState.Open);
    }

    [DatabaseFact]
    public async Task A_payment_that_was_taken_back_makes_room_for_the_next_one()
    {
        await _app.EnsureAdminAsync();
        var (customer, invoice, _) = await _app.CreateInvoiceWithPdfAsync("Rücklastschrift", 1000m);
        var (_, returned) = await ImportAsync(1190m, customer.Name, $"Rechnung {invoice.Number}", Day.AddDays(-3));
        await AssertInvoiceAsync(invoice.Id, InvoiceStatus.Paid, paidOn: Day.AddDays(-3));

        // the bank returned it: a person takes the payment back on the page of the invoice, the customer pays again
        await InvoiceAsync(invoice.Id, (invoices, i) => invoices.ReopenAsync(i));
        await AssertBookingAsync(returned, MatchState.Matched, invoiceId: invoice.Id);
        var (import, again) = await ImportAsync(1190m, customer.Name, $"Rechnung {invoice.Number}");

        Assert.Equal(1, import.Matched);
        await AssertBookingAsync(again, MatchState.Matched, invoiceId: invoice.Id);
        await AssertBookingAsync(returned, MatchState.Open);
        await AssertInvoiceAsync(invoice.Id, InvoiceStatus.Paid, paidOn: Day);
    }

    [DatabaseFact]
    public async Task A_discount_a_person_did_not_accept_leaves_its_rest_open()
    {
        await _app.EnsureAdminAsync();
        var (customer, invoice, _) = await _app.CreateInvoiceWithPdfAsync("Kein Skonto", 1000m);
        await ImportAsync(1154.30m, customer.Name, $"Rechnung {invoice.Number} abzgl. Skonto", Day.AddDays(-3));
        await InvoiceAsync(invoice.Id, (invoices, i) => invoices.ReopenAsync(i));

        var (tooLittle, _) = await ImportAsync(35m, customer.Name, $"Rechnung {invoice.Number}");
        Assert.Equal(0, tooLittle.Matched);
        await AssertInvoiceAsync(invoice.Id, InvoiceStatus.Open);

        var (rest, _) = await ImportAsync(35.70m, customer.Name, $"Rechnung {invoice.Number}");
        Assert.Equal(1, rest.Matched);
        await AssertInvoiceAsync(invoice.Id, InvoiceStatus.Paid, paidOn: Day);
    }

    [DatabaseFact]
    public async Task A_part_payment_counts_after_its_account_is_removed_and_is_paid_back_when_the_invoice_is_cancelled()
    {
        await _app.EnsureAdminAsync();
        var (customer, invoice, _) = await _app.CreateInvoiceWithPdfAsync("Altes Konto", 1000m);
        var (first, part) = await ImportAsync(400m, customer.Name, "Anzahlung");
        await AssignAsync(part, "invoice", invoice.Id);
        await _app.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<MbDbContext>();
            db.BankAccount.Remove(await db.BankAccount.FirstAsync(a => a.Id == first.BankAccountId));
            await db.SaveChangesAsync();
        });

        var (rest, _) = await ImportAsync(790m, customer.Name, $"Rechnung {invoice.Number}");
        Assert.Equal(1, rest.Matched);
        await AssertInvoiceAsync(invoice.Id, InvoiceStatus.Paid, paidOn: Day);

        var (_, other, _) = await _app.CreateInvoiceWithPdfAsync("Angezahlt", 1000m);
        var (_, deposit) = await ImportAsync(400m, "Jemand", "Anzahlung");
        await AssignAsync(deposit, "invoice", other.Id);
        var cancellation = await InvoiceAsync(other.Id, (invoices, i) => invoices.CancelAsync(i, null));
        Assert.Contains("erstatten", cancellation.PaymentTerms);
    }

    // ------------------------------------------------------------------------------------------------ two at the same moment

    [DatabaseFact]
    public async Task Two_part_payments_assigned_at_the_same_moment_see_each_other()
    {
        await _app.EnsureAdminAsync();
        var (_, invoice, _) = await _app.CreateInvoiceWithPdfAsync("Gleichzeitig", 1000m);
        var (_, first) = await ImportAsync(400m, "Jemand", "Überweisung");
        var (_, second) = await ImportAsync(790m, "Jemand", "Überweisung");
        await _app.WithScopeAsync(async sp =>
        {
            // one has assigned its booking but not finished; the other knows the invoice from before and has to wait for the first
            var db = sp.GetRequiredService<MbDbContext>();
            await using var transaction = await db.Database.BeginTransactionAsync();
            await sp.GetRequiredService<MatchingService>().AssignAsync(await db.BankTransaction.FirstAsync(t => t.Id == first), "invoice", invoice.Id, automatic: false, 100);
            var other = _app.WithScopeAsync(async sp2 =>
            {
                var db2 = sp2.GetRequiredService<MbDbContext>();
                await db2.Invoice.FirstAsync(i => i.Id == invoice.Id);
                return await sp2.GetRequiredService<MatchingService>().AssignAsync(await db2.BankTransaction.FirstAsync(t => t.Id == second), "invoice", invoice.Id, automatic: false, 100);
            });
            await SomebodyWaitsAsync(db);
            await transaction.CommitAsync();
            Assert.Equal(new Settlement(1190m, 1190m, IsPaid: true), await other);
        });
        await AssertInvoiceAsync(invoice.Id, InvoiceStatus.Paid, paidOn: Day);
    }

    /// <summary>The open invoices are read once for all bookings of a statement: what somebody does with one of them in the meantime counts.</summary>
    [DatabaseTheory]
    [InlineData(InvoiceStatus.Paid)]
    [InlineData(InvoiceStatus.Cancelled)]
    public async Task A_booking_stays_open_when_its_invoice_is_paid_or_cancelled_while_it_is_matched(InvoiceStatus status)
    {
        await _app.EnsureAdminAsync();
        var (customer, invoice, _) = await _app.CreateInvoiceWithPdfAsync("Zwischendurch", 1000m);
        await _app.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<MbDbContext>();
            await using var transaction = await db.Database.BeginTransactionAsync();
            await db.Invoice.Where(i => i.Id == invoice.Id).ExecuteUpdateAsync(s => s.SetProperty(i => i.Status, status));
            var running = ImportAsync(1190m, customer.Name, $"Rechnung {invoice.Number}");
            await SomebodyWaitsAsync(db);
            await transaction.CommitAsync();
            var (import, booking) = await running;
            Assert.Equal(0, import.Matched);
            await AssertBookingAsync(booking, MatchState.Open);
        });
    }

    /// <summary>Until another session waits for the row this one holds.</summary>
    private static async Task SomebodyWaitsAsync(MbDbContext db)
    {
        for (var i = 0; await db.Database.SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM pg_locks WHERE NOT granted").SingleAsync() == 0; i++)
        {
            Assert.True(i < 200, "Nobody waits for the row.");
            await Task.Delay(50);
        }
    }

    // ------------------------------------------------------------------------------------------------ the pages

    [DatabaseFact]
    public async Task A_suggestion_says_what_the_amount_is_off_by_and_the_pages_show_what_was_paid()
    {
        using var client = await SignedInAsync();
        var (customer, invoice, _) = await _app.CreateInvoiceWithPdfAsync("Hinweis", 1000m);
        var (_, little) = await ImportAsync(10m, customer.Name, $"Rechnung {invoice.Number}");
        var (_, much) = await ImportAsync(1200m, customer.Name, $"Rechnung {invoice.Number}");

        var page = await AppFixture.TextAsync(client, $"/Banking/Transaction?id={little}");
        Assert.Contains($"{invoice.Number} · {customer.Name} · 1.190,00 €", page);
        Assert.Contains("Betrag weicht ab: 1.180,00 € zu wenig", page);
        Assert.DoesNotContain("is-high", page); // a clear name and number, but not a sure match
        Assert.Contains("Betrag weicht ab: 10,00 € zu viel", await AppFixture.TextAsync(client, $"/Banking/Transaction?id={much}"));

        await AssignAsync(little, "invoice", invoice.Id);
        Assert.Contains("1.190,00 € · noch 1.180,00 € offen", await AppFixture.TextAsync(client, $"/Banking/Transaction?id={much}"));
        var assigned = await AppFixture.TextAsync(client, $"/Banking/Transaction?id={little}");
        Assert.Contains("1.190,00 € · Offen", assigned);
        Assert.Contains("noch 1.180,00 € offen", assigned);
        var paper = await AppFixture.TextAsync(client, $"/Invoices/Edit?id={invoice.Id}");
        Assert.Contains($"10,00 € am {Day:dd.MM.yyyy}", paper);
        Assert.Contains("noch 1.180,00 € offen", paper);
        Assert.Contains("noch 1.180,00 € offen", await AppFixture.TextAsync(client, $"/Banking?q={invoice.Number}"));

        var expense = await ExpenseAsync(100m);
        var (_, rate) = await ImportAsync(-60m, expense.Supplier, "Rate 1");
        await AssignAsync(rate, "expense", expense.Id);
        var receipt = await AppFixture.TextAsync(client, $"/Expenses/Edit?id={expense.Id}");
        Assert.Contains($"60,00 € bezahlt durch die Buchung vom {Day:dd.MM.yyyy}", receipt);
        Assert.Contains("noch 40,00 € offen", receipt);
    }

    [DatabaseFact]
    public async Task The_difference_is_said_in_english_too()
    {
        await _app.EnsureAdminAsync();
        await _app.CreateUserAsync("english@example.test", "English-Password-2026", UserRole.User);
        await _app.WithScopeAsync(sp => sp.GetRequiredService<MbDbContext>().User.Where(u => u.Email == "english@example.test").ExecuteUpdateAsync(s => s.SetProperty(u => u.Language, "en")));
        using var client = _app.NewClient(language: "en-GB");
        await AppFixture.LoginAsync(client, "english@example.test", "English-Password-2026");
        var (customer, invoice, _) = await _app.CreateInvoiceWithPdfAsync("English", 1000m);
        var (_, booking) = await ImportAsync(10m, customer.Name, $"Rechnung {invoice.Number}");
        Assert.Contains("Amount differs: 1,180.00 € too little", await AppFixture.TextAsync(client, $"/Banking/Transaction?id={booking}"));

        await AssignAsync(booking, "invoice", invoice.Id);
        Assert.Contains("1,180.00 € still open", await AppFixture.TextAsync(client, $"/Banking/Transaction?id={booking}"));
        Assert.Contains("Paid, amount differs", await AppFixture.TextAsync(client, "/Banking"));
    }

    // ------------------------------------------------------------------------------------------------ what earlier versions left

    /// <summary>
    /// Earlier versions marked an invoice as paid whatever came in. The list of the page (filter) and scripts/check-bank-matches.sql find these and only these;
    /// the script changes nothing. Taking the assignment back corrects one.
    /// </summary>
    [DatabaseFact]
    public async Task What_was_marked_as_paid_with_another_amount_is_listed()
    {
        using var client = await SignedInAsync();
        var (customer, wrong, _) = await _app.CreateInvoiceWithPdfAsync("Prüfliste", 1000m);
        var (_, booking) = await ImportAsync(10m, customer.Name, $"Rechnung {wrong.Number}");
        await _app.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<MbDbContext>();
            await db.BankTransaction.Where(t => t.Id == booking).ExecuteUpdateAsync(s => s.SetProperty(t => t.State, MatchState.Matched)
                .SetProperty(t => t.InvoiceId, wrong.Id).SetProperty(t => t.MatchedAutomatically, true).SetProperty(t => t.MatchScore, 85));
            await db.Invoice.Where(i => i.Id == wrong.Id).ExecuteUpdateAsync(s => s.SetProperty(i => i.Status, InvoiceStatus.Paid).SetProperty(i => i.PaidDate, Day));
        });
        var expense = await ExpenseAsync(100m);
        var (_, over) = await ImportAsync(-103m, "Jemand", $"Rechnung {expense.SupplierInvoiceNumber}");
        await AssignAsync(over, "expense", expense.Id);

        // paid with its amount, and open with a part of it: neither is one to check
        var (right, exact, _) = await _app.CreateInvoiceWithPdfAsync("Richtig", 1000m);
        await ImportAsync(1190m, right.Name, $"Rechnung {exact.Number}");
        var (_, partly, _) = await _app.CreateInvoiceWithPdfAsync("Teilweise", 1000m);
        var (_, part) = await ImportAsync(400m, "Jemand", $"Rechnung {partly.Number}");
        await AssignAsync(part, "invoice", partly.Id);

        async Task<string> ListAsync(string? number) => await AppFixture.TextAsync(client, $"/Banking?status=differs&q={number}");
        Assert.Contains("1.180,00 € zu wenig", await ListAsync(wrong.Number));
        Assert.Contains("3,00 € zu viel", await ListAsync(expense.SupplierInvoiceNumber));
        Assert.DoesNotContain($"Rechnung {exact.Number}", await ListAsync(exact.Number));
        Assert.DoesNotContain($"Rechnung {partly.Number}", await ListAsync(partly.Number));

        var rows = await CheckListAsync();
        Assert.Equal(("TOO LITTLE", -1180m, true), rows[wrong.Number!]);
        Assert.Equal(("too much", 3m, false), rows[expense.Number]);
        Assert.DoesNotContain(exact.Number!, rows.Keys);
        Assert.DoesNotContain(partly.Number!, rows.Keys);
        await AssertInvoiceAsync(wrong.Id, InvoiceStatus.Paid, paidOn: Day);

        await UnassignAsync(booking);
        await AssertInvoiceAsync(wrong.Id, InvoiceStatus.Open);
        Assert.DoesNotContain(wrong.Number!, (await CheckListAsync()).Keys);
    }

    /// <summary>Runs scripts/check-bank-matches.sql the way psql does; by number: the finding, the difference, assigned automatically.</summary>
    private async Task<Dictionary<string, (string Finding, decimal Difference, bool Automatic)>> CheckListAsync()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(dir!.FullName, "MatBill.slnx")))
        {
            dir = dir.Parent;
        }

        var database = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable(AppFixture.Variable)) { Database = _app.DatabaseName, Pooling = false };
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(await File.ReadAllTextAsync(Path.Combine(dir.FullName, "scripts", "check-bank-matches.sql")), connection);
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new Dictionary<string, (string, decimal, bool)>();
        while (await reader.ReadAsync())
        {
            rows.Add(reader.GetString(reader.GetOrdinal("number")), (reader.GetString(reader.GetOrdinal("finding")), reader.GetDecimal(reader.GetOrdinal("difference")), reader.GetBoolean(reader.GetOrdinal("automatic"))));
        }

        return rows;
    }

    // ------------------------------------------------------------------------------------------------ helpers

    private async Task<HttpClient> SignedInAsync()
    {
        await _app.EnsureAdminAsync();
        var client = _app.NewClient();
        await AppFixture.LoginAsync(client, "admin@example.com", "Start12345");
        return client;
    }

    /// <summary>What a person does with an issued invoice on its page.</summary>
    private Task<T> InvoiceAsync<T>(long id, Func<InvoiceService, Invoice, Task<T>> action) => _app.WithScopeAsync(async sp =>
    {
        var invoices = sp.GetRequiredService<InvoiceService>();
        return await action(invoices, (await invoices.FindAsync(id))!);
    });

    private Task InvoiceAsync(long id, Func<InvoiceService, Invoice, Task> action) => InvoiceAsync(id, async (invoices, invoice) =>
    {
        await action(invoices, invoice);
        return true;
    });

    private static decimal Money(string amount) => decimal.Parse(amount, CultureInfo.InvariantCulture);

    /// <summary>A booking comes in with a statement of an account of its own; the automatic matching runs as it does for every import.</summary>
    private Task<(BankImport Import, long Booking)> ImportAsync(decimal amount, string name, string purpose, DateOnly? day = null) => _app.WithScopeAsync(async sp =>
    {
        var db = sp.GetRequiredService<MbDbContext>();
        var account = new BankAccount { Name = "Test " + Guid.NewGuid().ToString("N")[..6] };
        db.BankAccount.Add(account);
        await db.SaveChangesAsync();
        var import = await sp.GetRequiredService<BankingService>().ImportAsync(account, [new StatementLine(day ?? Day, null, amount, "EUR", name, null, purpose)], "CSV", "test.csv", null);
        return (import, await db.BankTransaction.Where(t => t.BankAccountId == account.Id).Select(t => t.Id).SingleAsync());
    });

    private Task<Expense> ExpenseAsync(decimal gross) => _app.WithScopeAsync(async sp =>
    {
        var db = sp.GetRequiredService<MbDbContext>();
        var mark = Guid.NewGuid().ToString("N")[..8];
        var expense = new Expense { Number = "BE-" + mark, ExpenseDate = Day.AddDays(-5), Supplier = "Lieferant " + mark, SupplierInvoiceNumber = "L-" + mark, NetAmount = gross, GrossAmount = gross, TaxRate = 0 };
        db.Expense.Add(expense);
        await db.SaveChangesAsync();
        return expense;
    });

    private Task AssignAsync(long booking, string kind, long itemId) => _app.WithScopeAsync(async sp =>
    {
        var t = await sp.GetRequiredService<MbDbContext>().BankTransaction.FirstAsync(x => x.Id == booking);
        await sp.GetRequiredService<MatchingService>().AssignAsync(t, kind, itemId, automatic: false, 100);
    });

    private Task UnassignAsync(long booking) => _app.WithScopeAsync(async sp =>
    {
        var t = await sp.GetRequiredService<MbDbContext>().BankTransaction.FirstAsync(x => x.Id == booking);
        await sp.GetRequiredService<MatchingService>().UnassignAsync(t);
    });

    private Task AssertInvoiceAsync(long id, InvoiceStatus status, DateOnly? paidOn = null) => _app.WithScopeAsync(async sp =>
    {
        var invoice = await sp.GetRequiredService<MbDbContext>().Invoice.AsNoTracking().FirstAsync(i => i.Id == id);
        Assert.Equal((status, paidOn), (invoice.Status, invoice.PaidDate));
    });

    private Task AssertExpenseAsync(long id, ExpenseStatus status, DateOnly? paidOn = null) => _app.WithScopeAsync(async sp =>
    {
        var expense = await sp.GetRequiredService<MbDbContext>().Expense.AsNoTracking().FirstAsync(e => e.Id == id);
        Assert.Equal((status, paidOn), (expense.Status, expense.PaidDate));
    });

    private Task AssertBookingAsync(long id, MatchState state, long? invoiceId = null, long? expenseId = null) => _app.WithScopeAsync(async sp =>
    {
        var t = await sp.GetRequiredService<MbDbContext>().BankTransaction.AsNoTracking().FirstAsync(x => x.Id == id);
        Assert.Equal((state, invoiceId, expenseId), (t.State, t.InvoiceId, t.ExpenseId));
    });
}
