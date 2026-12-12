using System.Text;
using MatBill.Configuration;
using MatBill.Data;
using MatBill.Data.Entities;
using MatBill.Services.Paper;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MatBill.Tests.Integration;

/// <summary>
/// Receipts from MatPaper (<see cref="PaperSyncService"/>) against a MatPaper that is played by the test: new documents become expenses to review, changes
/// follow while nobody has checked them, a document that loses its tag leaves the expense where it is and marks it, nothing is ever deleted or brought back.
/// </summary>
[Collection(IntegrationCollection.Name)]
public sealed class PaperSyncTests : IClassFixture<AppFixture>
{
    private readonly AppFixture _app;

    public PaperSyncTests(AppFixture app) => _app = app;

    /// <summary>MatPaper as the test wants it: the documents it offers and their files.</summary>
    private sealed class FakePaper : IPaperSource
    {
        public List<PaperDocument> Documents { get; } = [];

        public bool Fail { get; set; }

        public List<(IReadOnlyList<string> Tags, string? Type, bool Confirmed)> Asked { get; } = [];

        public Task<PaperMe> MeAsync(CancellationToken ct) => Task.FromResult(new PaperMe(1, "alex", "Alex", "User", false, "MatBill"));

        public Task<IReadOnlyList<PaperDocument>> DocumentsAsync(IReadOnlyList<string> tags, string? documentType, bool onlyConfirmed, CancellationToken ct)
        {
            Asked.Add((tags, documentType, onlyConfirmed));
            return Fail ? throw new PaperException("MatPaper is down") : Task.FromResult<IReadOnlyList<PaperDocument>>(Documents.ToList());
        }

        public Task<byte[]> FileAsync(long id, CancellationToken ct)
            => Task.FromResult(Encoding.ASCII.GetBytes($"%PDF-1.4\n% receipt {id}\n%%EOF\n"));
    }

    private static PaperDocument Doc(long id, string supplier, decimal? gross, decimal? net = null, decimal? tax = null, DateOnly? date = null, DateTime? modified = null, string? number = null)
        => new()
        {
            Id = id,
            Title = "Rechnung " + supplier,
            Date = date ?? new DateOnly(2025, 3, 14),
            Added = new DateTime(2025, 3, 15, 8, 0, 0, DateTimeKind.Utc),
            Modified = modified ?? new DateTime(2025, 3, 15, 8, 0, 0, DateTimeKind.Utc),
            Correspondent = new PaperRef(7, supplier),
            FileName = $"rechnung-{id}.pdf",
            Invoice = gross is null && number is null ? null : new PaperInvoice { Gross = gross, Net = net, Tax = tax, Number = number, Currency = "EUR" },
        };

    private Task<PaperSyncResult> RunAsync(FakePaper paper) => _app.WithScopeAsync(sp =>
    {
        sp.GetRequiredService<ConfigStore>().Update(c => c.Paper.Tags = "Finanzamt");
        return sp.GetRequiredService<PaperSyncService>().RunAsync(paper, CancellationToken.None);
    });

    private Task<Expense?> ExpenseOfAsync(long documentId) => _app.WithScopeAsync(sp =>
        sp.GetRequiredService<MbDbContext>().Expense.IgnoreQueryFilters().AsNoTracking().Include(e => e.ReceiptFile)
            .FirstOrDefaultAsync(e => e.ImportSource == PaperSyncService.Source && e.ImportRef == documentId.ToString()));

