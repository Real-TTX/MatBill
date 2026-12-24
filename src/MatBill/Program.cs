using System.Globalization;
using MatBill.Api;
using MatBill.Configuration;
using MatBill.Domain.Billing;
using MatBill.Data;
using MatBill.Data.Entities;
using MatBill.Localization;
using MatBill.Services;
using MatBill.Services.Auth;
using MatBill.Services.Backup;
using MatBill.Storage;
using MatBill.UiKit;
using MatPlatform;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Localization;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

// The image checks itself (HEALTHCHECK in the Dockerfile): it needs no curl.
if (args.Contains("--healthcheck"))
{
    return await HealthCheck.RunAsync();
}

// QuestPDF draws the invoices; its community licence covers companies below 1 million USD of annual revenue.
QuestPDF.Settings.License = QuestPDF.Infrastructure.LicenseType.Community;

var dataDir = Environment.GetEnvironmentVariable("MATBILL_DATA") is { Length: > 0 } fromEnv
    ? fromEnv
    : Path.Combine(Directory.GetCurrentDirectory(), "data");
Directory.CreateDirectory(dataDir);
var config = new ConfigStore(dataDir);
Fmt.Configure(config.Current.Server.TimeZone);

var builder = WebApplication.CreateBuilder(args);

// Port 2505; ASPNETCORE_URLS still wins (tests, a reverse proxy on the same machine).
if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ASPNETCORE_URLS")))
{
    builder.WebHost.UseUrls($"http://+:{Environment.GetEnvironmentVariable("MATBILL_PORT") ?? "2505"}");
}

builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = 100L * 1024 * 1024);

builder.Services.AddSingleton(config);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddHttpContextAccessor();
builder.Services.AddMemoryCache();

// Sessions live in the database; the keys that protect the cookie (and secrets) live in the data volume, so a restart keeps everybody signed in.
builder.Services.AddDataProtection()
    .SetApplicationName("MatBill")
    .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(dataDir, "keys")));

builder.Services.AddDbContextFactory<MbDbContext>(options => options
    // No automatic retries: a save that fails is shown to the person, not repeated behind their back.
    .UseNpgsql(config.ConnectionString())
    // Soft-deleted customers are refused by the pages before anything refers to them, so the warning about filtered required ends is noise.
    .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.CoreEventId.PossibleIncorrectRequiredNavigationWithQueryFilterInteractionWarning)));
builder.Services.AddScoped(sp => sp.GetRequiredService<IDbContextFactory<MbDbContext>>().CreateDbContext());

builder.Services.AddSingleton<ICurrentUser, CurrentUser>();
builder.Services.AddSingleton<IconSprite>();
builder.Services.AddSingleton<SecretProtector>();
builder.Services.AddSingleton<SessionCache>();
builder.Services.AddSingleton<TwoFactorTicket>();
builder.Services.AddSingleton<ActivityLogger>();
builder.Services.AddSingleton<SetupState>();
builder.Services.AddScoped<SessionCookieEvents>();
builder.Services.AddScoped<SignInService>();
builder.Services.AddScoped<TwoFactorService>();
builder.Services.AddScoped<UserService>();
builder.Services.AddScoped<PublicUrl>();
builder.Services.AddScoped<FileStoreService>();
builder.Services.AddScoped<ShareService>();
builder.Services.AddScoped<NumberService>();
builder.Services.AddScoped<BrandingService>();
builder.Services.AddSingleton<PreviewStore>();
builder.Services.AddScoped<InvoiceService>();
builder.Services.AddScoped<TestInvoiceService>();
builder.Services.AddScoped<LegacyImportService>();
builder.Services.AddScoped<RecurringService>();
builder.Services.AddScoped<MailService>();
// MatCloud (MatDesign docs/CLOUD.md section 4, MatPlatform's MatCloudConnection): mail and backups through one account of MatCloud, connected under Settings > MatCloud.
builder.Services.AddMatCloudConnection(o =>
{
    o.App = "matbill";
    o.AppName = "MatBill";
    o.AppVersion = MatBill.UiKit.AppVersion.Current;
    o.DataDirectory = dataDir;
    o.PublicUrl = config.Current.Server.PublicUrl;
});
builder.Services.AddScoped<NotificationService>();
builder.Services.AddScoped<QuoteService>();
builder.Services.AddScoped<ExpenseService>();
builder.Services.AddScoped<BankingService>();
builder.Services.AddScoped<MatchingService>();
builder.Services.AddScoped<BankSyncService>();
builder.Services.AddScoped<ExportService>();
builder.Services.AddInvoiceRequestApi();
builder.Services.AddAppApi();
builder.Services.AddDataApi();
builder.Services.AddHttpClient<EnableBankingClient>(c => c.Timeout = TimeSpan.FromSeconds(60));
// Receipts from MatPaper (Einstellungen › MatPaper): its API with a personal key, a run every few hours.
builder.Services.AddHttpClient<MatBill.Services.Paper.PaperClient>(c => c.Timeout = TimeSpan.FromSeconds(120));
builder.Services.AddScoped<MatBill.Services.Paper.PaperSyncService>();
builder.Services.AddScoped<BackupStoreFactory>();
builder.Services.AddScoped<DatabaseArchive>();
builder.Services.AddScoped<BackupService>();
builder.Services.AddHostedService<BackupScheduler>();
builder.Services.AddHostedService<BillingScheduler>();
builder.Services.AddHostedService<BankingScheduler>();
builder.Services.AddHostedService<MatBill.Services.Paper.PaperScheduler>();
builder.Services.AddHostedService<MaintenanceService>();
builder.Services.AddScoped<SystemService>();
builder.Services.AddScoped<DemoData>();
builder.Services.AddScoped<NavCounts>();
builder.Services.AddScoped<ShellFactory>();

