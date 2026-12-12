using MatBill.Configuration;
using MatBill.Data;
using MatBill.Services.Paper;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit.Abstractions;

namespace MatBill.Tests.Integration;

/// <summary>Runs only when <see cref="PaperTrialTests.UrlVariable"/> and <see cref="PaperTrialTests.KeyVariable"/> name a running MatPaper and a key of it.</summary>
public sealed class PaperTrialFactAttribute : FactAttribute
{
    public PaperTrialFactAttribute()
    {
        if (!AppFixture.Available || string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(PaperTrialTests.UrlVariable))
            || string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(PaperTrialTests.KeyVariable)))
        {
            Skip = $"{PaperTrialTests.UrlVariable} and {PaperTrialTests.KeyVariable} name no MatPaper (or {AppFixture.Variable} is not set).";
        }
    }
}

/// <summary>
/// A trial run against a real MatPaper (its API over HTTP, the real <see cref="PaperClient"/>) into a fresh database: the connection test, two runs (the second
/// adds nothing), every expense with its receipt. <see cref="TagsVariable"/> names the tags (default "Finanzamt"), <see cref="TypeVariable"/> a type. Prints what
/// was taken over. Nothing is written to MatPaper (a read key is enough).
/// </summary>
[Collection(IntegrationCollection.Name)]
public sealed class PaperTrialTests(AppFixture app, ITestOutputHelper output) : IClassFixture<AppFixture>
{
    public const string UrlVariable = "MATBILL_PAPER_URL";
    public const string KeyVariable = "MATBILL_PAPER_KEY";
    public const string TagsVariable = "MATBILL_PAPER_TAGS";
    public const string TypeVariable = "MATBILL_PAPER_TYPE";

    [PaperTrialFact]
    public async Task A_real_matpaper_gives_its_tagged_documents_as_expenses_once()
    {
        await app.EnsureAdminAsync();
        await app.WithScopeAsync(sp =>
        {
            sp.GetRequiredService<ConfigStore>().Update(c =>
            {
                c.Paper.Url = Environment.GetEnvironmentVariable(UrlVariable)!;
                c.Paper.KeyProtected = sp.GetRequiredService<SecretProtector>().Protect(Environment.GetEnvironmentVariable(KeyVariable)!);
                c.Paper.Tags = Environment.GetEnvironmentVariable(TagsVariable) ?? "Finanzamt";
                c.Paper.DocumentType = Environment.GetEnvironmentVariable(TypeVariable) ?? "";
            });
            return Task.CompletedTask;
        });

        var me = await app.WithScopeAsync(sp => sp.GetRequiredService<PaperSyncService>().TestAsync(CancellationToken.None));
        output.WriteLine($"key \"{me.KeyName}\" of {me.Username}");

        var (ok, message) = await app.WithScopeAsync(sp => sp.GetRequiredService<PaperSyncService>().RunAndRecordAsync(CancellationToken.None));
        output.WriteLine(message);
        Assert.True(ok, message);

        var again = await app.WithScopeAsync(sp => sp.GetRequiredService<PaperSyncService>().RunAndRecordAsync(CancellationToken.None));
        output.WriteLine(again.Message);
        Assert.True(again.Ok, again.Message);

        var expenses = await app.WithScopeAsync(sp => sp.GetRequiredService<MbDbContext>().Expense.AsNoTracking().Include(e => e.ReceiptFile)
            .Where(e => e.ImportSource == PaperSyncService.Source).OrderBy(e => e.ExpenseDate).ToListAsync());
        foreach (var e in expenses)
        {
            output.WriteLine($"{e.Number} {e.ExpenseDate:yyyy-MM-dd} {e.Supplier} | {e.Description} | gross {e.GrossAmount} net {e.NetAmount} tax {e.TaxAmount} ({e.TaxRate} %) | "
                + $"{e.ReceiptFile?.FileName} {e.ReceiptFile?.SizeBytes} bytes | review {e.NeedsReview} | MatPaper #{e.ImportRef}");
            Assert.NotNull(e.ReceiptFile);
            Assert.True(e.NeedsReview);
        }

        Assert.Equal(expenses.Count, expenses.Select(e => e.ImportRef).Distinct().Count());
    }
}
