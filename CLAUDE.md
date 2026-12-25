# MatBill: notes for working in this repository

Invoices in a document editor, recurring invoices with automatic creation and sending, an installable PWA: ASP.NET Core 10 Razor Pages, EF Core 10 on
PostgreSQL 17, one container (port **2505**) plus a database. The interface speaks **English and German** (see "Languages"); documents (invoice, quote, PDF, e-invoice,
mails to customers, export) are **German**. Code, identifiers, URLs, comments and docs (except the README) are English.
The infrastructure (setup, sign-in, TOTP, sessions, backup to a NAS, list controls) came from `../NextProject`; the look is MatDesign (`../MatDesign`,
MatUi copied into `src/MatBill/wwwroot/ui`). Before changing UI read MatDesign's `CLAUDE.md` and `docs/ADOPTING.md`.

## Commands

```powershell
./scripts/redeploy.ps1            # always: rebuild the image and redeploy the dev stack (web 2505, pgAdmin 2506, Postgres 12505)
./scripts/redeploy.ps1 -Fresh     # the same with empty volumes (setup page again)
dotnet build MatBill.slnx         # build locally BEFORE a redeploy: a compile error otherwise shows up as "docker compose failed"
$env:MATBILL_TEST_DB="Host=localhost;Port=12505;Username=postgres;Password=matbill"; dotnet test MatBill.slnx
cd tests/e2e; npm install; node flow.js http://localhost:2505    # the way through the app in Edge; SHOTS=<dir> keeps screenshots
NODE_PATH=tests/e2e/node_modules node tools/icons.js              # PNG icons of the manifest from the SVGs
dotnet ef migrations add <Name> -p src/MatBill -s src/MatBill -o Data/Migrations
```

Test changes by **rebuilding the container and redeploying the stack**. Wait for `http://localhost:2505/health`. The NAS tests need Samba
(`MATBILL_TEST_SMB`, the CI starts one). The app shell scrolls inside `.mat-main`: a full-page screenshot needs a viewport as tall as the content.

## Layout

- `src/MatBill/Localization` (TextCatalog, Languages, ClientTexts) + `Resources/Texts/*.json`: the two languages of the interface.
- `src/MatBill.Domain`: the domain package (MatDesign docs/DOMAIN-PACKAGES.md; MatBill takes it as a project, MatBill Desktop as the NuGet package
  MatBill.Domain from GitHub Packages): `Billing/` (namespace `MatBill.Domain.Billing`: InvoiceMath: tax once per rate; Recurrence: dates counted from the anchor;
  NumberPattern: `{JJJJ}{JJ}{MM}{NNNN}`, its problems as text keys with their texts `Texts`/`Describe` = Resources/Texts/NumberPattern.json, `DomainTextTests`;
  Amount: German input). Tests: `tests/MatBill.Domain.Tests`. A change needs a new `<Version>` in MatBill.Domain.csproj (`.github/workflows/domain.yml`
  publishes it and tags `MatBill.Domain/v<version>`), then `MatBillDomainVersion` in MatBill Desktop.
- `src/MatBill.Core`: no web types (it references MatBill.Domain). `Security/`,
  `Banking/` (StatementLine + StatementDedup, StatementAccounts: whose file it is, DocumentNumbers: the numbers a purpose names, IbanCheck, SepaPurpose, CsvStatement: read/guess/map any bank CSV, CamtStatement, Mt940Statement, StatementFormats.Detect, PaymentMatcher).
- `src/MatBill`: `Pages/` (Invoices, Quotes, Recurring, Expenses, Banking, Export, Customers (tabs), Products, Notifications, Admin (incl. Company and Branding), Account, Share, Offline), `Services/` (InvoiceService, QuoteService,
  RecurringService + BillingScheduler, ExpenseService, BankingService + MatchingService, EnableBanking (client, BankSyncService, BankingScheduler), ExportService, EInvoice (ZUGFeRD),
  MailService, NumberService, InvoicePdf (QuestPDF), BrandingService, NotificationService, ShareService, DemoData, Backup/), `Data/` (MbDbContext, entities incl. `Finance.cs`, migrations),
  `UiKit/` + `Controls/` (shell, list, table, toolbar, pager, `mb-*` tag helpers), `wwwroot/` (app.css, app.js, sw.js, manifest, icons, `ui/` = MatUi).