builder.Services.AddAntiforgery(o => o.HeaderName = "RequestVerificationToken");

builder.Services.AddAuthentication(SignInService.CookieScheme)
    .AddCookie(SignInService.CookieScheme, options =>
    {
        options.Cookie.Name = ".MatBill";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Lax;
        options.Cookie.SecurePolicy = config.Current.Server.ForceSecureCookie ? CookieSecurePolicy.Always : CookieSecurePolicy.SameAsRequest;
        options.LoginPath = "/Account/Login";
        options.AccessDeniedPath = "/Account/AccessDenied";
        options.SlidingExpiration = false;
        options.EventsType = typeof(SessionCookieEvents);
    });

builder.Services.AddAuthorizationBuilder()
    // Everything needs a signed-in user (administrator or user) unless a page says otherwise: a new page is closed by default.
    .SetFallbackPolicy(new Microsoft.AspNetCore.Authorization.AuthorizationPolicyBuilder(SignInService.CookieScheme)
        .RequireAuthenticatedUser().RequireRole(nameof(UserRole.Admin), nameof(UserRole.User)).Build())
    .AddPolicy("Admin", p => p.AddAuthenticationSchemes(SignInService.CookieScheme).RequireRole(nameof(UserRole.Admin)))
    .AddPolicy("SignedIn", p => p.AddAuthenticationSchemes(SignInService.CookieScheme).RequireAuthenticatedUser());

builder.Services.AddRazorPages(options =>
{
    options.Conventions.AuthorizeFolder("/Admin", "Admin");
    options.Conventions.AuthorizeFolder("/Account", "SignedIn");
    options.Conventions.AllowAnonymousToPage("/Account/Login");
    options.Conventions.AllowAnonymousToPage("/Account/TwoFactor");
    options.Conventions.AllowAnonymousToPage("/Account/Setup");
    options.Conventions.AllowAnonymousToPage("/Account/AccessDenied");
    options.Conventions.AllowAnonymousToPage("/Offline");
    options.Conventions.AllowAnonymousToFolder("/Share");
})
// A non-nullable string is not "required" by itself: the pages say what is required (the star, the message, the check).
.AddMvcOptions(options => options.SuppressImplicitRequiredAttributeForNonNullableReferenceTypes = true)
.AddDataAnnotationsLocalization(options => options.DataAnnotationLocalizerProvider = (_, factory) => factory.Create(typeof(SharedResource)));

