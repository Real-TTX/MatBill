# The app API: MatBill as the library of an app

ThixBill (the desktop app) opens a MatBill server as its library: the documents stay in MatBill, the one place where numbers are given; ThixBill
lists, edits, issues and cancels them through this API. It lives next to the invoice requests of other programs (`/api/v1`, [API.md](API.md)) and
shares their keys, rate limit and errors. The JSON is **ThixBill's library format** (ThixBill `src/ThixBill.Core/Models/Billing.cs` and
`Company.cs`): camelCase, enums as their names (`"Invoice"`, `"Draft"`), dates `yyyy-MM-dd`, times ISO 8601 UTC, `revision` a number. ThixBill's side
of the contract is its `docs/MATBILL-API.md`; the differences listed under [What MatBill cannot do](#what-matbill-cannot-do) are written there too.

Code: `Api/AppApi.cs` (the group and its filter), `Services/AppLibraryService.cs` (the logic, testable without HTTP), `Services/AppRecords.cs`
(the records), tests `tests/MatBill.Tests/Integration/AppApiTests.cs`.

## Access

The usual way is the **sign-in in the browser** ([below](#signing-in-a-device)): ThixBill shows a code, an administrator allows it in MatBill and
the app gets its own key; nobody copies a key. By hand: *Einstellungen › API*: a client with the right **„Darf wie ein Programm alles lesen und ändern (ThixBill)“** (`ApiClient.CanUseApp`, "May read
and change everything like a program"). The right is independent of the rights of `/api/v1` (a ThixBill client needs none of them). Its key
(`mbk_…`, shown once) goes into ThixBill's library form. Every call: `Authorization: Bearer mbk_…` (or `X-Api-Key`).

- no key, a wrong one, a revoked client: `401 invalid_key`; a client without the right: `403 app_not_allowed`;
- `Cache-Control: no-store`, at most **120 calls a minute per address** (the limit of `/api/v1`, counted together), then `429 rate_limited`;
- errors are JSON: `{ "error": "<code>", "message": "<English sentence>", "problems": ["…"], "current": { … } }` (`problems` for a record with
  problems, `current` for a conflict); any unknown path is a JSON `404 not_found`;
- every change is made **as the client** (`RunAs(null, "API: <name>")`): the activity log names it ("API: ThixBill auf ANNA-PC").

### Signing in a device

RFC 8628 in short, as MatPhoto and MatPaper do it for their apps (`Services/AppSignInService.cs`, page `Pages/Admin/Api/Link`, tests
`DeviceSignInTests`). The two calls need no key and have their own rate limit (`app-device`, 60 a minute per address).

1. `POST /api/app/v1/device/start` `{ "client": "thixbill", "deviceName": "ANNA-PC" }` →
   `200 { "deviceCode", "userCode": "WXYZ-1234", "verificationUrl", "interval": 5, "expiresIn": 600 }`. `deviceCode` is the app's secret (only its
   SHA-256 is kept, table `DeviceLink`); `verificationUrl` is `<public address>/Admin/Api/Link?code=WXYZ-1234`.
2. The app shows `userCode` and opens `verificationUrl`. The page is behind the normal sign-in, **administrators only** (the address with the code
   survives the sign-in); it names the app and the computer and shows the code to compare: *Erlauben* / *Ablehnen*. Without a code, or under
   *Einstellungen › API › Gerät verbinden*, the code is typed (case and dash do not matter).
3. `POST /api/app/v1/device/poll` `{ "deviceCode" }` every `interval` seconds: `428 authorization_pending` while it waits, **`200 { "token":
   "mbk_…", "accountName" }` once** when allowed, `400 access_denied` when denied, `400 expired_token` when expired (10 minutes), unknown or fetched
   already.

The key belongs to a new client named „ThixBill · ANNA-PC“ (`ApiClient.App`, `ApiClient.DeviceName`) with the app right only. It is listed under
*Einstellungen › API* (pill „Gerät“) and revoked there like any other. A new sign-in of the same app on the same computer revokes the client it had.
At most 50 connected devices. MatBi signs in the same way on another path and gets a key that only reads tables ([DATA-API.md](DATA-API.md)). A MatBill from before this answers `device/start` with `401 invalid_key`.

## Identities and revisions

- Every record has a GUID `id`: the column `AppId` (uuid, unique over all rows including the deleted ones, default `gen_random_uuid()`, made for
  every existing row by the migration `AppApi`) of `Customer`, `Product`, `Invoice`, `Quote`, `RecurringInvoice`, `Expense`. A **`PUT` of an unknown
  id creates** the record with that id, so an app saves a record it made offline in one call. The id of a deleted record is not used again:
  `409 deleted`.
- `revision` = the ticks of `UpdateDate`. `MbDbContext` keeps it **strictly growing** (microseconds, as PostgreSQL stores them; never the same or an
  earlier value than before) and moves it when a position of a document or series template changes (the document is marked modified). A `PUT`
  carries the revision it started from; **any other revision** answers `409 conflict` with `current` (the record as it is now), nothing is saved.
  The row is locked (`SELECT … FOR UPDATE`) while a `PUT` checks and saves; two creates of the same id at once end in the unique index and the
  second gets the conflict with the first.
- Numbers (customers, invoices, quotes, the receipt numbers of expenses) are always MatBill's: a `number` sent by the app is ignored (a product's
  `number` is its item number and is kept).

## Calls

Base address `https://<matbill>/api/app/v1`.

| Call | Answer |
|---|---|
| `GET /info` | `{ "server": "MatBill", "version": "…", "client": "<name of the client>", "smallBusiness": false }` |
| `GET /company` | the company in ThixBill's `Company` shape, from the settings (read only) |
| `GET /company/logo` | the logo (`image/png`, `image/jpeg`, `image/svg+xml`) or `404` |
| `GET /changes?since=<cursor>` | what changed after the cursor (empty: everything) – below |
| `PUT /customers/{id}` · `DELETE /customers/{id}` | create or change → the customer; soft delete (`409 in_use` while a draft invoice or quote or a series that is not ended uses it) |
| `PUT /products/{id}` · `DELETE /products/{id}` | the same for products (the `number` is the item number) |
| `PUT /documents/{id}` | create or change a **draft** invoice or quote (`409 not_draft` for an issued one, `422 type_mismatch` when the type would change) |
| `DELETE /documents/{id}` | deletes a draft (`409 not_draft`) |
| `POST /documents/{id}/issue` | issues: number, date, the stored PDF (ZUGFeRD as set in MatBill) → the document; `422 not_issuable` with `problems` |
| `POST /documents/{id}/cancel` `{ "reason": "…" }` | cancels an issued invoice → `{ "cancelled": {…}, "cancellation": {…} }` (`409 not_cancellable`) |
| `POST /documents/{id}/payments` `{ Payment }` | marks an open invoice paid on the payment's date; an amount below the total is `422 partial_not_supported` (`409 not_open`) → the document |
| `DELETE /documents/{id}/payments/{paymentId}` | takes the payment back (open again) → the document |
| `POST /documents/{id}/status` `{ "status": "Accepted" \| "Declined" \| "Open" }` | the answer to an issued quote (`Open` takes an answer back) → the document |
| `POST /documents/{id}/invoice` | a draft invoice from an issued quote (once: `409 already_invoiced`; the quote becomes `Invoiced`) → the invoice |
| `POST /documents/{id}/sent` | notes that an issued document was sent (`409 not_issued` for a draft) → the document |
| `GET /mail` | `{ "available": true, "via": "smtp" \| "matcloud" \| "none" }`: whether MatBill sends mail now, and which way (Settings › Email: its own mail server, else MatCloud) |
| `POST /documents/{id}/mail` `{ "to"?, "cc"?, "subject"?, "text"? }` | sends an issued invoice or quote with its stored PDF through MatBill (MatDesign docs/CLOUD.md section 3: ThixBill sends through the server of its library), with the service of the send page: the attempt is in the history of the invoice and the activity log, the document counts as sent. Empty fields take the address of the document and the texts of the settings → the document. `409 not_issued` for a draft, `422 no_address`, `503 mail_unavailable` when nothing is set up, `502 send_failed` with the reason in words (of the mail server or of MatCloud) |
| `GET /documents/{id}/pdf` | the stored PDF of an issued document; of a draft a fresh one with the stamp ENTWURF |
| `PUT /recurring/{id}` · `DELETE /recurring/{id}` | the template of a series (MatBill runs it) → the series; delete removes it (its invoices stay) |
| `PUT /expenses/{id}` · `DELETE /expenses/{id}` | expenses (a delete opens a bank transaction that paid it again, as the page does) |
| `POST /expenses/{id}/receipts` (multipart field `file`) | stores the receipt file (PDF, PNG, JPEG, XML, HEIC, WebP, ≤ 20 MB; else `422 invalid_file`) → the expense |
| `GET /expenses/{id}/receipts/{name}` | the file of the receipt `name` (as `receipts` names it) |

A `DELETE` answers `204`. Bodies are JSON (at most 4 MB). Problems of a record answer `422 invalid_request` with `problems` (the messages of the
services, in the language of the request; the codes are stable).

Everything goes through the services the pages use, so the rules are those of the interface: `InvoiceService.Apply` + `LinkCustomerAsync` (a typed
recipient becomes a customer), `CheckIssuable` + `IssueAsync`, `CancelAsync`, `MarkPaidAsync` / `ReopenAsync`, `MarkSentAsync`; `QuoteService.Apply`,
`IssueAsync`, `AnswerAsync`, `ReopenAsync`, `ToInvoiceAsync`, `MarkSentAsync`; `RecurringService.ApplyAsync` + `RescheduleAsync` (and `PauseAsync`,
`ResumeAsync`, `EndAsync` when `status` changes); `ExpenseService.SaveAsync`, `AttachAsync`; `NumberService` for every number.

### The change feed

```json
{
  "cursor": "639011234567890120",
  "full": false,
  "hasMore": false,
  "customers": [ { Customer } ],
  "products": [ { Product } ],
  "documents": [ { BillDocument } ],
  "recurring": [ { RecurringInvoice } ],
  "expenses": [ { Expense } ],
  "deleted": [ { "kind": "Customer", "id": "…" } ]
}
```

- Without `since`, or with a cursor MatBill does not know (not a number, in the future): `full: true` and the whole library (no `deleted`); the app
  replaces its index.
- With a cursor: every record whose `UpdateDate` is after it, and in `deleted` (`kind`: `Customer`, `Product`, `Document`, `Recurring`, `Expense`) the
  records deleted since (soft deletes; a test invoice deleted for good is found through `DeletedDocument.AppId`).
- At most **2000** records per answer, oldest first; then `hasMore: true` and the cursor of the last one: ask again at once. Records saved at the same
  moment as the last one all come along (a cursor never splits a moment).
- The cursor (ticks) stays **30 seconds behind the clock** (`AppLibraryService.FeedOverlap`): a save that took its time before and committed after an
  answer is still found. What changed within the last 30 seconds therefore comes again with the same `revision` – an app takes that as no change.

## Opening a record in the web interface

`GET https://<matbill>/Open/{kind}/{id}` is a page of the interface, not of the API (no key, the normal sign-in of a person): it redirects to the
edit page of the record with the app id `id`, so an app opens an item in the browser without knowing MatBill's row ids (ThixBill's
„In MatBill öffnen“).

| `kind` | Record | Redirects to |
|---|---|---|
| `invoice` | `Invoice` (a ThixBill document of type `Invoice` or `Cancellation`) | `/Invoices/Edit?id=<row id>` |
| `quote` | `Quote` (type `Quote`) | `/Quotes/Edit?id=<row id>` |
| `customer` | `Customer` | `/Customers/Edit?id=<row id>` |
| `expense` | `Expense` | `/Expenses/Edit?id=<row id>` |
| `product` | `Product` | `/Products/Edit?id=<row id>` |
| `recurring` | `RecurringInvoice` | `/Recurring/Edit?id=<row id>` |

- The same access as the edit pages: a signed-in administrator or user; somebody who is not signed in goes to the sign-in page and comes back to
  the record after it (also for an id that does not exist: nothing is told before the sign-in).
- The record is looked up as the edit page looks it up: an unknown `kind`, an unknown id, the id of another kind or a deleted record answer the
  normal not-found page (`404`). `kind` is read in any case; `id` is any form of a uuid (anything else: `404`).
- `Cache-Control: private, no-store`; the service worker keeps no copy of a redirect.

Code: `Services/AppRecordLinks.cs` (`EditPathAsync`, the kinds), the endpoint in `Program.cs`, tests `tests/MatBill.Tests/Integration/OpenTests.cs`.

## How MatBill maps its data

- `BillDocument.type`: `Invoice` / `Cancellation` = a MatBill invoice (`Kind`), `Quote` = a MatBill quote. A cancellation is only made by `cancel`
  (`PUT` with `Cancellation`: `422`).
- `status` as MatBill names it: invoices `Draft`, `Open`, `Paid`, `Cancelled` (a cancellation invoice is `Paid` at once: it settles the pair), quotes
  `Draft`, `Open`, `Accepted`, `Declined`, `Invoiced`.
- `terms` = `PaymentTerms` of an invoice, `Terms` of a quote; `date` = `InvoiceDate` / `QuoteDate`; a quote's validity in days is
  `validUntil - date` (1 to 365; without `validUntil` the default of the settings).
- `payments`: a paid invoice has **one** payment: id made from the document's id (`AppLibraryService.PaymentIdOf`, the same in every answer), date
  `PaidDate`, amount the total, method "Überweisung".
- `customerId`, `productId` of positions, `cancelsId`, `cancellationId`, `quoteId`, `invoiceId`, `recurringId` are the app ids of those records.
- `recipient.vatId` and `recipient.customerNumber` come from the customer (read only).
- Expenses: `receiptNumber` = the supplier's invoice number; `receipts` = the name of the stored receipt file.
- `updatedBy`: the name of the MatBill user who changed it last; "MatBill" for changes of the API or the scheduler (the activity log names the client).

## What MatBill cannot do

These fields of ThixBill's format are not kept by MatBill (answered as written here, ignored when sent):

| Field | MatBill |
|---|---|
| `Customer.isArchived` | no archived customers: always `false` |
| `BillDocument.note` | no internal note on documents: always `""` |
| `BillDocument.recipient.vatId` | no VAT id on the document: the customer's (read only) |
| `BillDocument.buyerReference`, `serviceFrom`, `serviceTo` of a **quote** | a quote has none: empty (kept for invoices) |
| `BillDocument.paymentTermDays` of a quote | the invoice default of the settings (a quote has a validity, `validUntil`) |
| `Payment.id`, `method`, `note` | one payment per paid invoice, id made by MatBill, method "Überweisung", no note; part payments are refused (`422 partial_not_supported`) |
| `RecurringInvoice.issueAutomatically` | MatBill issues every invoice of a series at once: always `true` |
| `RecurringInvoice.recipient` | a series takes its customer's address when it runs: the customer's address (read only); `customerId` is required (`422 unknown_customer`) |
| `Expense.paymentMethod` | not kept: always "Überweisung" |
| `Expense.receipts` | one file per expense: a new upload takes the place of the one before |
| `Expense.category` | must be one of MatBill's categories (`GET /company` → `expenseCategories`), else "Sonstiges" |
| `Expense` amounts | kept as sent when `netAmount + taxAmount = grossAmount`, else worked out from the gross (from the net without one) |
| `Company` | read only; `revision` = the time of MatBill's settings file, `quoteClosingText` = the closing text of the invoices |
| `DocumentLine.productId` | a product MatBill does not know is dropped from the position (the position stays) |

## Not there (yet)

- Changing the company (settings) or the logo through the API.
- Part payments: refused here. In banking the bookings of an invoice add up until they pay it; an app sees nothing of that, the invoice is `Open` without `payments` until then.
- A push of changes: the app asks `/changes` every few seconds.