- The editor: `Pages/Shared/_DocumentEditor.cshtml` (+ `_DocumentLine`) is the editable paper for invoices, quotes and series templates (`DocumentEditorModel`, `EditorMode`);
  `_DocumentView` is the read-only paper (issued invoices, share links), drawn from `InvoiceDocument`, the same model as the PDF.
  The pickers never get all customers/products: `GET /api/customers` and `/api/products` (`Services/Lookup.cs`: every word in a field, paged) answer the suggestions
  and the detail search (`#mb-lookup`, a `mat-dialog--end`). A list filter over data that grows (customers) never lists them: `FilterSpec(Search: "customers", Resolve: Lookup.CustomerName(db))`
  draws a field that asks `/api/customers` while one types (`data-remote-select`); the page loads only the name of the chosen one. The side column of the editor depends on the width of the editor (`@container`), not of the window. From 900 px the paper keeps 210 mm and is zoomed as a whole (`--mb-paper-zoom` from `app.js`); what opens over it undoes the zoom.
- Number ranges: `NumberService.CanContinueAtAsync` / `SetNextCounterAsync` set the next counter of the current period (forward always, back only over unused numbers).
  A range is a name + a pattern; the counter lives in `NumberSequence (Name, Period)`. Every name `invoice` or `invoice:*` is an invoice range (numbers checked
  against all invoices, so ranges never hand out a number twice). Pattern fields preview live (`data-number-pattern` + `data-number-next` in `app.js`).
- **The API** (`Api/InvoiceRequestApi.cs`, `/api/v1`, docs/API.md): other programs (first: Matmon.Cloud) request invoices with a key. `ApiClient` (Data/Entities/Api.cs:
  name, `KeyPrefix` + SHA-256 `KeyHash`, rights `CanCreate`/`CanRead`/`CanIssue` (and `CanUseApp` for the app API), optional `NumberPattern`, `RevokedDate`, last use) is managed under
  *Einstellungen › API* (`Pages/Admin/Api`: key shown once via TempData, renew, revoke - never deleted). `ApiClientService` = keys (`mbk_` + 43, found by
  prefix, compared in constant time); `InvoiceRequestService` = the logic (testable without HTTP). The group is `AllowAnonymous` + `DisableAntiforgery` +
  rate limit `api` (120/min per address) + an endpoint filter that authenticates, sets `no-store` and acts as `RunAs(null, "API: <name>")`; every answer is
  JSON (also the catch-all 404, so the status-code page never re-executes into HTML). Errors: `ApiRequestException(status, code, message, problems, current)`.
- **The app API** (`Api/AppApi.cs`, `/api/app/v1`, docs/APP-API.md): ThixBill opens MatBill as its library. Same keys, rate limit, filter and errors as `/api/v1`;
  the right `ApiClient.CanUseApp` (else `403 app_not_allowed`). `AppLibraryService` = the logic (testable without HTTP), `AppRecords.cs` = ThixBill's
  library shapes (camelCase, enums by name: `AppApi.Json`). An app gets its key by the **sign-in in the browser** (`AppSignInService`, `device/start` + `device/poll` without a key, confirm page `/Admin/Api/Link` for administrators, `DeviceLink` keeps hashes only): one client per app and computer (`ApiClient.App`/`DeviceName`, app right only), a new sign-in replaces it; `DeviceSignInTests`. Records are known by `AppId` (`IAppRecord`: Customer, Product, Invoice, Quote,
  RecurringInvoice, Expense; uuid, unique over all rows, default `gen_random_uuid()`), the revision is `UpdateDate.Ticks`, the change feed is
  `GET /changes?since=<ticks>` (soft deletes and `DeletedDocument.AppId` as `deleted`). `AppApiTests`.
  `GET /Open/{kind}/{appId}` (kinds `invoice`, `quote`, `customer`, `expense`, `product`, `recurring`; `Services/AppRecordLinks.cs`, endpoint in Program.cs) is
  ThixBill's "In MatBill öffnen": behind the normal sign-in (fallback policy, like the edit pages) it redirects to the record's edit page, found with the
  same query filters; unknown/deleted = the normal 404 page. A new app record kind with an edit page gets a kind there. `OpenTests`.