// The interface speaks English and German (MatBill.Localization); every localizer reads the one catalog of JSON texts.
// Numbers in forms and in the query string are always written the invariant way ("12.5"): only the UI culture follows the language.
builder.Services.AddSingleton<Microsoft.Extensions.Localization.IStringLocalizerFactory, CatalogLocalizerFactory>();
builder.Services.AddSingleton(typeof(Microsoft.Extensions.Localization.IStringLocalizer<>), typeof(CatalogLocalizer<>));
builder.Services.Configure<RequestLocalizationOptions>(options =>
{
    options.DefaultRequestCulture = new RequestCulture(CultureInfo.InvariantCulture, Languages.UiCulture(Languages.Default));
    options.SupportedCultures = [CultureInfo.InvariantCulture];
    options.SupportedUICultures = [.. Languages.Codes.Select(Languages.UiCulture)];
    options.FallBackToParentUICultures = true;
    options.RequestCultureProviders = [new AccountLanguageProvider(), new AcceptLanguageHeaderRequestCultureProvider()];
});

builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost;
    options.KnownIPNetworks.Clear();
    options.KnownProxies.Clear();
    // Only a proxy on this machine, the LAN or the Docker network may say who the client is (TrustedProxies) - a header
    // from anybody else would let a caller pick the address the rate limits count and the host links are built from.
    var trusted = MatBill.Core.Security.TrustedProxies.Resolve(config.Current.Server.TrustedProxies, out var ignoredProxies);
    if (ignoredProxies.Count > 0)
    {
        Console.Error.WriteLine($"MATBILL__Server__TrustedProxies: ignored {string.Join(", ", ignoredProxies)} (not an address or CIDR range)");
    }
    if (trusted is null)
    {
        return; // "any": the cleared lists mean every sender is trusted
    }
    foreach (var network in trusted)
    {
        options.KnownIPNetworks.Add(network);
    }
    if (trusted.Count == 0)
    {
        // a list that parsed to nothing must not read as "trust everybody", which is what empty lists mean here
        options.KnownIPNetworks.Add(System.Net.IPNetwork.Parse("127.0.0.1/32"));
    }
});

var app = builder.Build();
var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Startup");

await DatabaseInitializer.InitializeAsync(app.Services, config, logger);

app.UseForwardedHeaders();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error");
}

// A page that is not there (or not for you) is an empty 404/403 for the pipeline; the Error page says it in words.
app.UseStatusCodePagesWithReExecute("/Error", "?code={0}");

app.Use(async (context, next) =>
{
    var headers = context.Response.Headers;
    headers["X-Content-Type-Options"] = "nosniff";
    headers["Referrer-Policy"] = "no-referrer";
    headers["X-Frame-Options"] = "SAMEORIGIN";
    headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
    headers["Content-Security-Policy"] =
        "default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self' data: blob:; font-src 'self'; connect-src 'self'; manifest-src 'self'; worker-src 'self'; " +
        "frame-src 'self' blob:; object-src 'self' blob:; base-uri 'self'; form-action 'self'; frame-ancestors 'self'";
    await next();
});

// The web app manifest has its own type; the service worker must never be cached by the browser, or an update would wait for days.
var contentTypes = new FileExtensionContentTypeProvider();
contentTypes.Mappings[".webmanifest"] = "application/manifest+json";
app.UseStaticFiles(new StaticFileOptions
{
    ContentTypeProvider = contentTypes,
    OnPrepareResponse = ctx =>
    {
        if (ctx.File.Name is "sw.js" or "manifest.webmanifest")
        {
            ctx.Context.Response.Headers.CacheControl = "no-cache";
        }
    },
});
app.UseAuthentication();

// After the authentication: the language of a signed-in person comes from their account.
app.UseRequestLocalization();

// While there is no administrator the only page is the one that makes the first one.
app.Use(async (context, next) =>
{
    var path = context.Request.Path;
    if (!path.StartsWithSegments("/Account/Setup") && !path.StartsWithSegments("/language") && !path.StartsWithSegments("/health") && !path.StartsWithSegments("/css")
        && !path.StartsWithSegments("/js") && !path.StartsWithSegments("/ui") && !path.StartsWithSegments("/img") && !path.StartsWithSegments("/Offline")
        && !path.Value!.EndsWith(".svg", StringComparison.OrdinalIgnoreCase) && !path.Value.EndsWith(".webmanifest", StringComparison.OrdinalIgnoreCase)
        && path.Value != "/sw.js"
        && !await context.RequestServices.GetRequiredService<SetupState>().HasAdminAsync(context.RequestServices))
    {
        context.Response.Redirect("/Account/Setup");
        return;
    }

    await next();
});

