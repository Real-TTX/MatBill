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
/// The app API (/api/app/v1, docs/APP-API.md): ThixBill opens MatBill as its library. Keys and the right to use it, records made by a PUT with the id
/// of the app, the revision and its conflict, the change feed with deletions, and the life of documents through the services of the interface: issue
/// with the stored PDF, payment (no part payments), cancellation, quote → invoice, an expense with its receipt, a series.
/// </summary>
[Collection(IntegrationCollection.Name)]
public sealed class AppApiTests : IClassFixture<AppFixture>
{
    private readonly AppFixture _app;

    public AppApiTests(AppFixture app) => _app = app;

    private async Task<(ApiClient Client, string Key)> ClientAsync(bool canUseApp = true)
    {
        await _app.EnsureAdminAsync();
        return await _app.WithScopeAsync(sp => sp.GetRequiredService<ApiClientService>()
            .CreateAsync("ThixBill " + Guid.NewGuid().ToString("N")[..6], canCreate: false, canRead: false, canIssue: false, numberPattern: null, canUseApp: canUseApp));
    }

    private async Task<HttpClient> AppAsync()
    {
        var (_, key) = await ClientAsync();
        return Api(key);
    }

    private HttpClient Api(string? key)
    {
        var http = _app.NewClient();
        if (key is not null)
        {
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        }

        return http;
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        return JsonDocument.Parse(text).RootElement;
    }