- **The tables for evaluations** (`Api/DataApi.cs`, `/api/provides/data.tables`, docs/DATA-API.md): MatBi reads customers, products, invoices, positions, payments and expenses, read only (contract
  `data.tables`, MatBi docs/DATA-CONTRACT.md). Same sign-in in the browser with its own scope (`DeviceScope.Data` → `ApiClient.CanReadData`, no other right); the key ends with the administrator who allowed it
  (`AllowedByUserId`). `DataTableService` = tables, proposals (measures, the dashboard "Umsatz") and pages. Never add bank details, tax numbers, addresses, notes or free texts. **Umsatz** is defined there once
  (net of issued invoices by date) and equals the overview; change both together. `DataApiTests`.
- **Forwarded headers** (`X-Forwarded-For/-Proto/-Host`, `UseForwardedHeaders` in Program.cs) are believed only from the proxies in `MATBILL__Server__TrustedProxies` (`MatBill.Core/Security/TrustedProxies`, `ServerConfig.TrustedProxies`; default loopback + RFC 1918 + link-local + IPv6 ULA, `any` = everybody, read at start). They used to be believed from ANY sender, so a caller could pick the address the rate limits (API, sign-in) count and the host links are built from. Same rule as Matmon. On Docker Desktop every published-port connection comes from the private gateway, so there the default still trusts it; on Linux the real client address arrives. `TrustedProxiesTests`.
- `tests/MatBill.Tests` (Core unit tests, Integration against PostgreSQL; `ApiTests` covers keys, rights, idempotency, customers, ranges), `AppApiTests` the app API, `tests/e2e/flow.js` (Playwright).

## Rules of the API

- **The reference is the idempotency key**: `Invoice.ApiReference`, unique per `ApiClientId` among non-deleted invoices (filtered index); a repeat answers 200 with
  the invoice as it is, a race ends in the unique index and answers the winner. A deleted draft frees its reference.
- **Drafts by default**: `"issue": true` only with `CanIssue`, else `403 issue_not_allowed` and nothing is created. Issuing (API or a person) takes the number
  from `NumberService.InvoiceRangeOfAsync(invoice.ApiClientId)`: the client's range `invoice:client:<id>` when it has a pattern, else the normal one;
  `CancelAsync` copies `ApiClientId` so a cancellation counts in the same range. A client's pattern must differ from the normal one and from other clients'.
- **Customers** are matched by `Customer.ExternalRef` per `ApiClientId` (filtered unique index), never by name; the request updates the customer (name always,
  other fields when sent) - issued invoices keep their copy of the address. `Invoice.ApiNote` is for the person who checks the draft (shown, not printed).
- A client sees only its own invoices (and their cancellations); documents only of issued ones (`409 not_issued` for a draft).
- UI: the list marks requested invoices "von <Client>" and filters `origin=api` / `client=<id>`; the invoice page has a pill and the card `_ApiOrigin`.

## Rules of the app API

- **The same rules as the interface**: every change goes through the services of the pages (InvoiceService, QuoteService, RecurringService, ExpenseService,
  NumberService, MatchingService); a rule that a page checks by itself (deleting a customer, saving a series, deleting an expense) is repeated in
  `AppLibraryService` - change both together. A new rule belongs in a service, then both use it. Invoices of the app get no `ApiClientId`: they take the
  normal ranges and count as made in MatBill (a test invoice can still be deleted).