app.UseAuthorization();

app.UseRateLimiter();

app.MapGet("/health", async (MbDbContext db) =>
{
    await db.Database.CanConnectAsync();
    return Results.Text("ok");
}).AllowAnonymous();

// The API for other programs (invoice requests), with a key instead of a sign-in: docs/API.md.
app.MapInvoiceRequestApi();
app.MapAppApi();
app.MapDataApi();

app.MapPost("/api/theme", async (HttpContext http, IAntiforgery antiforgery, MbDbContext db, SignInService signIn, ICurrentUser user) =>
{
    await antiforgery.ValidateRequestAsync(http);
    var theme = http.Request.Form["theme"].ToString();
    if (theme is not ("system" or "light" or "dark") || user.UserId is not { } id)
    {
        return Results.BadRequest();
    }

    var entity = await db.User.Include(u => u.Totp).FirstAsync(u => u.Id == id);
    entity.Theme = theme;
    await db.SaveChangesAsync();
    await signIn.RefreshAsync(http, entity);
    return Results.NoContent();
}).RequireAuthorization("SignedIn");

// The language of the interface: kept in the account of a signed-in person and in a cookie (the sign-in page); back to where it was chosen.
app.MapPost("/language", async (HttpContext http, IAntiforgery antiforgery, MbDbContext db, SignInService signIn, ICurrentUser user) =>
{
    await antiforgery.ValidateRequestAsync(http);
    var code = Languages.Normalize(http.Request.Form["language"].ToString());
    Languages.SetCookie(http.Response, code, http.Request.IsHttps);
    if (user.UserId is { } id)
    {
        var entity = await db.User.Include(u => u.Totp).FirstAsync(u => u.Id == id);
        entity.Language = code;
        await db.SaveChangesAsync();
        await signIn.RefreshAsync(http, entity);
    }

    var back = http.Request.Form["returnUrl"].ToString();
    return Results.LocalRedirect(!string.IsNullOrEmpty(back) && back.StartsWith('/') && !back.StartsWith("//", StringComparison.Ordinal) && !back.StartsWith("/\\", StringComparison.Ordinal) ? back : "/");
}).AllowAnonymous();

// The switch of the invoice editor between the document and the form: remembered per person.
app.MapPost("/api/editor-view", async (HttpContext http, IAntiforgery antiforgery, MbDbContext db, ICurrentUser user) =>
{
    await antiforgery.ValidateRequestAsync(http);
    var view = http.Request.Form["view"].ToString();
    if (view is not ("document" or "form") || user.UserId is not { } id)
    {
        return Results.BadRequest();
    }

    await db.User.Where(u => u.Id == id).ExecuteUpdateAsync(s => s.SetProperty(u => u.EditorView, view));
    return Results.NoContent();
});

// The recipient picker of the editor creates a customer from a name (FORM-16): the answer is the new option.
app.MapPost("/api/customers", async (HttpContext http, IAntiforgery antiforgery, MbDbContext db, NumberService numbers, InvoiceService invoices) =>
{
    await antiforgery.ValidateRequestAsync(http);
    var name = http.Request.Form["name"].ToString().Trim();
    if (name.Length is 0 or > 200)
    {
        return Results.BadRequest(new { error = Text.T("Customers.Name.Required") });
    }

    var customer = new Customer { Name = name, Number = await numbers.NextCustomerNumberAsync(invoices.Today) };
    db.Customer.Add(customer);
    await db.SaveChangesAsync();
    return Results.Ok(new { value = customer.Id.ToString(CultureInfo.InvariantCulture), name = customer.Name, description = customer.Number, customer = CustomerJson.Of(customer) });
});

// The pickers of the editor ask the database (a few at a time), the side dialog of the detail search pages through the rest.
app.MapGet("/api/customers", async (HttpContext http, MbDbContext db) =>
{
    var r = http.Request.Query;
    var kind = Enum.TryParse<CustomerKind>(r["kind"].ToString(), ignoreCase: true, out var k) ? k : (CustomerKind?)null;
    return Results.Ok(await Lookup.CustomersAsync(db, r["q"], r["city"], kind, IntOf(r["skip"], 0), IntOf(r["take"], 8), http.RequestAborted));
});

