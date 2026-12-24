using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using MatBill.Data;
using MatBill.Data.Entities;
using MatBill.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MatBill.Tests.Integration;

/// <summary>
/// The tables for evaluations (docs/DATA-API.md, /api/provides/data.tables): the sign-in with its own right, pages without gaps or doubles, what changed and what is gone,
/// what is left out, and that the revenue is the one MatBill shows itself.
/// </summary>
[Collection(IntegrationCollection.Name)]
public sealed class DataApiTests : IClassFixture<AppFixture>
{
    private const string Root = "/api/provides/data.tables";
    private readonly AppFixture _app;

    public DataApiTests(AppFixture app) => _app = app;

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response)
        => JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    private async Task<HttpClient> AdminAsync(string email = "admin@example.com")
    {
        await _app.EnsureAdminAsync();
        var admin = _app.NewClient();
        await AppFixture.LoginAsync(admin, email, "Start12345");
        return admin;
    }

    /// <summary>Signs a MatBi in the way a person does and gives a client with its key.</summary>
    private async Task<HttpClient> ConnectAsync(HttpClient admin, string place, string language = "de-DE", string root = Root + "/device", string app = "matbi")
    {
        var http = _app.NewClient(language: language);
        var started = await JsonAsync(await http.PostAsJsonAsync(root + "/start", new { client = app, deviceName = place }));
        var code = started.GetProperty("userCode").GetString()!;
        await AppFixture.PostFormAsync(admin, "/Admin/Api/Link?code=" + code, new Dictionary<string, string> { ["Code"] = code }, "/Admin/Api/Link?handler=Allow");
        var granted = await JsonAsync(await http.PostAsJsonAsync(root + "/poll", new { deviceCode = started.GetProperty("deviceCode").GetString() }));
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", granted.GetProperty("token").GetString());
        return http;
    }

    /// <summary>What MatBi has: rows by their key, kept up to date the way the contract says.</summary>
    private sealed class Copy(HttpClient http, string table, string key, string group, int take)
    {
        public Dictionary<string, Dictionary<string, JsonElement>> Rows { get; } = [];

        public string? State { get; private set; }

        public int Pages { get; private set; }

        public int Got { get; private set; }

        public async Task LoadAsync()
        {
            var (since, cursor, fresh, gone) = (State, (string?)null, new List<Dictionary<string, JsonElement>>(), new HashSet<string>());
            (Pages, Got) = (0, 0);
            JsonElement page;
            do
            {
                page = await JsonAsync(await http.GetAsync($"{Root}/v1/tables/{table}/rows?take={take}{(since is null ? "" : "&since=" + since)}{(cursor is null ? "" : "&cursor=" + cursor)}"));
                var columns = page.GetProperty("columns").EnumerateArray().Select(c => c.GetString()!).ToList();
                fresh.AddRange(page.GetProperty("rows").EnumerateArray().Select(r => r.EnumerateArray().Select((v, i) => (columns[i], v)).ToDictionary(x => x.Item1, x => x.v)));
                gone.UnionWith(page.GetProperty("gone").EnumerateArray().Select(g => g.ToString()));
                State = Pages++ == 0 ? page.GetProperty("state").GetString() : State;
                cursor = page.GetProperty("next").GetString();
            }
            while (cursor is not null);
            Got = fresh.Count;
            Assert.Equal(fresh.Count, fresh.Select(r => r[key].ToString()).Distinct().Count()); // nothing twice
            if (since is null)
            {
                Rows.Clear();
            }

            gone.UnionWith(fresh.Select(r => r[group].ToString()));
            foreach (var old in Rows.Where(r => gone.Contains(r.Value[group].ToString())).Select(r => r.Key).ToList())
            {
                Rows.Remove(old);
            }

            fresh.ForEach(r => Rows.Add(r[key].ToString(), r));
            Assert.Equal(page.GetProperty("total").GetInt64(), Rows.Count);
        }

        public decimal Sum(string column, string? only = null)
            => Rows.Values.Where(r => only is null || r[only].GetBoolean()).Sum(r => decimal.Parse(r[column].GetString()!, CultureInfo.InvariantCulture));
    }

    /// <summary>Makes the changes old enough that they count as before the last run.</summary>
    private Task AgeAsync() => _app.WithScopeAsync(async sp =>
    {
        var db = sp.GetRequiredService<MbDbContext>();
        foreach (var table in new[] { "Invoice", "Customer", "Product", "Expense", "BankTransaction" })
        {
#pragma warning disable EF1002 // the names of our own tables
            await db.Database.ExecuteSqlRawAsync($"UPDATE \"{table}\" SET \"UpdateDate\" = \"UpdateDate\" - interval '10 minutes'");
#pragma warning restore EF1002
        }
    });

    [DatabaseFact]
    public async Task The_key_reads_the_tables_and_nothing_else_and_ends_with_the_administrator()
    {
        using var admin = await AdminAsync();
        using var anonymous = _app.NewClient();
        var info = await JsonAsync(await anonymous.GetAsync(Root + "/info"));
        Assert.Equal(("data.tables", 1, "matbill"), (info.GetProperty("contract").GetString(), info.GetProperty("versions")[0].GetInt32(), info.GetProperty("app").GetProperty("id").GetString()));
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(Root + "/v1/schema")).StatusCode);

        // the page says what is asked for
        var place = "bi.example.com #1 · Verkauf";
        var started = await JsonAsync(await anonymous.PostAsJsonAsync(Root + "/device/start", new { client = "matbi", deviceName = place }));
        var page = await AppFixture.TextAsync(admin, "/Admin/Api/Link?code=" + started.GetProperty("userCode").GetString());
        Assert.Contains("MatBi erlauben?", page);
        Assert.Contains("nichts ändern", page);
        Assert.DoesNotContain("alles lesen und ändern", page);

        using var bi = await ConnectAsync(admin, place);
        Assert.Equal("Test Admin", (await JsonAsync(await bi.GetAsync(Root + "/v1/schema"))).GetProperty("account").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, (await bi.GetAsync("/api/app/v1/info")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await bi.GetAsync("/api/v1/invoice-requests?reference=x")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await bi.GetAsync(Root + "/v1/tables/User/rows")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await bi.GetAsync(Root + "/v1/tables/invoices/rows?cursor=1.2.3")).StatusCode);

        // the key of a program reads no tables, and a device code of one way is worth nothing on the other
        using var program = await ConnectAsync(admin, "PC-DATA", root: "/api/app/v1/device", app: "thixbill");
        Assert.Equal(HttpStatusCode.OK, (await program.GetAsync("/api/app/v1/info")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await program.GetAsync(Root + "/v1/schema")).StatusCode);
        var crossed = await JsonAsync(await anonymous.PostAsJsonAsync(Root + "/device/start", new { client = "matbi", deviceName = "x" }));
        Assert.Equal("expired_token", (await JsonAsync(await anonymous.PostAsJsonAsync("/api/app/v1/device/poll", new { deviceCode = crossed.GetProperty("deviceCode").GetString() }))).GetProperty("error").GetString());

        // given back by the app
        using var second = await ConnectAsync(admin, "other place");
        Assert.Equal(HttpStatusCode.NoContent, (await second.DeleteAsync(Root + "/v1/access")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await second.GetAsync(Root + "/v1/schema")).StatusCode);

        // revoked under Einstellungen › API
        using var third = await ConnectAsync(admin, "third place");
        var id = await _app.WithScopeAsync(sp => sp.GetRequiredService<MbDbContext>().ApiClient.Where(c => c.DeviceName == "third place").Select(c => c.Id).SingleAsync());
        Assert.Contains("Darf nur Daten für Auswertungen lesen", await AppFixture.TextAsync(admin, "/Admin/Api/Edit?id=" + id));
        await AppFixture.PostFormAsync(admin, "/Admin/Api/Edit?id=" + id, new Dictionary<string, string>(), $"/Admin/Api/Edit?handler=Revoke&id={id}");
        Assert.Equal(HttpStatusCode.Unauthorized, (await third.GetAsync(Root + "/v1/schema")).StatusCode);

        // the person who allowed it is no administrator any more
        var email = $"chef-{Guid.NewGuid():N}"[..14] + "@example.com";
        await _app.CreateUserAsync(email, "Start12345", UserRole.Admin);
        using var boss = await AdminAsync(email);
        using var fourth = await ConnectAsync(boss, "fourth place");
        Assert.Equal(HttpStatusCode.OK, (await fourth.GetAsync(Root + "/v1/schema")).StatusCode);
        await _app.WithScopeAsync(sp => sp.GetRequiredService<MbDbContext>().User.Where(u => u.Email == email).ExecuteUpdateAsync(s => s.SetProperty(u => u.Role, UserRole.User)));
        Assert.Equal(HttpStatusCode.Unauthorized, (await fourth.GetAsync(Root + "/v1/schema")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await bi.GetAsync(Root + "/v1/schema")).StatusCode);
    }

    [DatabaseFact]
    public async Task The_schema_fits_together_and_the_rows_fit_the_schema()
    {
        using var admin = await AdminAsync();
        await SampleAsync();
        foreach (var (language, invoices, status) in new[] { ("de-DE", "Rechnungen", "Bezahlt"), ("en-US", "Invoices", "Paid") })
        {
            using var bi = await ConnectAsync(admin, "schema " + language, language);
            var schema = await JsonAsync(await bi.GetAsync(Root + "/v1/schema"));
            var tables = schema.GetProperty("tables").EnumerateArray().ToDictionary(t => t.GetProperty("name").GetString()!);
            Assert.Equal(invoices, tables["invoices"].GetProperty("label").GetString());
            var columns = tables.ToDictionary(t => t.Key, t => t.Value.GetProperty("columns").EnumerateArray().ToDictionary(c => c.GetProperty("name").GetString()!, c => c.GetProperty("type").GetString()!));
            Assert.All(tables.Values.SelectMany(t => t.GetProperty("columns").EnumerateArray()).Concat(tables.Values), x => Assert.DoesNotContain("Data.", x.GetProperty("label").GetString()));
            var paths = columns.SelectMany(t => t.Value.Keys.Select(c => t.Key + "." + c)).ToHashSet();
            var measures = schema.GetProperty("measures").EnumerateArray().Select(m => m.GetProperty("id").GetString()!).ToHashSet();
            Assert.All(schema.GetProperty("relationships").EnumerateArray(), r => Assert.True(paths.Contains(r.GetProperty("from").GetString()!) && paths.Contains(r.GetProperty("to").GetString()!)));
            Assert.All(schema.GetProperty("measures").EnumerateArray().Where(m => m.TryGetProperty("column", out _)), m => Assert.Contains($"{m.GetProperty("table")}.{m.GetProperty("column")}", paths));
            foreach (var tile in schema.GetProperty("dashboards")[0].GetProperty("tiles").EnumerateArray())
            {
                Assert.All(tile.GetProperty("measures").EnumerateArray(), m => Assert.Contains(m.GetString()!, measures));
                Assert.All(tile.TryGetProperty("rows", out var by) ? by.EnumerateArray().ToList() : [], r => Assert.Contains(r.GetProperty("column").GetString()!, paths));
                Assert.DoesNotContain("Data.", tile.GetProperty("title").GetString());
            }

            foreach (var (table, known) in columns)
            {
                var page = await JsonAsync(await bi.GetAsync($"{Root}/v1/tables/{table}/rows"));
                Assert.Equal(known.Keys, page.GetProperty("columns").EnumerateArray().Select(c => c.GetString()!));
                Assert.NotEmpty(page.GetProperty("rows").EnumerateArray());
                foreach (var row in page.GetProperty("rows").EnumerateArray())
                {
                    Assert.All(row.EnumerateArray().Zip(known.Values), x => Assert.True(x.First.ValueKind == JsonValueKind.Null || x.Second switch
                    {
                        "whole" => x.First.TryGetInt64(out _),
                        "yesno" => x.First.ValueKind is JsonValueKind.True or JsonValueKind.False,
                        "decimal" => x.First.ValueKind == JsonValueKind.String && decimal.TryParse(x.First.GetString(), NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _),
                        "date" => DateOnly.TryParseExact(x.First.GetString(), "yyyy-MM-dd", out _),
                        _ => x.First.ValueKind == JsonValueKind.String,
                    }, $"{table}: {x.First} is no {x.Second}"));
                }
            }

            var words = await bi.GetStringAsync(Root + "/v1/tables/invoices/rows");
            Assert.Contains(status, words);

            // what stays here
            var all = string.Concat(await Task.WhenAll(columns.Keys.Select(t => bi.GetStringAsync($"{Root}/v1/tables/{t}/rows"))));
            foreach (var secret in new[] { "GEHEIM-NOTIZ", "DE89370400440532013000", "DE123456789", "geheim@kunde.example", "Geheimgasse", "GEHEIM-ZWECK", "GEHEIM-GRUND" })
            {
                Assert.DoesNotContain(secret, all, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    [DatabaseFact]
    public async Task The_revenue_is_the_one_matbill_shows()
    {
        using var admin = await AdminAsync();
        await SampleAsync();
        using var bi = await ConnectAsync(admin, "revenue");
        var invoices = new Copy(bi, "invoices", "id", "id", 4);
        var lines = new Copy(bi, "invoiceLines", "id", "invoiceId", 3);
        var expenses = new Copy(bi, "expenses", "id", "id", 100);
        await invoices.LoadAsync();
        await lines.LoadAsync();
        await expenses.LoadAsync();

        var overview = await _app.WithScopeAsync(async sp =>
        {
            var page = ActivatorUtilities.CreateInstance<MatBill.Pages.IndexModel>(sp);
            page.PageContext = new()
            {
                HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext { RequestServices = sp },
                ViewData = new(new Microsoft.AspNetCore.Mvc.ModelBinding.EmptyModelMetadataProvider(), new Microsoft.AspNetCore.Mvc.ModelBinding.ModelStateDictionary()),
            };
            await page.OnGetAsync();
            return page;
        });
        var year = overview.Today.Year.ToString(CultureInfo.InvariantCulture);
        var thisYear = invoices.Rows.Values.Where(r => r["issued"].GetBoolean() && r["date"].GetString()!.StartsWith(year, StringComparison.Ordinal)).ToList();
        Assert.NotEqual(0, overview.RevenueThisYear);
        Assert.Equal(overview.RevenueThisYear, thisYear.Sum(r => decimal.Parse(r["net"].GetString()!, CultureInfo.InvariantCulture)));
        Assert.Contains(overview.RevenueThisYear.ToString("N2", CultureInfo.GetCultureInfo("de")), await AppFixture.TextAsync(admin, "/"));
        Assert.Equal(overview.Open, invoices.Sum("gross", "open"));
        Assert.Equal(overview.ExpensesThisYear, expenses.Rows.Values.Where(r => r["date"].GetString()!.StartsWith(year, StringComparison.Ordinal)).Sum(r => decimal.Parse(r["net"].GetString()!, CultureInfo.InvariantCulture)));
        Assert.Equal(invoices.Sum("net", "issued"), lines.Sum("net", "issued")); // by product it is the same money

        // each customer as its page shows it: gross, this year
        var customers = thisYear.GroupBy(r => r["customerId"].GetInt64()).ToList();
        Assert.True(customers.Count > 2);
        foreach (var customer in customers)
        {
            var gross = customer.Sum(r => decimal.Parse(r["gross"].GetString()!, CultureInfo.InvariantCulture));
            Assert.Contains(gross.ToString("N2", CultureInfo.GetCultureInfo("de")), await AppFixture.TextAsync(admin, "/Customers/Edit?id=" + customer.Key));
        }

        // a draft and a cancelled pair are marked, and the pair is worth nothing together
        Assert.Contains(invoices.Rows.Values, r => !r["issued"].GetBoolean() && r["number"].ValueKind == JsonValueKind.Null);
        var cancelled = invoices.Rows.Values.First(r => r["cancelled"].GetBoolean());
        var back = invoices.Rows.Values.Single(r => r["kind"].GetString() == "Stornorechnung" && r["net"].GetString() == "-" + cancelled["net"].GetString());
        Assert.True(back["issued"].GetBoolean() && !back["open"].GetBoolean() && !cancelled["open"].GetBoolean());
    }

    [DatabaseFact]
    public async Task Changes_come_once_and_what_is_gone_is_named()
    {
        using var admin = await AdminAsync();
        await SampleAsync();
        using var bi = await ConnectAsync(admin, "changes");
        Copy[] copies = [new(bi, "customers", "id", "id", 2), new(bi, "invoices", "id", "id", 3), new(bi, "invoiceLines", "id", "invoiceId", 2), new(bi, "payments", "id", "id", 1), new(bi, "expenses", "id", "id", 2), new(bi, "products", "id", "id", 2)];
        await AgeAsync();
        async Task LoadAsync()
        {
            foreach (var copy in copies)
            {
                await copy.LoadAsync();
            }
        }

        await LoadAsync();
        Assert.All(copies, c => Assert.True(c.Got > 0 && c.Pages > 1));
        await LoadAsync();
        Assert.All(copies, c => Assert.Equal((0, 1), (c.Got, c.Pages))); // nothing has changed

        // a draft loses one position and gets another amount, a customer goes, a draft goes, a booking goes back
        var (draft, gone, booking) = await _app.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<MbDbContext>();
            var service = sp.GetRequiredService<InvoiceService>();
            var invoice = await db.Invoice.Include(i => i.Lines).FirstAsync(i => i.Status == InvoiceStatus.Draft && i.Lines.Count == 2);
            db.InvoiceLine.Remove(invoice.Lines[1]);
            invoice.Lines.RemoveAt(1);
            invoice.Lines[0].Quantity = 0.125m;
            InvoiceService.Recalculate(invoice);
            var other = service.NewDraft();
            other.Lines.Add(new InvoiceLine { Position = 1, Name = "Kurz", UnitPrice = 1 });
            db.Invoice.Add(other);
            db.Customer.Remove(await db.Customer.FirstAsync(c => c.Name == "Ohne Rechnung"));
            await db.SaveChangesAsync();
            var paid = await db.BankTransaction.FirstAsync(t => t.InvoiceId != null);
            await sp.GetRequiredService<MatchingService>().UnassignAsync(paid);
            return (invoice.Id, other.Id, paid.Id);
        });
        await LoadAsync();
        var (invoices, lines, payments) = (copies[1], copies[2], copies[3]);
        Assert.Single(lines.Rows.Values, r => r["invoiceId"].GetInt64() == draft);
        Assert.Equal("0.125", lines.Rows.Values.Single(r => r["invoiceId"].GetInt64() == draft)["quantity"].GetString());
        Assert.Contains(gone.ToString(CultureInfo.InvariantCulture), invoices.Rows.Keys);
        Assert.DoesNotContain("b" + booking.ToString(CultureInfo.InvariantCulture), payments.Rows.Keys);
        Assert.DoesNotContain(copies[0].Rows.Values, r => r["name"].GetString() == "Ohne Rechnung");

        // the new draft goes again, with its position
        await _app.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<MbDbContext>();
            db.Invoice.Remove(await db.Invoice.SingleAsync(i => i.Id == gone));
            await db.SaveChangesAsync();
        });
        await LoadAsync();
        Assert.DoesNotContain(gone.ToString(CultureInfo.InvariantCulture), invoices.Rows.Keys);
        Assert.DoesNotContain(lines.Rows.Values, r => r["invoiceId"].GetInt64() == gone);

        // paid by hand, then the booking arrives: the money counts once
        var open = await _app.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<MbDbContext>();
            var invoice = await db.Invoice.SingleAsync(i => i.Status == InvoiceStatus.Open && i.RecipientName == "Studio Süd");
            invoice.Status = InvoiceStatus.Paid;
            invoice.PaidDate = invoice.InvoiceDate;
            await db.SaveChangesAsync();
            return invoice;
        });
        await LoadAsync();
        Assert.Equal(open.GrossTotal.ToString("0.00", CultureInfo.InvariantCulture), payments.Rows[FormattableString.Invariant($"i{open.Id}")]["amount"].GetString());
        await _app.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<MbDbContext>();
            var transaction = await db.BankTransaction.SingleAsync(t => t.Id == booking);
            (transaction.InvoiceId, transaction.State) = (open.Id, MatchState.Matched);
            await db.SaveChangesAsync();
        });
        await LoadAsync();
        Assert.DoesNotContain(FormattableString.Invariant($"i{open.Id}"), payments.Rows.Keys);
        Assert.Contains(FormattableString.Invariant($"b{booking}"), payments.Rows.Keys);

        // a state from another time gives everything again and says so
        var strange = await JsonAsync(await bi.GetAsync(Root + "/v1/tables/invoices/rows?since=9999999999999999999"));
        Assert.True(strange.GetProperty("full").GetBoolean());
        Assert.Equal(invoices.Rows.Count, strange.GetProperty("rows").GetArrayLength());
    }

    private static readonly SemaphoreSlim Once = new(1);

    /// <summary>The sample data of MatBill, and beside it what must not get out.</summary>
    private async Task SampleAsync()
    {
        await Once.WaitAsync();
        try
        {
            await _app.WithScopeAsync(async sp =>
            {
                var db = sp.GetRequiredService<MbDbContext>();
                if (await db.Customer.IgnoreQueryFilters().AnyAsync())
                {
                    return;
                }

                Assert.True(await sp.GetRequiredService<DemoData>().CreateAsync((await db.User.FirstAsync()).Id));
                var (numbers, service) = (sp.GetRequiredService<NumberService>(), sp.GetRequiredService<InvoiceService>());
                async Task<Customer> CustomerAsync(string name)
                {
                    var customer = new Customer
                    {
                        Number = await numbers.NextCustomerNumberAsync(service.Today), Name = name, Street = "Geheimgasse 1", PostalCode = "12345", City = "Stadt", Email = "geheim@kunde.example", VatId = "DE123456789", Note = "GEHEIM-NOTIZ",
                    };
                    db.Customer.Add(customer);
                    await db.SaveChangesAsync();
                    return customer;
                }

                await CustomerAsync("Ohne Rechnung");
                var south = await CustomerAsync("Studio Süd");
                foreach (var issue in new[] { true, false })
                {
                    var invoice = service.NewDraft(south);
                    invoice.IntroText = "GEHEIM-NOTIZ";
                    invoice.Lines.Add(new InvoiceLine { Position = 1, Name = "Druck", Quantity = 3.333m, UnitPrice = 0.0125m, TaxRate = 7, Description = "GEHEIM-NOTIZ" });
                    invoice.Lines.Add(new InvoiceLine { Position = 2, Name = "Satz", Quantity = 1.5m, UnitPrice = 99.99m, TaxRate = 19 });
                    InvoiceService.Recalculate(invoice);
                    db.Invoice.Add(invoice);
                    await db.SaveChangesAsync();
                    if (issue)
                    {
                        await service.IssueAsync(invoice);
                    }
                }

                foreach (var expense in await db.Expense.ToListAsync())
                {
                    (expense.Note, expense.SupplierIban) = ("GEHEIM-NOTIZ", "DE89370400440532013000");
                }

                foreach (var booking in await db.BankTransaction.ToListAsync())
                {
                    (booking.Purpose, booking.CounterpartyIban) = ("GEHEIM-ZWECK", "DE89370400440532013000");
                }

                foreach (var cancelled in await db.Invoice.Where(i => i.CancelReason != null).ToListAsync())
                {
                    cancelled.CancelReason = "GEHEIM-GRUND";
                }

                await db.SaveChangesAsync();
            });
        }
        finally
        {
            Once.Release();
        }
    }
}