- **Revisions**: `MbDbContext.Stamp` keeps `UpdateDate` in microseconds and strictly growing, and a changed, added or removed position touches its document or
  series (`TouchDocumentsOfChangedLines`), so every change of content gives a new revision. A PUT with another revision answers `409 conflict` + `current`;
  the row is locked (`SELECT … FOR UPDATE`) while it is checked and saved; a create of an id that exists only as deleted is `409 deleted`.
- **The change feed** is ordered by `UpdateDate` (indexed): at most `FeedLimit` (2000) records, never splitting a moment; its cursor stays `FeedOverlap`
  (30 s) behind the clock, so a late commit is not lost and recent changes come twice. A new soft-deletable record kind for apps needs `IAppRecord`, the
  index and a place in `ChangesAsync`.
- What MatBill cannot keep of ThixBill's format (document notes, archived customers, part payments, several receipts, payment methods, `issueAutomatically`)
  is listed in docs/APP-API.md and in ThixBill's docs/MATBILL-API.md: change both together.

## Rules of the domain

- **An issued invoice never changes.** Only drafts are edited (`InvoiceService.Apply` throws otherwise). Issuing takes the number in the same transaction
  (`NumberService`: `INSERT ... ON CONFLICT DO UPDATE ... RETURNING`), fixes `TaxExempt`, stores the PDF (`PdfFileId`); `PdfAsync` serves the stored one.
  A recipient that was typed becomes a customer on save (`LinkCustomerAsync`); the invoice keeps its own copy of the address.
  **The one exception: a test invoice** (`TestInvoiceService`, page `/Admin/TestInvoices`, administrators): an issued invoice that never left the house (not sent, no `MailDelivery`,
  not paid, no bank transaction, no share link, no series, no API client, no quote) is deleted **for good** (`ExecuteDelete`: a soft delete would keep the number taken,
  `NumberService.InUseAsync` counts deleted rows), with its cancellation invoice when it was cancelled, its positions and its stored PDF. The number must be typed to confirm,
  `DeletedDocument` stays forever (the activity log is cleaned after a year) and the range can go on at the freed number when no later number is on a document.
  Every rule is checked in the service (`ProblemsAsync`), never only on the page; a real invoice is cancelled.
- **Old data** (`LegacyImportService`, page `/Admin/Import`, parser `MatBill.Core/Import/InvoizExport`): the export of Invoiz as a ZIP (`daten/kunden-artikel.json`,
  `daten/rechnungen.psv`, `Rechnungen/<date>_<number>.pdf`, `Ausgaben/Ausgaben.csv` + receipts). Check first (saves nothing), then import; all or nothing.
  Issued invoices keep their number, dates, positions (a discount is folded into the price) and payments, the **original PDF** is the stored PDF (`PdfAsync` serves it,
  MatBill draws none, no e-invoice XML for them); drafts stay out. `Invoice/Expense.ImportSource` + `ImportRef` (unique per source) make a second run add nothing;
  customers match by number then name, products by item number then name. What looks wrong is kept and marked (`Invoice.ImportNote`: a date more than 60 days
  before a lower number; `NeedsReview`: a hint starting "ZU PRÜFEN"), a missing expense category is added, and the invoice range can take the form of the old
  numbers and go on after the last one. Every record goes to the activity log with the SHA-256 of its file. `ImportTrialTests` runs a real export folder
  (`MATBILL_IMPORT_TRIAL=<folder>`) against a fresh database and checks every year's export.