app.MapGet("/api/products", async (HttpContext http, MbDbContext db) =>
{
    var r = http.Request.Query;
    var kind = Enum.TryParse<ProductKind>(r["kind"].ToString(), ignoreCase: true, out var k) ? k : (ProductKind?)null;
    return Results.Ok(await Lookup.ProductsAsync(db, r["q"], kind, IntOf(r["skip"], 0), IntOf(r["take"], 8), http.RequestAborted));
});

// A position of the editor becomes a product (the picker of a position, or "Save as product" in its menu): name, description, unit, price and tax rate as typed.
app.MapPost("/api/products", async (HttpContext http, IAntiforgery antiforgery, MbDbContext db, ConfigStore config, ActivityLogger log) =>
{
    await antiforgery.ValidateRequestAsync(http);
    var form = http.Request.Form;
    var name = form["name"].ToString().Trim();
    if (name.Length is 0 or > 200)
    {
        return Results.BadRequest(new { error = Text.T("Products.Name.Required") });
    }

    if (await db.Product.AnyAsync(p => p.IsActive && p.Name.ToLower() == name.ToLower()))
    {
        return Results.BadRequest(new { error = Text.T("Products.Exists", name) });
    }

    static string? Clean(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    var product = new Product
    {
        Name = name,
        Description = Clean(form["description"].ToString()),
        Unit = Clean(form["unit"].ToString()),
        UnitPrice = Amount.TryParse(form["unitPrice"].ToString(), out var price) ? Math.Round(price, 4) : 0m,
        TaxRate = Amount.TryParse(form["taxRate"].ToString(), out var rate) && rate is >= 0 and <= 100 ? rate : config.Current.Invoicing.DefaultTaxRate,
    };
    db.Product.Add(product);
    await db.SaveChangesAsync();
    await log.LogAsync(Text.T("Products.Log.Created"), nameof(Product), product.Id, product.Name);
    return Results.Ok(new { product = ProductJson.Of(product) });
});

app.MapGet("/api/customers/{id:long}", async (long id, MbDbContext db) =>
    await db.Customer.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id) is { } c ? Results.Ok(CustomerJson.Of(c)) : Results.NotFound());

app.MapGet("/api/notifications/count", async (ICurrentUser user, NotificationService notifications)
    => Results.Ok(new { unread = user.UserId is { } id ? await notifications.UnreadCountAsync(id) : 0 }));

// The PDF of an invoice: the stored one of an issued invoice, a fresh one of a draft. ?download=1 saves it, otherwise the browser shows it.
app.MapGet("/invoices/{id:long}/pdf", async (long id, HttpContext http, InvoiceService invoices) =>
{
    var invoice = await invoices.FindAsync(id, http.RequestAborted);
    if (invoice is null)
    {
        return Results.NotFound();
    }

    var bytes = await invoices.PdfAsync(invoice, http.RequestAborted);
    http.Response.Headers.CacheControl = "private, no-store";
    return Results.File(bytes, "application/pdf", http.Request.Query.ContainsKey("download") ? InvoiceService.PdfName(invoice) : null);
});

// The e-invoice of an issued invoice as XML: EN 16931 (CII), or with ?xrechnung=1 the XRechnung for public authorities.
app.MapGet("/invoices/{id:long}/xml", async (long id, HttpContext http, InvoiceService invoices) =>
{
    var invoice = await invoices.FindAsync(id, http.RequestAborted);
    // an invoice taken over from another program was no e-invoice: MatBill does not make one up afterwards
    if (invoice is null || invoice.Number is null || invoice.IsImported)
    {
        return Results.NotFound();
    }

    var xrechnung = http.Request.Query.ContainsKey("xrechnung");
    try
    {
        var xml = invoices.Xml(invoice, xrechnung);
        return Results.File(xml, "application/xml", Path.ChangeExtension(InvoiceService.PdfName(invoice), xrechnung ? ".xrechnung.xml" : ".zugferd.xml"));
    }
    catch (Exception ex) when (ex is InvoiceException or ArgumentException or InvalidOperationException)
    {
        return Results.Problem("Die E-Rechnung konnte nicht erzeugt werden: " + ex.Message, statusCode: 422);
    }
});

