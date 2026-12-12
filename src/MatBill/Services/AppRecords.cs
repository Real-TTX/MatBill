using MatBill.Domain.Billing;
using MatBill.Data.Entities;

namespace MatBill.Services;

// ------------------------------------------------------------------------------------------------ the records of the app API (/api/app/v1)
//
// The JSON of these types is ThixBill's library format (ThixBill src/ThixBill.Core/Models/Billing.cs and Company.cs): camelCase, enums as their names,
// dates yyyy-MM-dd, the revision a number. A record that comes from MatBill and one from a folder library are the same thing for ThixBill.
// Described in docs/APP-API.md. The enums of MatBill that have the same names (CustomerKind, ProductKind, RecurrenceInterval, RecurringStatus,
// ExpenseStatus) are used as they are.

/// <summary>Invoice and cancellation are MatBill invoices (<see cref="InvoiceKind"/>), a quote is a MatBill quote.</summary>
public enum AppDocumentType
{
    Invoice = 0,
    Cancellation = 1,
    Quote = 2,
}

/// <summary>The states of invoices and quotes, as MatBill names them.</summary>
public enum AppDocumentStatus
{
    Draft = 0,
    Open = 1,
    Paid = 2,
    Cancelled = 3,
    Accepted = 4,
    Declined = 5,
    Invoiced = 6,
}

/// <summary>What the change feed names as deleted.</summary>
public enum AppRecordKind
{
    Customer = 0,
    Product = 1,
    Document = 2,
    Recurring = 3,
    Expense = 4,
}

public enum AppLogoPosition
{
    Left = 0,
    Center = 1,
    Right = 2,
}

public enum AppLogoSize
{
    Small = 0,
    Medium = 1,
    Large = 2,
}

public enum AppDocumentDesign
{
    Classic = 0,
    Lines = 1,
    Accent = 2,
}

public sealed record AppCustomer
{
    public Guid Id { get; init; }

    /// <summary>Given by MatBill; what a client sends is ignored.</summary>
    public string Number { get; init; } = "";

    public CustomerKind Kind { get; init; } = CustomerKind.Company;

    public string Name { get; init; } = "";

    public string ContactName { get; init; } = "";

    public string Email { get; init; } = "";

    public string Phone { get; init; } = "";

    public string Street { get; init; } = "";

    public string PostalCode { get; init; } = "";

    public string City { get; init; } = "";

    public string Country { get; init; } = "Deutschland";

    public string VatId { get; init; } = "";

    public string BuyerReference { get; init; } = "";

    public int? PaymentTermDays { get; init; }

    public string Note { get; init; } = "";

    /// <summary>MatBill has no archived customers: always false, ignored when sent.</summary>
    public bool IsArchived { get; init; }

    public long Revision { get; init; }

    public DateTimeOffset UpdatedAt { get; init; }

    public string UpdatedBy { get; init; } = "";
}

public sealed record AppProduct
{
    public Guid Id { get; init; }

    /// <summary>MatBill's item number (<c>Sku</c>).</summary>
    public string Number { get; init; } = "";

    public string Name { get; init; } = "";

    public string Description { get; init; } = "";

    public ProductKind Kind { get; init; } = ProductKind.Service;

    public string Unit { get; init; } = "";

    public decimal UnitPrice { get; init; }

    public decimal TaxRate { get; init; } = 19m;

    public bool IsActive { get; init; } = true;

    public long Revision { get; init; }

    public DateTimeOffset UpdatedAt { get; init; }

    public string UpdatedBy { get; init; } = "";
}

public sealed record AppRecipient
{
    public string Name { get; init; } = "";

    public string Contact { get; init; } = "";

    public string Street { get; init; } = "";

    public string PostalCode { get; init; } = "";

    public string City { get; init; } = "";

    public string Country { get; init; } = "Deutschland";

    public string Email { get; init; } = "";

    /// <summary>MatBill keeps no VAT id on a document: the one of its customer, read only.</summary>
    public string VatId { get; init; } = "";

    /// <summary>The number of the customer, read only.</summary>
    public string CustomerNumber { get; init; } = "";
}

public sealed record AppLine
{
    public Guid? ProductId { get; init; }

    public string Name { get; init; } = "";

    public string Description { get; init; } = "";

    public decimal Quantity { get; init; } = 1m;

    public string Unit { get; init; } = "";

    public decimal UnitPrice { get; init; }

    public decimal TaxRate { get; init; } = 19m;
}