- **Ready-made texts** (`DocumentTextPresets`, partial `_TextPresets`, `data-preset-for` in `app.js`): a pick list above the intro, the payment terms and the closing text writes a German text into the field (undo works); the first entry is the standard of the invoice settings. "Due at once" is a text of its own that sets the term to 0 (the paper says "sofort fällig", never "0 Tage"). Labels are interface keys (`Editor.Preset.*`), the texts are document text.
- **A series is a template.** `RecurringService.RunAsync` builds the invoice with `RecurringPreview.Of` (the same code as the preview), issues it and steps the series in one
  transaction; `(RecurringInvoiceId, RecurringDate)` is unique. Failures: `FailedAttempts`, `RetryAfterDate` (15 min doubling, 5 attempts), a `RecurringRun`, a notification.
  `RescheduleAsync` keeps a failed due date; `ResumeAsync` continues from today. Mails of series: `SendState` Pending/Failed, `MailService.SendPendingAsync`.
- **Cancelling** (`InvoiceService.CancelAsync`) issues a second invoice, `Kind = Cancellation`, own number, negated quantities, `CancelsInvoiceId`/`CancelsNumber`;
  the original gets `Status = Cancelled` and `CancellationInvoiceId`. A cancellation cannot be cancelled. `InvoiceDocument.Kind` (Invoice/Cancellation/Quote) drives labels in PDF and view.
- **E-invoice:** `IssuedPdfAsync` renders PDF/A-3B and embeds the CII XML (`EInvoice.Xml`, ZUGFeRD-csharp, Comfort = EN 16931, or XRechnung) as `factur-x.xml`;
  on failure it falls back to a plain PDF and logs. `EInvoice.Read` reads an XML or a PDF with embedded XML (PdfPig) back into an expense draft.
- **Quotes** have their own number range (`quote`) and become an invoice draft (`QuoteService.ToInvoiceAsync`, once). **Expenses**: one per uploaded file
  (`ExpenseService.CreateFromFilesAsync`), `NeedsReview` unless read from an e-invoice; amounts via `ExpenseService.Amounts(net, gross, rate)`.