app.MapGet("/quotes/{id:long}/pdf", async (long id, HttpContext http, QuoteService quotes) =>
{
    var quote = await quotes.FindAsync(id, http.RequestAborted);
    if (quote is null)
    {
        return Results.NotFound();
    }

    http.Response.Headers.CacheControl = "private, no-store";
    return Results.File(await quotes.PdfAsync(quote, http.RequestAborted), "application/pdf", http.Request.Query.ContainsKey("download") ? QuoteService.PdfName(quote) : null);
});

// The receipt of an expense: shown in the browser (PDF, image); anything else is a download.
app.MapGet("/expenses/{id:long}/receipt", async (long id, HttpContext http, ExpenseService expenses, FileStoreService files) =>
{
    var expense = await expenses.FindAsync(id, http.RequestAborted);
    if (expense?.ReceiptFile is not { } file)
    {
        return Results.NotFound();
    }

    http.Response.Headers.CacheControl = "private, no-store";
    http.Response.Headers.ContentSecurityPolicy = "default-src 'none'; img-src 'self' data:; style-src 'unsafe-inline'; object-src 'self'";
    var inline = file.ContentType is "application/pdf" or "image/png" or "image/jpeg" or "image/webp";
    return Results.File(await files.ReadAllAsync(file, http.RequestAborted), inline ? file.ContentType : "application/octet-stream", inline && !http.Request.Query.ContainsKey("download") ? null : file.FileName);
});

// The PDF of the template of a series, as its next invoice would look.
app.MapGet("/recurring/{id:long}/preview.pdf", async (long id, HttpContext http, RecurringService recurring, InvoiceService invoices, ConfigStore cfg) =>
{
    var series = await recurring.LoadAsync(id, http.RequestAborted);
    if (series is null)
    {
        return Results.NotFound();
    }

    var preview = RecurringPreview.Of(series, invoices, cfg.Current.Company.SmallBusiness);
    var bytes = await invoices.RenderAsync(preview, http.RequestAborted);
    http.Response.Headers.CacheControl = "private, no-store";
    return Results.File(bytes, "application/pdf", http.Request.Query.ContainsKey("download") ? $"Vorschau_{series.Name}.pdf" : null);
});

// The preview inside the app (a dialog, never the PDF in a new window: an installed app shows it without a way back): the pages as images, drawn by the code of the
// PDF. GET .../preview answers how many pages and where the PDF is downloaded, .../preview/{n} is page n as a PNG: the next invoice of a series (the editors of
// invoices and quotes show what they hold, saved or not, through their handler Preview and /preview/{token}).
app.MapGet("/recurring/{id:long}/preview/{page:int?}", async (long id, int? page, HttpContext http, RecurringService recurring, InvoiceService invoices, ConfigStore cfg, IMemoryCache cache) =>
{
    var series = await recurring.LoadAsync(id, http.RequestAborted);
    if (series is null)
    {
        return Results.NotFound();
    }

    var next = RecurringPreview.Of(series, invoices, cfg.Current.Company.SmallBusiness);
    return await PreviewAsync(http, cache, $"series:{id}:{series.UpdateDate.Ticks}", () => invoices.RenderPagesAsync(next, http.RequestAborted), $"/recurring/{id}/preview.pdf?download=1", page);
});

// The preview of what an editor holds now, saved or not (PreviewStore; the editors post their fields to their handler Preview): a page as an image, the whole as a PDF.
app.MapGet("/preview/{token:guid}/{page:int}", (Guid token, int page, HttpContext http, PreviewStore previews) =>
{
    http.Response.Headers.CacheControl = "private, no-store";
    return previews.Get(token) is { } entry && page >= 1 && page <= entry.Pages.Count ? Results.File(entry.Pages[page - 1], "image/png") : Results.NotFound();
});

app.MapGet("/preview/{token:guid}.pdf", (Guid token, HttpContext http, PreviewStore previews) =>
{
    http.Response.Headers.CacheControl = "private, no-store";
    return previews.Get(token) is { } entry ? Results.File(entry.Pdf(), "application/pdf", entry.FileName) : Results.NotFound();
});