    private static async Task<JsonElement> OkAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}: {text}");
        return JsonDocument.Parse(text).RootElement;
    }

    private static string Error(JsonElement body) => body.GetProperty("error").GetString()!;

    private static object Customer(string name, long revision = 0, string street = "Hauptstr. 1") => new
    {
        number = "SOLL-IGNORIERT-WERDEN",
        kind = "Company",
        name,
        contactName = "Frau Keller",
        email = "kunde@example.test",
        street,
        postalCode = "12345",
        city = "Berlin",
        country = "Deutschland",
        vatId = "DE123456789",
        paymentTermDays = 10,
        revision,
    };

    private static object Invoice(Guid? customerId, string recipient, long revision = 0, decimal price = 100m, string type = "Invoice", Guid? productId = null, string lineName = "Beratung") => new
    {
        type,
        customerId,
        recipient = new { name = recipient, street = "Hauptstr. 1", postalCode = "12345", city = "Berlin" },
        title = type == "Quote" ? "Angebot" : "Rechnung",
        date = "2026-12-01",
        validUntil = type == "Quote" ? "2026-12-31" : null,
        paymentTermDays = 14,
        buyerReference = "PO-4711",
        lines = new object[]
        {
            new { productId, name = lineName, description = "Workshop", quantity = 1.5m, unit = "Stunde", unitPrice = price, taxRate = 19m },
            new { name = "Material", quantity = 2m, unit = "Stück", unitPrice = 1.2m, taxRate = 7m },
        },
        revision,
    };

    private async Task<JsonElement> PutAsync(HttpClient http, string path, object body) => await OkAsync(await http.PutAsJsonAsync(path, body));

    [DatabaseFact]
    public async Task Only_a_key_with_the_right_of_the_app_is_answered()
    {
        using (var none = Api(null))
        {
            var response = await none.GetAsync("/api/app/v1/info");
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.Equal("invalid_key", Error(await JsonAsync(response)));
        }

        var (_, plain) = await ClientAsync(canUseApp: false);
        using (var other = Api(plain))
        {
            var response = await other.GetAsync("/api/app/v1/info");
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.Equal("app_not_allowed", Error(await JsonAsync(response)));
        }

        var (client, key) = await ClientAsync();
        using var http = Api(key);
        var info = await OkAsync(await http.GetAsync("/api/app/v1/info"));
        Assert.Equal("MatBill", info.GetProperty("server").GetString());
        Assert.Equal(client.Name, info.GetProperty("client").GetString());
        Assert.Equal("no-store", (await http.GetAsync("/api/app/v1/info")).Headers.CacheControl?.ToString());

        // the app right is not a right of /api/v1, and anything unknown is a JSON 404
        Assert.Equal(HttpStatusCode.Forbidden, (await http.GetAsync("/api/v1/invoice-requests?reference=x")).StatusCode);
        var unknown = await http.GetAsync("/api/app/v1/nothing");
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal("not_found", Error(await JsonAsync(unknown)));

        var company = await OkAsync(await http.GetAsync("/api/app/v1/company"));
        Assert.True(company.TryGetProperty("invoiceNumberPattern", out _));
        Assert.Equal(JsonValueKind.Array, company.GetProperty("expenseCategories").ValueKind);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/api/app/v1/company/logo")).StatusCode);
    }

    [DatabaseFact]
    public async Task A_put_with_the_id_of_the_app_creates_and_an_old_revision_is_a_conflict()
    {
        using var http = await AppAsync();
        var id = Guid.NewGuid();
        var created = await PutAsync(http, $"/api/app/v1/customers/{id}", Customer("Nordlicht GmbH"));
        Assert.Equal(id, created.GetProperty("id").GetGuid());
        Assert.Equal("Company", created.GetProperty("kind").GetString());
        // the number is MatBill's
        var number = created.GetProperty("number").GetString()!;
        Assert.NotEqual("SOLL-IGNORIERT-WERDEN", number);
        Assert.NotEmpty(number);
        var revision = created.GetProperty("revision").GetInt64();
        Assert.True(revision > 0);

        var changed = await PutAsync(http, $"/api/app/v1/customers/{id}", Customer("Nordlicht GmbH", revision, street: "Neue Str. 9"));
        Assert.Equal("Neue Str. 9", changed.GetProperty("street").GetString());
        Assert.Equal(number, changed.GetProperty("number").GetString());
        var newRevision = changed.GetProperty("revision").GetInt64();
        Assert.True(newRevision > revision);

        // a save that started from the revision before is refused with the customer as it is now; nothing is saved
        var conflict = await http.PutAsJsonAsync($"/api/app/v1/customers/{id}", Customer("Nordlicht GmbH", revision, street: "Alte Str. 1"));
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        var body = await JsonAsync(conflict);
        Assert.Equal("conflict", Error(body));
        Assert.Equal("Neue Str. 9", body.GetProperty("current").GetProperty("street").GetString());
        Assert.Equal(newRevision, body.GetProperty("current").GetProperty("revision").GetInt64());

        var stored = await _app.WithScopeAsync(sp => sp.GetRequiredService<MbDbContext>().Customer.AsNoTracking().FirstAsync(c => c.AppId == id));
        Assert.Equal("Neue Str. 9", stored.Street);
        Assert.Equal(newRevision, stored.UpdateDate.Ticks);

        // a problem of the record is a 422 with its problems
        var invalid = await http.PutAsJsonAsync($"/api/app/v1/customers/{Guid.NewGuid()}", Customer(""));
        Assert.Equal((HttpStatusCode)422, invalid.StatusCode);
        Assert.Equal("invalid_request", Error(await JsonAsync(invalid)));

        // a product, deleted: its id is not made again
        var productId = Guid.NewGuid();
        var product = await PutAsync(http, $"/api/app/v1/products/{productId}", new { number = "B-1", name = "Beratung", kind = "Service", unit = "Stunde", unitPrice = 95.5m, taxRate = 19m, isActive = true });
        Assert.Equal("B-1", product.GetProperty("number").GetString());
        Assert.Equal(HttpStatusCode.NoContent, (await http.DeleteAsync($"/api/app/v1/products/{productId}")).StatusCode);
        var again = await http.PutAsJsonAsync($"/api/app/v1/products/{productId}", new { name = "Beratung", unitPrice = 1m });
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        Assert.Equal("deleted", Error(await JsonAsync(again)));
    }

    [DatabaseFact]
    public async Task The_change_feed_names_what_changed_and_what_was_deleted()
    {
        using var http = await AppAsync();
        var keptId = Guid.NewGuid();
        var goneId = Guid.NewGuid();
        await PutAsync(http, $"/api/app/v1/customers/{keptId}", Customer("Bleibt AG"));
        await PutAsync(http, $"/api/app/v1/customers/{goneId}", Customer("Geht AG"));

        var full = await OkAsync(await http.GetAsync("/api/app/v1/changes"));
        Assert.True(full.GetProperty("full").GetBoolean());
        Assert.False(full.GetProperty("hasMore").GetBoolean());
        var ids = full.GetProperty("customers").EnumerateArray().Select(c => c.GetProperty("id").GetGuid()).ToList();
        Assert.Contains(keptId, ids);
        Assert.Contains(goneId, ids);
        Assert.Empty(full.GetProperty("deleted").EnumerateArray());
        var cursor = full.GetProperty("cursor").GetString()!;
        Assert.True(long.Parse(cursor) > 0);

        // a draft of the customer keeps it from being deleted
        var draftId = Guid.NewGuid();
        await PutAsync(http, $"/api/app/v1/documents/{draftId}", Invoice(goneId, "Geht AG"));
        var inUse = await http.DeleteAsync($"/api/app/v1/customers/{goneId}");
        Assert.Equal(HttpStatusCode.Conflict, inUse.StatusCode);
        Assert.Equal("in_use", Error(await JsonAsync(inUse)));
        Assert.Equal(HttpStatusCode.NoContent, (await http.DeleteAsync($"/api/app/v1/documents/{draftId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await http.DeleteAsync($"/api/app/v1/customers/{goneId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.DeleteAsync($"/api/app/v1/customers/{goneId}")).StatusCode);

        var since = await OkAsync(await http.GetAsync("/api/app/v1/changes?since=" + cursor));
        Assert.False(since.GetProperty("full").GetBoolean());
        var deleted = since.GetProperty("deleted").EnumerateArray().Select(d => (d.GetProperty("kind").GetString(), d.GetProperty("id").GetGuid())).ToList();
        Assert.Contains(("Customer", goneId), deleted);
        Assert.Contains(("Document", draftId), deleted);
        Assert.DoesNotContain(since.GetProperty("customers").EnumerateArray(), c => c.GetProperty("id").GetGuid() == goneId);

        // a full answer leaves the deleted out; a cursor the server cannot know is a full answer
        var unknown = await OkAsync(await http.GetAsync("/api/app/v1/changes?since=not-a-cursor"));
        Assert.True(unknown.GetProperty("full").GetBoolean());
        Assert.DoesNotContain(unknown.GetProperty("customers").EnumerateArray(), c => c.GetProperty("id").GetGuid() == goneId);
        var future = await OkAsync(await http.GetAsync("/api/app/v1/changes?since=" + DateTime.UtcNow.AddYears(1).Ticks));
        Assert.True(future.GetProperty("full").GetBoolean());

        // a test invoice deleted for good is named as deleted too
        var testId = Guid.NewGuid();
        await PutAsync(http, $"/api/app/v1/documents/{testId}", Invoice(keptId, "Bleibt AG"));
        await OkAsync(await http.PostAsync($"/api/app/v1/documents/{testId}/issue", null));
        await _app.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<MbDbContext>();
            var invoice = await db.Invoice.Include(i => i.PdfFile).FirstAsync(i => i.AppId == testId);
            await sp.GetRequiredService<TestInvoiceService>().DeleteAsync(invoice, null, resetCounter: false);
        });
        var afterTest = await OkAsync(await http.GetAsync("/api/app/v1/changes?since=" + cursor));
        Assert.Contains(afterTest.GetProperty("deleted").EnumerateArray(), d => d.GetProperty("id").GetGuid() == testId && d.GetProperty("kind").GetString() == "Document");
    }

    [DatabaseFact]
    public async Task The_change_feed_pages_and_never_splits_a_moment()
    {
        using var http = await AppAsync();
        // more products than an answer holds, saved in one go: they share one moment
        var count = AppLibraryService.FeedLimit + 5;
        await _app.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<MbDbContext>();
            db.Product.AddRange(Enumerable.Range(1, count).Select(i => new Product { Name = "Massenartikel " + i, UnitPrice = i }));
            await db.SaveChangesAsync();
        });
        var later = Guid.NewGuid();
        await PutAsync(http, $"/api/app/v1/customers/{later}", Customer("Danach GmbH"));

        var seen = new HashSet<Guid>();
        string? cursor = null;
        var pages = 0;
        bool more;
        do
        {
            var page = await OkAsync(await http.GetAsync("/api/app/v1/changes" + (cursor is null ? "" : "?since=" + cursor)));
            more = page.GetProperty("hasMore").GetBoolean();
            cursor = page.GetProperty("cursor").GetString();
            foreach (var p in page.GetProperty("products").EnumerateArray().Concat(page.GetProperty("customers").EnumerateArray()))
            {
                seen.Add(p.GetProperty("id").GetGuid());
            }

            pages++;
        }
        while (more && pages < 10);

        Assert.True(pages >= 2, "the first answer has more");
        Assert.Contains(later, seen);
        var bulk = await _app.WithScopeAsync(sp => sp.GetRequiredService<MbDbContext>().Product.Where(p => p.Name.StartsWith("Massenartikel ")).Select(p => p.AppId).ToListAsync());
        Assert.Equal(count, bulk.Count);
        Assert.All(bulk, id => Assert.Contains(id, seen));
    }

    [DatabaseFact]
    public async Task An_invoice_is_issued_paid_in_full_only_and_cancelled_by_the_rules_of_matbill()
    {
        using var http = await AppAsync();
        var customerId = Guid.NewGuid();
        await PutAsync(http, $"/api/app/v1/customers/{customerId}", Customer("Kunde Rechnung"));
        var productId = Guid.NewGuid();
        await PutAsync(http, $"/api/app/v1/products/{productId}", new { name = "Beratung", unitPrice = 100m, taxRate = 19m });

        var id = Guid.NewGuid();
        var draft = await PutAsync(http, $"/api/app/v1/documents/{id}", Invoice(customerId, "Kunde Rechnung", productId: productId));
        Assert.Equal("Draft", draft.GetProperty("status").GetString());
        Assert.Equal("Invoice", draft.GetProperty("type").GetString());
        Assert.Equal("", draft.GetProperty("number").GetString());
        Assert.Equal("2026-12-01", draft.GetProperty("date").GetString());
        Assert.Equal("2026-12-15", draft.GetProperty("dueDate").GetString());
        Assert.Equal(customerId, draft.GetProperty("customerId").GetGuid());
        Assert.Equal(productId, draft.GetProperty("lines")[0].GetProperty("productId").GetGuid());
        Assert.Equal(1.5m, draft.GetProperty("lines")[0].GetProperty("quantity").GetDecimal());
        Assert.Equal(1.2m, draft.GetProperty("lines")[1].GetProperty("unitPrice").GetDecimal());
        // 150.00 + 2.40 net, 28.50 + 0.17 tax
        Assert.Equal(152.40m, draft.GetProperty("netTotal").GetDecimal());
        Assert.Equal(181.07m, draft.GetProperty("grossTotal").GetDecimal());
        Assert.Equal("PO-4711", draft.GetProperty("buyerReference").GetString());
        Assert.Equal("DE123456789", draft.GetProperty("recipient").GetProperty("vatId").GetString());

        // a change of a position alone gives a new revision
        var revision = draft.GetProperty("revision").GetInt64();
        var renamed = await PutAsync(http, $"/api/app/v1/documents/{id}", Invoice(customerId, "Kunde Rechnung", revision, productId: productId, lineName: "Beratung vor Ort"));
        Assert.True(renamed.GetProperty("revision").GetInt64() > revision);
        Assert.Equal("Beratung vor Ort", renamed.GetProperty("lines")[0].GetProperty("name").GetString());

        // the draft as a preview with the stamp, then issued: number, date, the stored PDF
        var preview = await http.GetAsync($"/api/app/v1/documents/{id}/pdf");
        Assert.Equal("application/pdf", preview.Content.Headers.ContentType?.MediaType);
        var issued = await OkAsync(await http.PostAsync($"/api/app/v1/documents/{id}/issue", null));
        Assert.Equal("Open", issued.GetProperty("status").GetString());
        var number = issued.GetProperty("number").GetString()!;
        Assert.NotEmpty(number);
        Assert.NotEqual(JsonValueKind.Null, issued.GetProperty("issuedAt").ValueKind);
        var pdf = await (await http.GetAsync($"/api/app/v1/documents/{id}/pdf")).Content.ReadAsByteArrayAsync();
        Assert.Equal("%PDF", System.Text.Encoding.ASCII.GetString(pdf, 0, 4));
        var storedPdf = await _app.WithScopeAsync(async sp =>
        {
            var invoice = await sp.GetRequiredService<InvoiceService>().FindAsync(await sp.GetRequiredService<MbDbContext>().Invoice.Where(i => i.AppId == id).Select(i => i.Id).FirstAsync());
            return await sp.GetRequiredService<Storage.FileStoreService>().ReadAllAsync(invoice!.PdfFile!);
        });
        Assert.Equal(storedPdf, pdf);

        // an issued invoice never changes, it is never deleted
        var change = await http.PutAsJsonAsync($"/api/app/v1/documents/{id}", Invoice(customerId, "Kunde Rechnung", issued.GetProperty("revision").GetInt64()));
        Assert.Equal(HttpStatusCode.Conflict, change.StatusCode);
        Assert.Equal("not_draft", Error(await JsonAsync(change)));
        Assert.Equal("not_draft", Error(await JsonAsync(await http.DeleteAsync($"/api/app/v1/documents/{id}"))));
        Assert.Equal("not_draft", Error(await JsonAsync(await http.PostAsync($"/api/app/v1/documents/{id}/issue", null))));

        // no part payments
        var part = await http.PostAsJsonAsync($"/api/app/v1/documents/{id}/payments", new { id = Guid.NewGuid(), date = "2026-12-10", amount = 100m, method = "Überweisung" });
        Assert.Equal((HttpStatusCode)422, part.StatusCode);
        Assert.Equal("partial_not_supported", Error(await JsonAsync(part)));
        var paid = await OkAsync(await http.PostAsJsonAsync($"/api/app/v1/documents/{id}/payments", new { id = Guid.NewGuid(), date = "2026-12-10", amount = 181.07m }));
        Assert.Equal("Paid", paid.GetProperty("status").GetString());
        Assert.Equal("2026-12-10", paid.GetProperty("paidDate").GetString());
        var payment = paid.GetProperty("payments")[0];
        Assert.Equal(181.07m, payment.GetProperty("amount").GetDecimal());
        var paymentId = payment.GetProperty("id").GetGuid();
        Assert.Equal(paymentId, AppLibraryService.PaymentIdOf(id));

        // taken back: open again
        Assert.Equal(HttpStatusCode.NotFound, (await http.DeleteAsync($"/api/app/v1/documents/{id}/payments/{Guid.NewGuid()}")).StatusCode);
        var reopened = await OkAsync(await http.DeleteAsync($"/api/app/v1/documents/{id}/payments/{paymentId}"));
        Assert.Equal("Open", reopened.GetProperty("status").GetString());
        Assert.Empty(reopened.GetProperty("payments").EnumerateArray());

        var sent = await OkAsync(await http.PostAsync($"/api/app/v1/documents/{id}/sent", null));
        Assert.NotEqual(JsonValueKind.Null, sent.GetProperty("sentAt").ValueKind);

        // cancelled: a cancellation invoice with its own number, the invoice names it
        var cancel = await OkAsync(await http.PostAsJsonAsync($"/api/app/v1/documents/{id}/cancel", new { reason = "Falscher Betrag" }));
        var cancelled = cancel.GetProperty("cancelled");
        var cancellation = cancel.GetProperty("cancellation");
        Assert.Equal("Cancelled", cancelled.GetProperty("status").GetString());
        Assert.Equal("Falscher Betrag", cancelled.GetProperty("cancelReason").GetString());
        Assert.Equal("Cancellation", cancellation.GetProperty("type").GetString());
        Assert.Equal(id, cancellation.GetProperty("cancelsId").GetGuid());
        Assert.Equal(number, cancellation.GetProperty("cancelsNumber").GetString());
        Assert.Equal(cancellation.GetProperty("id").GetGuid(), cancelled.GetProperty("cancellationId").GetGuid());
        Assert.NotEqual(number, cancellation.GetProperty("number").GetString());
        Assert.Equal(-181.07m, cancellation.GetProperty("grossTotal").GetDecimal());
        var twice = await http.PostAsJsonAsync($"/api/app/v1/documents/{cancellation.GetProperty("id").GetGuid()}/cancel", new { reason = "x" });
        Assert.Equal("not_cancellable", Error(await JsonAsync(twice)));

        // the activity log names the client
        Assert.True(await _app.WithScopeAsync(sp => sp.GetRequiredService<MbDbContext>().ActivityLog.AnyAsync(a => a.UserName!.StartsWith("API: ThixBill") && a.Summary!.Contains(number))));
    }

    [DatabaseFact]
    public async Task A_quote_is_answered_and_becomes_an_invoice_once()
    {
        using var http = await AppAsync();
        var customerId = Guid.NewGuid();
        await PutAsync(http, $"/api/app/v1/customers/{customerId}", Customer("Kunde Angebot"));
        var id = Guid.NewGuid();
        var draft = await PutAsync(http, $"/api/app/v1/documents/{id}", Invoice(customerId, "Kunde Angebot", type: "Quote"));
        Assert.Equal("Quote", draft.GetProperty("type").GetString());
        Assert.Equal("2026-12-31", draft.GetProperty("validUntil").GetString());

        // its type stays
        var mismatch = await http.PutAsJsonAsync($"/api/app/v1/documents/{id}", Invoice(customerId, "Kunde Angebot", draft.GetProperty("revision").GetInt64()));
        Assert.Equal("type_mismatch", Error(await JsonAsync(mismatch)));

        Assert.Equal("not_issued", Error(await JsonAsync(await http.PostAsync($"/api/app/v1/documents/{id}/invoice", null))));
        var issued = await OkAsync(await http.PostAsync($"/api/app/v1/documents/{id}/issue", null));
        Assert.Equal("Open", issued.GetProperty("status").GetString());
        Assert.NotEmpty(issued.GetProperty("number").GetString()!);

        var accepted = await OkAsync(await http.PostAsJsonAsync($"/api/app/v1/documents/{id}/status", new { status = "Accepted" }));
        Assert.Equal("Accepted", accepted.GetProperty("status").GetString());
        var open = await OkAsync(await http.PostAsJsonAsync($"/api/app/v1/documents/{id}/status", new { status = "Open" }));
        Assert.Equal("Open", open.GetProperty("status").GetString());
        await OkAsync(await http.PostAsJsonAsync($"/api/app/v1/documents/{id}/status", new { status = "Accepted" }));

        var invoice = await OkAsync(await http.PostAsync($"/api/app/v1/documents/{id}/invoice", null));
        Assert.Equal("Invoice", invoice.GetProperty("type").GetString());
        Assert.Equal("Draft", invoice.GetProperty("status").GetString());
        Assert.Equal(id, invoice.GetProperty("quoteId").GetGuid());
        Assert.Equal(2, invoice.GetProperty("lines").GetArrayLength());

        var quote = await OkAsync(await http.GetAsync("/api/app/v1/changes"));
        var after = quote.GetProperty("documents").EnumerateArray().First(d => d.GetProperty("id").GetGuid() == id);
        Assert.Equal("Invoiced", after.GetProperty("status").GetString());
        Assert.Equal(invoice.GetProperty("id").GetGuid(), after.GetProperty("invoiceId").GetGuid());
        Assert.Equal("already_invoiced", Error(await JsonAsync(await http.PostAsync($"/api/app/v1/documents/{id}/invoice", null))));

        // an invoice takes no answer
        Assert.Equal("not_a_quote", Error(await JsonAsync(await http.PostAsJsonAsync($"/api/app/v1/documents/{invoice.GetProperty("id").GetGuid()}/status", new { status = "Accepted" }))));
    }

    [DatabaseFact]
    public async Task An_expense_takes_its_receipt_and_gives_it_back()
    {
        using var http = await AppAsync();
        var id = Guid.NewGuid();
        var expense = await PutAsync(http, $"/api/app/v1/expenses/{id}", new
        {
            date = "2026-12-05",
            supplier = "Funknetz Musterland",
            description = "Mobilfunk Dezember",
            category = "Telefon und Internet",
            receiptNumber = "MF-123",
            netAmount = 20m,
            taxRate = 19m,
            taxAmount = 3.80m,
            grossAmount = 23.80m,
            status = "Paid",
            paidDate = "2026-12-06",
            needsReview = false,
        });
        Assert.Equal(id, expense.GetProperty("id").GetGuid());
        Assert.Equal(23.80m, expense.GetProperty("grossAmount").GetDecimal());
        Assert.Equal("Paid", expense.GetProperty("status").GetString());
        Assert.Empty(expense.GetProperty("receipts").EnumerateArray());

        var pdf = "%PDF-1.4\n% Beleg\n"u8.ToArray();
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(pdf);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        form.Add(file, "file", "Beleg Dezember.pdf");
        var withReceipt = await OkAsync(await http.PostAsync($"/api/app/v1/expenses/{id}/receipts", form));
        var name = withReceipt.GetProperty("receipts")[0].GetString()!;
        Assert.EndsWith(".pdf", name);
        Assert.True(withReceipt.GetProperty("revision").GetInt64() > expense.GetProperty("revision").GetInt64());

        var back = await http.GetAsync($"/api/app/v1/expenses/{id}/receipts/{Uri.EscapeDataString(name)}");
        Assert.Equal(HttpStatusCode.OK, back.StatusCode);
        Assert.Equal(pdf, await back.Content.ReadAsByteArrayAsync());
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"/api/app/v1/expenses/{id}/receipts/other.pdf")).StatusCode);

        var wrong = new MultipartFormDataContent { { new ByteArrayContent([1, 2, 3]), "file", "virus.exe" } };
        Assert.Equal("invalid_file", Error(await JsonAsync(await http.PostAsync($"/api/app/v1/expenses/{id}/receipts", wrong))));

        Assert.Equal(HttpStatusCode.NoContent, (await http.DeleteAsync($"/api/app/v1/expenses/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"/api/app/v1/expenses/{id}/receipts/{Uri.EscapeDataString(name)}")).StatusCode);
    }

    [DatabaseFact]
    public async Task A_series_is_a_template_that_matbill_schedules()
    {
        using var http = await AppAsync();
        var customerId = Guid.NewGuid();
        await PutAsync(http, $"/api/app/v1/customers/{customerId}", Customer("Kunde Serie"));
        var id = Guid.NewGuid();
        var start = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(3);
        object Series(long revision, string status) => new
        {
            name = "Hosting",
            customerId,
            interval = "Monthly",
            startDate = start.ToString("yyyy-MM-dd"),
            status,
            issueAutomatically = false,
            title = "Rechnung",
            paymentTermDays = 14,
            statePeriod = true,
            lines = new object[] { new { name = "Hosting", quantity = 1m, unit = "Monat", unitPrice = 29m, taxRate = 19m } },
            revision,
        };

        var created = await PutAsync(http, $"/api/app/v1/recurring/{id}", Series(0, "Active"));
        Assert.Equal("Active", created.GetProperty("status").GetString());
        Assert.Equal(start.ToString("yyyy-MM-dd"), created.GetProperty("nextRunDate").GetString());
        Assert.True(created.GetProperty("issueAutomatically").GetBoolean());
        Assert.Equal("Kunde Serie", created.GetProperty("recipient").GetProperty("name").GetString());

        var paused = await PutAsync(http, $"/api/app/v1/recurring/{id}", Series(created.GetProperty("revision").GetInt64(), "Paused"));
        Assert.Equal("Paused", paused.GetProperty("status").GetString());

        var noCustomer = await http.PutAsJsonAsync($"/api/app/v1/recurring/{Guid.NewGuid()}", new { name = "x", lines = Array.Empty<object>() });
        Assert.Equal("unknown_customer", Error(await JsonAsync(noCustomer)));

        Assert.Equal(HttpStatusCode.NoContent, (await http.DeleteAsync($"/api/app/v1/recurring/{id}")).StatusCode);
        Assert.False(await _app.WithScopeAsync(sp => sp.GetRequiredService<MbDbContext>().RecurringInvoice.AnyAsync(s => s.AppId == id)));
    }
}