    [DatabaseFact]
    public async Task A_new_document_becomes_an_expense_to_review_with_its_file_once()
    {
        await _app.EnsureAdminAsync();
        var paper = new FakePaper();
        paper.Documents.Add(Doc(1001, "Stadtwerke", 119m, 100m, 19m, number: "2025-0815"));
        paper.Documents.Add(Doc(1002, "Bäckerei", 10.70m, 10m, 0.70m));

        var first = await RunAsync(paper);
        Assert.Equal(2, first.Created);
        Assert.Equal(["Finanzamt"], paper.Asked[0].Tags);
        Assert.True(paper.Asked[0].Confirmed);

        var expense = await ExpenseOfAsync(1001);
        Assert.NotNull(expense);
        Assert.True(expense!.NeedsReview);
        Assert.Equal("Stadtwerke", expense.Supplier);
        Assert.Equal(new DateOnly(2025, 3, 14), expense.ExpenseDate);
        Assert.Equal("2025-0815", expense.SupplierInvoiceNumber);
        Assert.Equal((119m, 100m, 19m, 19m), (expense.GrossAmount, expense.NetAmount, expense.TaxAmount, expense.TaxRate));
        Assert.Equal("rechnung-1001.pdf", expense.ReceiptFile?.FileName);
        Assert.False(string.IsNullOrEmpty(expense.Number));
        Assert.Equal(7m, (await ExpenseOfAsync(1002))!.TaxRate);

        // a second run adds nothing
        var second = await RunAsync(paper);
        Assert.Equal(0, second.Created);
        Assert.Equal(2, await _app.WithScopeAsync(sp => sp.GetRequiredService<MbDbContext>().Expense.CountAsync(e => e.ImportRef == "1001" || e.ImportRef == "1002")));
    }