// The logo of the company (the token changes with every upload, so it may be cached for long). An SVG cannot run anything here.
app.MapGet("/branding/logo/{token:guid}", async (Guid token, HttpContext http, MbDbContext db, FileStoreService files) =>
{
    var file = await db.StoredFile.AsNoTracking().FirstOrDefaultAsync(f => f.Token == token);
    if (file is null || !file.ContentType.StartsWith("image/", StringComparison.Ordinal))
    {
        return Results.NotFound();
    }

    http.Response.Headers.CacheControl = "private, max-age=31536000, immutable";
    http.Response.Headers.ContentSecurityPolicy = "default-src 'none'; style-src 'unsafe-inline'";
    return Results.File(await files.ReadAllAsync(file, http.RequestAborted), file.ContentType);
});

// The PDF behind a share link: only while the link is valid and its password (if any) was given.
app.MapGet("/s/{token:guid}/pdf", async (Guid token, HttpContext http, ShareService shares, InvoiceService invoices) =>
{
    var resolution = await shares.ResolveAsync(token, http.RequestAborted);
    if (resolution.State != ShareState.Active || resolution.Link?.Invoice is not { } invoice)
    {
        return Results.StatusCode(resolution.State == ShareState.Unknown ? 404 : 410);
    }

    if (shares.NeedsPassword(resolution.Link, http))
    {
        return Results.Redirect($"/s/{token}");
    }

    http.Response.Headers.CacheControl = "private, no-store";
    return Results.File(await invoices.PdfAsync(invoice, http.RequestAborted), "application/pdf", InvoiceService.PdfName(invoice));
}).AllowAnonymous();

// Company and branding were pages of their own before they moved into the settings: old bookmarks still arrive.
app.MapGet("/Company", () => Results.Redirect("/Admin/Company"));
app.MapGet("/Branding", () => Results.Redirect("/Admin/Branding"));

// A record of the app API by its AppId (ThixBill's "In MatBill öffnen"): the edit page of the record. Behind the normal sign-in and roles (the fallback policy,
// like the edit pages; not signed in = the sign-in page, which comes back here); an unknown kind or record, or a deleted one, is the normal not-found page.
app.MapGet("/Open/{kind}/{appId:guid}", async (string kind, Guid appId, HttpContext http, MbDbContext db) =>
{
    http.Response.Headers.CacheControl = "private, no-store";
    return await AppRecordLinks.EditPathAsync(db, kind, appId, http.RequestAborted) is { } path ? Results.Redirect(path) : Results.NotFound();
});

app.MapRazorPages();

await app.RunAsync();
return 0;

// The pages of a preview, drawn once and kept two minutes under a key that changes with the document: the count, then one image per request.
static async Task<IResult> PreviewAsync(HttpContext http, IMemoryCache cache, string key, Func<Task<List<byte[]>>> render, string download, int? page)
{
    var pages = (await cache.GetOrCreateAsync("preview:" + key, async entry =>
    {
        entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(2);
        return await render();
    }))!;
    http.Response.Headers.CacheControl = "private, no-store";
    if (page is null)
    {
        return Results.Ok(new { pages = pages.Count, download });
    }

    return page is >= 1 && page <= pages.Count ? Results.File(pages[page.Value - 1], "image/png") : Results.NotFound();
}

static int IntOf(string? value, int fallback) => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : fallback;

/// <summary>Whether the first administrator exists: the question is asked on every request until the answer is yes, then never again.</summary>
public sealed class SetupState
{
    private volatile bool _done;

    public async Task<bool> HasAdminAsync(IServiceProvider services)
    {
        if (_done)
        {
            return true;
        }

        var db = services.GetRequiredService<MbDbContext>();
        _done = await db.User.AnyAsync(u => u.Role == UserRole.Admin);
        return _done;
    }

    public void MarkDone() => _done = true;
}

/// <summary>The command <c>dotnet MatBill.dll --healthcheck</c>: asks the running site; exit code 0 means healthy.</summary>
public static class HealthCheck
{
    public static async Task<int> RunAsync()
    {
        var port = Environment.GetEnvironmentVariable("MATBILL_PORT") ?? "2505";
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            using var response = await client.GetAsync($"http://localhost:{port}/health");
            return response.IsSuccessStatusCode ? 0 : 1;
        }
        catch (HttpRequestException)
        {
            return 1;
        }
        catch (TaskCanceledException)
        {
            return 1;
        }
    }
}

/// <summary>Makes the entry point visible to the tests (<c>WebApplicationFactory&lt;Program&gt;</c>).</summary>
public partial class Program;