- **MatCloud** (MatDesign docs/CLOUD.md section 4; MatPlatform 2.7.0 is copied into `src/MatBill/MatPlatform` with `tools/matplatform-copy.js`, never edit it; only its `MatCloudConnection` is used, registered in Program.cs as the app `matbill`):
  page `/Admin/MatCloud` (connect with a code that an account confirms in MatCloud, `data-reload-after` while it waits, Trennen; the token in `/data/matplatform/matcloud.json`, protected).
  **Mail**: `MailConfig.Route` (Auto = own SMTP when set up, else MatCloud; Smtp; MatCloud), `MailService.Way`/`WayOf`; `DeliverAsync` hands the MimeMessage to MatCloud as `MatCloudMail` (`ToCloud`: From name = sender name, Reply-To = the company's address, the PDF as attachment); the send pages say which way.
  **Backups**: `BackupTargetKind.MatCloud` → `MatCloudBackupStore` (names = file names, keep 10, `encrypted` from the name, deletes only its own device's backups, a refusal is a `StorageException`).
  **App API**: `GET /mail`, `POST /documents/{id}/mail` (ThixBill sends through MatBill). Tests: `MatCloudTests` against `FakeMatCloud` (the named HttpClient of the connection in `AppFixture`).
- **Receipts from MatPaper** (`Services/Paper`: `PaperClient` = MatPaper's `/api/v1` with a personal key `mp_…`, `PaperSyncService` = the rules, `PaperScheduler`
  every `PaperConfig.SyncHours`; page `/Admin/Paper`, config `PaperConfig` with the key protected): documents with ALL the tags (optionally one type, only
  confirmed ones by default) are kept in step as expenses, `ImportSource` = `matpaper`, `ImportRef` = the document id. **Never delete because of MatPaper.**
  New = expense `NeedsReview` with the file as receipt (an e-invoice is read from the file for the exact rate, else MatPaper's amounts); `ImportVersion` =
  `modified|gross|date|number`: a newer version updates an unchecked expense, a checked one is marked again only when the facts part changed (not for a title
  or tag, not because a person booked another amount); a document no longer offered gets `ImportGoneDate` + `NeedsReview` (list pill *nicht mehr in MatPaper*),
  cleared when it comes back; an expense deleted here is never re-created (the lookup ignores the soft-delete filter); a run that cannot read the whole list
  changes nothing. `PaperSyncTests` (a fake MatPaper), `PaperTrialTests` (a real one: `MATBILL_PAPER_URL`, `MATBILL_PAPER_KEY`, `MATBILL_PAPER_TAGS`, `MATBILL_PAPER_TYPE`).
- **Banking:** a transaction's `Amount` is signed (credit > 0). `ImportKey` (`fp:` sha256 fingerprint + occurrence, with `ref:` and the hash of the bank reference before it) is unique
  per account. **The reference alone is never a key**: banks write the same one, or NOTPROVIDED, at many bookings. Versions up to December 2026 stored `ref:<reference>` and lost the
  others; `StatementDedup.Compare` knows those rows by their content (`StatementLine.Earlier` = how they read a line) and says of every line: known, new, or new and `MaybeTwice`
  (the same money may be there from another export). `MaybeTwice` is never assigned by itself, nor is a booking that is not in euros. A file of another account, or of several
  when the account has no IBAN, is refused (`BankingService.RefusalAsync`); a row that cannot be read is named with its line (`StatementProblem`), never dropped or guessed.
  When in doubt the import suggests and does not book. `BankImportTests` (Core and Integration). `PaymentMatcher` scores candidates (number in purpose 60, exact amount 40, unique amount 20, skonto ≤ 3 % 15, name/IBAN 25,
  paid before the document −30, which needs its number to be automatic; a purpose that names another number is only a suggestion); `Auto` assigns at ≥ 80 with a lead of 20 and **only when the amount settles the item** (`PaymentMatcher.Settles`: all that is still open, or
  that less a discount of up to 3 %); with any other amount it stays a suggestion that says the difference. The bookings of an invoice/expense add up
  (`MatchingService.AssignAsync` returns the `Settlement`): paid when they settle it, on the day of the last one, open until then (a part payment has no status of its own);
  unassigning reopens it unless the others pay all of it. An item that is open although its bookings pay all of it was reopened by a person (a returned payment): they no longer
  count and the next assignment releases them. The row of the item is locked while its status is worked out, and an automatic assignment checks the amount again under that
  lock. Bookings of a removed account still count as payments.
  `Labels.Difference`/`DifferenceLine` say what is off; the filter `/Banking?status=differs` and `scripts/check-bank-matches.sql` (read only) list what is marked paid with
  another amount, left by versions that did not compare it. `BankMatchTests`.
  Online: Enable Banking (JWT RS256 signed with the app's key, `kid` = app id; the key is stored protected in `BankingConfig`), sync every `SyncHours` by `BankingScheduler`.
- **Small business** (`CompanyConfig.SmallBusiness`, § 19 UStG; `PageModelBase.SmallBusiness` in pages): documents get `TaxExempt` (no tax rows, no subtotal, the note,
  category E in the e-invoice), the editor hides the tax column (`is-exempt`), products and settings leave out tax rates, expenses count **gross** with no input tax
  (dashboard, expenses, `ExportService.MonthsAsync`, `Uebersicht.csv`). Tax number and VAT id are optional (the company page warns); the dashboard only asks for name and address.
- Money: `numeric(18,2)` totals, unit price `numeric(18,4)`, quantity `numeric(18,3)`; positions rounded to cents, tax per rate on the sum (`InvoiceMath`); the editor's
  script repeats the same arithmetic. Amounts in forms are strings in German format, read with `Amount.TryParse`.
- Database: tables PascalCase, `Id` bigint, audit columns filled by `MbDbContext`, `UpdateState` soft delete (`ISoftDeletable`: User, Customer, Product, Invoice,
  RecurringInvoice), `AppId` uuid for the records of apps (`IAppRecord`), enums as text, `Token` uuid for secrets (`UserSession`, `ShareLink`, `StoredFile`, `BankConnection`). Configuration (company, invoicing, mail, banking, storage, security,
  backup) is JSON in `/data/config/app.json` (`ConfigStore`), logic in the database. No automatic EF retry.

## UI conventions

- MatUi only, flat look (MatDesign "A flat look"); app classes `mb-*` in `app.css`; no inline styles or scripts (CSP `default-src 'self'`): data becomes a custom property in
- The look is `airy` (`data-look="airy"` on `<html>` in every layout, MatDesign rule COLOR-12).
  `app.js`; the editor's data is a `<script type="application/json" id="mb-editor-data">` block (never executed). Icons from the sprite (`Ui.Icon`; own icons in `ui/mb-icons.svg`).
- Lists: toolbar above (search, filter, sort), table, pager directly below, actions below on the left. A list never scrolls sideways: MatUi (0.13.0) hides `mat-hide-sm` columns, the last first, while a table is wider than its frame (give secondary columns that class), and a hidden tooltip takes no room.
  On a phone a row whose first cell links to its record is a record card (`mat-table__primary`, set by `_Table` when the cell of the primary column (`TableColumn.Primary`, else the first) holds a link; set it by hand in a table of your own): the name is the title, a tap anywhere opens it, the other cells follow without labels (`TableColumn.KeepLabel` keeps one that says nothing without it; an empty `Ui.None` cell is left out), the actions stand below with their text. CRUD = list + separate edit page. Buttons in one row from positive
  to negative, delete spaced apart (`mb-buttons`, `mat-btn-row`). Dependent fields with `show-if` (MatUi `data-show-if`). Several controls of one kind per page: ids derive from the control id.
- Dialogs: confirmations and messages are MatUi (`data-confirm`, `MatUi.confirm`, `MatUi.toast`), never `confirm()`/`alert()` of the browser; leaving the editor with
  unsaved input asks with `MatUi.confirm` (no `beforeunload`: the copy in localStorage brings the input back).
- Mobile: check 390 px; editor fields are 16 px on touch screens; safe areas come from MatUi tokens.
- The accent is blue `#1d4ed8` (`[data-app="matbill"]` in `app.css`; theme-color metas follow `--mat-glass`). The document colour of a company is `CompanyConfig.AccentColor`.
- **WYSIWYG:** the paper (`.mb-paper` in `app.css`, block "The paper is the PDF") uses the font (Lato, `wwwroot/fonts`, OFL) and the sizes (pt) and distances (mm) of `InvoicePdf`; change both together.
  The head is the logo only, 30 mm high (`InvoicePdf.HeadHeight`: the sender line stands at 50 mm, recipient in the DIN 5008 window 45–90 mm, `WindowTests`): position `CompanyConfig.Layout` (`DocumentLayouts`), size `LogoSize` (`DocumentLogoSizes` 12/16/22 mm); the rest of the paper has a design `Design` (`DocumentDesigns`: classic, lines, accent; `mb-doc--*` in app.css); the full address is in the footer (`DocumentFooter`: the standard template `DocumentFooter.Default` filled in,
  or written in Branding with placeholders, a line whose placeholders are all empty is left out), the short sender line in the window (DIN 5008). `InvoicePdf.RenderImages` gives the pages as PNG: the preview of branding and company is such an image (`/Admin/Branding?handler=Preview`, with layout/accent/signature to try), never the HTML paper squeezed into a column.
- Previews never open a PDF or an image in a new window (`target="_blank"`): an installed app (standalone) has no way back from it. They open `#mb-preview`
  (`_Preview.cshtml`, in the layout; full screen on a phone): `data-pdf-preview="/invoices/{id}/preview"` (answers `{ pages, download }`, page n is `.../preview/{n}`, a PNG
  drawn by `InvoicePdf.RenderImages`) or `data-preview-image` (its href). A PDF is otherwise a download (`?download=1`).
- PWA: `sw.js` is registered as `/sw.js?v=<version>-<sprite hash>` (a build is a new worker). Static files cache-first, pages network-first with a kept copy marked
  `data-offline-copy`; never cached: POST, `/api`, `/Account`, `/s/`, PDFs. Logout and the sign-in page clear the kept pages.
- Formatting: request culture invariant; text a person reads goes through `Fmt` (the UI language: de-DE or en-GB), documents through `DocFmt` (always de-DE).
  Razor encodes umlauts as entities: tests compare decoded text.

## Languages

- **No interface text in code.** Every text a person reads is a key in `src/MatBill/Resources/Texts/<Area>.json` (embedded): `{ "Area.Key": { "en": "…", "de": "…" } }`.
  The part before the first dot names the file; a key lives in one file; placeholders `{0}` are the same in both languages. Shared words: `Common.json`.
- Use: Razor `@L["Key"]` (injected in `_ViewImports`), page models `L["Key", arg]` (`PageModelBase`), elsewhere `Text.T("Key", args)`; data annotations take keys
  (`[Display(Name = "Area.Key")]`, `ErrorMessage = "Area.Key"`); `app.js` uses `t('Js.Key')` (keys `Js.*` are written into the page as JSON by `ClientTexts`).
  Core (no web types) returns keys (`NumberPattern.Problem`, `MatchReason`, `StatementProblem`) and the pages translate them.
- The language: the account (`User.Language`, claim `mb:lang`) → the cookie of the sign-in page (`.MatBill.Language`) → Accept-Language → English
  (`Localization/Languages.cs`, `AccountLanguageProvider`, after the authentication). `POST /language` switches it; *My account* has the select.
  Only the UI culture changes; the request culture stays invariant (forms and query strings are read the same way in both languages).
- **Documents stay German**: the paper in `_DocumentView`/`_DocumentEditor`/`_DocumentLine`, `InvoicePdf`, `EInvoice`, mail templates, `ExportService`, `DemoData`.
  What only the writer sees on the paper (placeholders, hints) is interface and translates.
- Stored texts keep the language they were written in: notifications are written per recipient in their language (`NotifyAllAsync(tone, () => (Text.T(…), …))`),
  activity entries in the language of whoever acted, scheduler texts in the default language (English).
- Tests: `TextsTests` checks both languages, the file of each key, the placeholders, that every key in the code exists, and that no German (umlauts) is left
  outside the allowed document files. Integration tests read German (`AppFixture`: German browser, German accounts); `LanguageTests` cover English and the switch;
  the e2e has an English pass that looks for German interface words.

## Gotchas

- Shell strings with backticks, `$`, apostrophes get mangled by the Bash tool: write files with the editor tools.
- A `<partial model="...">` attribute cannot hold a C# object initialiser with quotes: build the value in a code block.
- An editor page binds `Id` with `SupportsGet`; a new form posts `id=0`, which the property turns into null.
- `MatUi` transitions border colours: wait a moment before a screenshot after switching the editor view.
- The dev compose has an explicit subnet (`10.253.55.0/24`).
- Don't insert `\n` with sed into C# files: it becomes a real line break inside string literals.
- A PageModel property named `File` hides `PageModel.File(...)`; the import page calls its upload `Statement`.
- Fold names before comparing (`PaymentMatcher.Fold`: ä→ae, ß→ss): banks write "Mueller" for "Müller".
- The text of an SVG logo in the PDF is set in **system fonts only** (not QuestPDF's): `InvoicePdf.SvgForPdf` turns a sans-serif font list into Lato, and the Dockerfile
  copies QuestPDF's `LatoFont/` to `/usr/share/fonts` (the renderer does not look in `/usr/local/share/fonts`). On Windows such text uses the Windows fonts.
- The e2e flow cleans up after itself (it reuses its "Testkonto", deletes the expense it uploads); issued invoices of its runs stay (they cannot be deleted).

## Git

Branches: `main` (release), `dev` (development). Commit and push **under the user's name** only: no `Co-Authored-By` trailer, no "Generated with" line.
Versions: release `<major>.<minor>.<build>-<date>`, dev `nightly-<build>-<date>`, local `local-<date>` (`Directory.Build.props`, set by the GitHub action).
