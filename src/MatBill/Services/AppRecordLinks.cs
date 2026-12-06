using MatBill.Data;
using Microsoft.EntityFrameworkCore;

namespace MatBill.Services;

/// <summary>
/// Where a record of the app API (known by its <see cref="IAppRecord.AppId"/>) is edited in the interface: <c>GET /Open/{kind}/{appId}</c> redirects there,
/// so ThixBill can open an item of its MatBill library in the browser without knowing MatBill's row ids. The record is looked up exactly as the edit page
/// looks it up (the same query filters: a deleted record is not found), and the endpoint has the same sign-in and roles as the edit pages.
/// </summary>
public static class AppRecordLinks
{
    /// <summary>The kinds of <c>/Open/{kind}/{appId}</c>, lower case (the route reads them in any case).</summary>
    public static readonly IReadOnlyList<string> Kinds = ["invoice", "quote", "customer", "expense", "product", "recurring"];

    /// <summary>The path of the edit page of the record of <paramref name="kind"/> with <paramref name="appId"/>; null for an unknown kind or record.</summary>
    public static async Task<string?> EditPathAsync(MbDbContext db, string kind, Guid appId, CancellationToken ct = default)
    {
        var (page, id) = kind.ToLowerInvariant() switch
        {
            "invoice" => ("/Invoices/Edit", await IdAsync(db.Invoice, appId, ct)),
            "quote" => ("/Quotes/Edit", await IdAsync(db.Quote, appId, ct)),
            "customer" => ("/Customers/Edit", await IdAsync(db.Customer, appId, ct)),
            "expense" => ("/Expenses/Edit", await IdAsync(db.Expense, appId, ct)),
            "product" => ("/Products/Edit", await IdAsync(db.Product, appId, ct)),
            "recurring" => ("/Recurring/Edit", await IdAsync(db.RecurringInvoice, appId, ct)),
            _ => ((string?)null, (long?)null),
        };

        return page is not null && id is { } found ? $"{page}?id={found}" : null;
    }

    private static Task<long?> IdAsync<T>(IQueryable<T> rows, Guid appId, CancellationToken ct) where T : AuditedEntity, IAppRecord
        => rows.AsNoTracking().Where(r => r.AppId == appId).Select(r => (long?)r.Id).FirstOrDefaultAsync(ct);
}