public sealed record AppPayment
{
    /// <summary>The method MatBill names for every payment (it keeps none of its own): data of ThixBill's German library format.</summary>
    public const string Transfer = "Überweisung";

    public Guid Id { get; init; }

    public DateOnly Date { get; init; }

    public decimal Amount { get; init; }

    public string Method { get; init; } = Transfer;

    public string Note { get; init; } = "";
}

public sealed record AppDocument
{
    public Guid Id { get; init; }

    public AppDocumentType Type { get; init; } = AppDocumentType.Invoice;

    public string Number { get; init; } = "";

    public AppDocumentStatus Status { get; init; } = AppDocumentStatus.Draft;

    public Guid? CustomerId { get; init; }

    public AppRecipient Recipient { get; init; } = new();

    public string Title { get; init; } = "";

    public DateOnly Date { get; init; }

    public DateOnly? ServiceFrom { get; init; }

    public DateOnly? ServiceTo { get; init; }

    public int PaymentTermDays { get; init; } = 14;

    public DateOnly? DueDate { get; init; }

    public DateOnly? ValidUntil { get; init; }

    public string IntroText { get; init; } = "";

    public string Terms { get; init; } = "";

    public string ClosingText { get; init; } = "";

    public string BuyerReference { get; init; } = "";

    public bool TaxExempt { get; init; }

    public List<AppLine> Lines { get; init; } = [];

    public decimal NetTotal { get; init; }

    public decimal TaxTotal { get; init; }

    public decimal GrossTotal { get; init; }

    public List<AppPayment> Payments { get; init; } = [];

    public DateTimeOffset? IssuedAt { get; init; }

    public DateOnly? PaidDate { get; init; }

    public DateTimeOffset? CancelledAt { get; init; }

    public string CancelReason { get; init; } = "";

    public Guid? CancelsId { get; init; }

    public string CancelsNumber { get; init; } = "";

    public Guid? CancellationId { get; init; }

    public Guid? QuoteId { get; init; }

    public Guid? InvoiceId { get; init; }

    public Guid? RecurringId { get; init; }

    public DateOnly? RecurringDate { get; init; }

    /// <summary>MatBill keeps no internal note on a document: always empty, ignored when sent.</summary>
    public string Note { get; init; } = "";

    public DateTimeOffset? SentAt { get; init; }

    public long Revision { get; init; }

    public DateTimeOffset UpdatedAt { get; init; }

    public string UpdatedBy { get; init; } = "";
}

public sealed record AppRecurring
{
    public Guid Id { get; init; }

    public string Name { get; init; } = "";

    public Guid? CustomerId { get; init; }

    /// <summary>A series takes the address of its customer when it runs: the customer's address, read only.</summary>
    public AppRecipient Recipient { get; init; } = new();

    public RecurrenceInterval Interval { get; init; } = RecurrenceInterval.Monthly;

    public DateOnly StartDate { get; init; }

    public DateOnly? EndDate { get; init; }

    /// <summary>Worked out by MatBill.</summary>
    public DateOnly? NextRunDate { get; init; }

    public RecurringStatus Status { get; init; } = RecurringStatus.Active;

    /// <summary>MatBill issues every invoice of a series at once: always true.</summary>
    public bool IssueAutomatically { get; init; } = true;

    public string Title { get; init; } = "Rechnung";

    public string IntroText { get; init; } = "";

    public string Terms { get; init; } = "";

    public string ClosingText { get; init; } = "";

    public int PaymentTermDays { get; init; } = 14;

    public bool StatePeriod { get; init; } = true;

    public List<AppLine> Lines { get; init; } = [];

    public int CreatedCount { get; init; }

    public DateTimeOffset? LastRunAt { get; init; }

    public string LastError { get; init; } = "";

    public long Revision { get; init; }

    public DateTimeOffset UpdatedAt { get; init; }

    public string UpdatedBy { get; init; } = "";
}

public sealed record AppExpense
{
    public Guid Id { get; init; }

    public DateOnly Date { get; init; }

    public string Supplier { get; init; } = "";

    public string Description { get; init; } = "";

    public string Category { get; init; } = "";

    public string ReceiptNumber { get; init; } = "";

    public decimal NetAmount { get; init; }

    public decimal TaxRate { get; init; } = 19m;

    public decimal TaxAmount { get; init; }

    public decimal GrossAmount { get; init; }

    public ExpenseStatus Status { get; init; } = ExpenseStatus.Paid;