    [DatabaseFact]
    public async Task A_change_follows_while_unchecked_and_marks_a_checked_expense_again()
    {
        await _app.EnsureAdminAsync();
        var paper = new FakePaper();
        paper.Documents.Add(Doc(2001, "Funknetz Musterland", 50m));
        paper.Documents.Add(Doc(2002, "Versicherung", 80m));
        await RunAsync(paper);

        // 2002 is checked by a person
        await _app.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<MbDbContext>();
            var checkedOne = await db.Expense.FirstAsync(e => e.ImportRef == "2002");
            checkedOne.NeedsReview = false;
            await db.SaveChangesAsync();
        });

        var later = new DateTime(2025, 4, 1, 9, 0, 0, DateTimeKind.Utc);
        paper.Documents[0] = Doc(2001, "Funknetz Musterland GmbH", 55m, modified: later);
        paper.Documents[1] = Doc(2002, "Versicherung", 85m, modified: later);
        var result = await RunAsync(paper);
        Assert.Equal(1, result.Updated);
        Assert.Equal(1, result.Changed);

        var followed = await ExpenseOfAsync(2001);
        Assert.Equal(("Funknetz Musterland GmbH", 55m), (followed!.Supplier, followed.GrossAmount));

        var marked = await ExpenseOfAsync(2002);
        Assert.True(marked!.NeedsReview);
        Assert.Equal(80m, marked.GrossAmount);   // the booked value stays
        Assert.False(string.IsNullOrEmpty(marked.Note));

        // only the title changed: a checked expense is not bothered
        await _app.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<MbDbContext>();
            (await db.Expense.FirstAsync(e => e.ImportRef == "2002")).NeedsReview = false;
            await db.SaveChangesAsync();
        });
        paper.Documents[1] = Doc(2002, "Versicherung", 85m, modified: later.AddDays(1)) with { Title = "Neuer Titel" };
        Assert.Equal(0, (await RunAsync(paper)).Changed);
        Assert.False((await ExpenseOfAsync(2002))!.NeedsReview);
    }

    [DatabaseFact]
    public async Task A_document_that_loses_its_tag_leaves_the_expense_marked_and_a_deleted_expense_does_not_come_back()
    {
        await _app.EnsureAdminAsync();
        var paper = new FakePaper();
        paper.Documents.Add(Doc(3001, "Handwerker", 238m, 200m, 38m));
        paper.Documents.Add(Doc(3002, "Druckerei", 59.5m));
        await RunAsync(paper);
        await _app.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<MbDbContext>();
            (await db.Expense.FirstAsync(e => e.ImportRef == "3001")).NeedsReview = false;
            await db.SaveChangesAsync();
        });

        // the tag is removed in MatPaper
        paper.Documents.RemoveAll(d => d.Id == 3001);
        var result = await RunAsync(paper);
        Assert.Equal(1, result.Gone);
        var gone = await ExpenseOfAsync(3001);
        Assert.NotEqual(UpdateState.Deleted, gone!.UpdateState);   // not deleted
        Assert.NotNull(gone.ImportGoneDate);
        Assert.True(gone.NeedsReview);
        Assert.Equal(238m, gone.GrossAmount);

        // a second run does not count it again; when the tag comes back the mark goes
        Assert.Equal(0, (await RunAsync(paper)).Gone);
        paper.Documents.Add(Doc(3001, "Handwerker", 238m, 200m, 38m));
        Assert.Equal(1, (await RunAsync(paper)).Back);
        Assert.Null((await ExpenseOfAsync(3001))!.ImportGoneDate);

        // a person deletes 3002 in MatBill: it does not come back
        await _app.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<MbDbContext>();
            db.Expense.Remove(await db.Expense.FirstAsync(e => e.ImportRef == "3002"));
            await db.SaveChangesAsync();
        });
        Assert.Equal(0, (await RunAsync(paper)).Created);
        Assert.Equal(UpdateState.Deleted, (await ExpenseOfAsync(3002))!.UpdateState);
    }

    [DatabaseFact]
    public async Task A_run_that_cannot_read_the_list_changes_nothing()
    {
        await _app.EnsureAdminAsync();
        var paper = new FakePaper();
        paper.Documents.Add(Doc(4001, "Strom", 30m));
        await RunAsync(paper);

        paper.Fail = true;
        await Assert.ThrowsAsync<PaperException>(() => RunAsync(paper));
        Assert.Null((await ExpenseOfAsync(4001))!.ImportGoneDate);

        // without a tag nothing is asked at all
        await _app.WithScopeAsync(async sp =>
        {
            sp.GetRequiredService<ConfigStore>().Update(c => c.Paper.Tags = " ");
            await Assert.ThrowsAsync<PaperException>(() => sp.GetRequiredService<PaperSyncService>().RunAsync(new FakePaper(), CancellationToken.None));
        });
    }

    [DatabaseFact]
    public async Task The_settings_page_shows_and_saves_the_connection()
    {
        await _app.EnsureAdminAsync();
        var client = _app.NewClient();
        await AppFixture.LoginAsync(client, "admin@example.com", "Start12345");
        var page = await client.GetAsync("/Admin/Paper");
        Assert.Equal(System.Net.HttpStatusCode.OK, page.StatusCode);
        Assert.Contains("Jetzt abgleichen", System.Net.WebUtility.HtmlDecode(await page.Content.ReadAsStringAsync()));

        var saved = await AppFixture.PostFormAsync(client, "/Admin/Paper", new Dictionary<string, string>
        {
            ["Input.Url"] = "http://paper.test:4994/",
            ["Input.Key"] = "mp_TestKey0000000000000000000000000000000000000",
            ["Input.Tags"] = "Finanzamt, Rechnung 2025",
            ["Input.OnlyConfirmed"] = "true",
            ["Input.SyncHours"] = "0",
        });
        Assert.Equal(System.Net.HttpStatusCode.Redirect, saved.StatusCode);

        await _app.WithScopeAsync(sp =>
        {
            var p = sp.GetRequiredService<ConfigStore>().Current.Paper;
            Assert.Equal("http://paper.test:4994", p.Url);
            Assert.Equal(["Finanzamt", "Rechnung 2025"], p.TagList);
            Assert.Equal(0, p.SyncHours);
            Assert.DoesNotContain("mp_TestKey", p.KeyProtected);
            Assert.Equal("mp_TestKey0000000000000000000000000000000000000", sp.GetRequiredService<SecretProtector>().Unprotect(p.KeyProtected));
            return Task.CompletedTask;
        });

        var wrong = await AppFixture.PostFormAsync(client, "/Admin/Paper", new Dictionary<string, string> { ["Input.Url"] = "paper.test", ["Input.Key"] = "nope", ["Input.Tags"] = "x", ["Input.SyncHours"] = "6" });
        Assert.Equal(System.Net.HttpStatusCode.OK, wrong.StatusCode);
    }
}