    public DateOnly? PaidDate { get; init; }

    /// <summary>MatBill keeps no payment method of an expense: always "Überweisung", ignored when sent.</summary>
    public string PaymentMethod { get; init; } = AppPayment.Transfer;

    /// <summary>The name of the stored receipt file (MatBill keeps one per expense).</summary>
    public List<string> Receipts { get; init; } = [];

    public bool NeedsReview { get; init; }

    public string Note { get; init; } = "";

    public long Revision { get; init; }

    public DateTimeOffset UpdatedAt { get; init; }

    public string UpdatedBy { get; init; } = "";
}

/// <summary>The company in ThixBill's shape (its <c>Firma.json</c>), from the settings of MatBill: read only.</summary>
public sealed record AppCompany
{
    public string Name { get; init; } = "";

    public string NameLine2 { get; init; } = "";

    public string Manager { get; init; } = "";

    public string Street { get; init; } = "";

    public string PostalCode { get; init; } = "";

    public string City { get; init; } = "";

    public string Country { get; init; } = "Deutschland";

    public string Email { get; init; } = "";

    public string Phone { get; init; } = "";

    public string Website { get; init; } = "";

    public string TaxNumber { get; init; } = "";

    public string VatId { get; init; } = "";

    public string Register { get; init; } = "";

    public string BankName { get; init; } = "";

    public string Iban { get; init; } = "";

    public string Bic { get; init; } = "";

    public string AccountHolder { get; init; } = "";

    public bool SmallBusiness { get; init; }

    public string SmallBusinessNote { get; init; } = "";

    public decimal DefaultTaxRate { get; init; } = 19m;

    public string AccentColor { get; init; } = "";

    /// <summary>"Logo.png", "Logo.svg", "Logo.jpg" when there is a logo (GET /company/logo), else empty.</summary>
    public string LogoFile { get; init; } = "";

    public AppLogoPosition LogoPosition { get; init; }

    public AppLogoSize LogoSize { get; init; } = AppLogoSize.Medium;

    public AppDocumentDesign Design { get; init; }

    public string Signature { get; init; } = "";

    public bool ZugferdPdf { get; init; } = true;

    public string InvoiceNumberPattern { get; init; } = "";

    public string QuoteNumberPattern { get; init; } = "";

    public string CustomerNumberPattern { get; init; } = "";

    public int PaymentTermDays { get; init; } = 14;

    public string InvoiceIntroText { get; init; } = "";

    public string InvoiceTerms { get; init; } = "";

    public string InvoiceClosingText { get; init; } = "";

    public int QuoteValidityDays { get; init; } = 30;

    public string QuoteIntroText { get; init; } = "";

    public string QuoteTerms { get; init; } = "";

    public string QuoteClosingText { get; init; } = "";

    public List<string> ExpenseCategories { get; init; } = [];

    public long Revision { get; init; }

    public DateTimeOffset UpdatedAt { get; init; }

    public string UpdatedBy { get; init; } = "";
}

public sealed record AppInfo(string Server, string Version, string Client, bool SmallBusiness);

public sealed record AppDeleted(AppRecordKind Kind, Guid Id);

/// <summary>The answer of GET /changes: what changed after the cursor (everything when <see cref="Full"/>), and the cursor to ask with next.</summary>
public sealed record AppChanges
{
    public string Cursor { get; init; } = "";

    public bool Full { get; init; }

    public bool HasMore { get; init; }

    public List<AppCustomer> Customers { get; init; } = [];

    public List<AppProduct> Products { get; init; } = [];

    public List<AppDocument> Documents { get; init; } = [];

    public List<AppRecurring> Recurring { get; init; } = [];

    public List<AppExpense> Expenses { get; init; } = [];

    public List<AppDeleted> Deleted { get; init; } = [];
}

public sealed record AppCancelled(AppDocument Cancelled, AppDocument Cancellation);

public sealed record AppCancelInput(string? Reason);

/// <summary>Whether MatBill sends mail and how (<c>smtp</c>: its own mail server, <c>matcloud</c>: through MatCloud, <c>none</c>).</summary>
public sealed record AppMailStatus(bool Available, string Via);

/// <summary>A mail of an issued document through MatBill: empty subject or text take the texts of MatBill's settings (the same as its send page).</summary>
public sealed record AppMailInput(string? To, string? Cc, string? Subject, string? Text);

public sealed record AppStatusInput(AppDocumentStatus? Status);
