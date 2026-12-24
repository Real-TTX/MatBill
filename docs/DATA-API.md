# The tables for evaluations: `data.tables`

MatBi (the BI app of the family) reads MatBill through one small contract that any Mat app can offer. It is described in MatBi, `docs/DATA-CONTRACT.md`; this page says what
MatBill puts into it. Everything lies under `/api/provides/data.tables` and is **read only**.

Code: `Api/DataApi.cs` (the calls), `Services/DataTableService.cs` (tables, proposals, pages), texts `Resources/Texts/Data.json`, tests `DataApiTests`.

## Access

- The sign-in in the browser of the app API ([APP-API.md](APP-API.md#signing-in-a-device)), on its own path `/api/provides/data.tables/device/{start,poll}` and with its own scope
  (`DeviceLink.Scope = Data`): the confirm page says that the app may read these tables and change nothing. A device code of one path is worth nothing on the other.
- The key belongs to a client with `ApiClient.CanReadData` and no other right: `/api/v1` and `/api/app/v1` answer it `403`; the key of a program (ThixBill) gets `403 data_not_allowed` here.
- **Administrators allow it**, and they see everything in MatBill, so the tables are not filtered. The access is theirs (`ApiClient.AllowedByUserId`): when that person is deactivated or no longer
  an administrator, the key answers `401`. It also ends under *Einstellungen › API* (revoke) and when MatBi gives it back (`DELETE …/v1/access`).
- 600 calls a minute per address, then `429` with `Retry-After`; `no-store` on every answer.

## Tables

| Table | One row per | Marks and amounts |
|---|---|---|
| `customers` | customer | number, name, kind, postcode, city, country, since |
| `products` | product or service | item number, name, kind, unit, price, VAT rate, active |
| `invoices` | invoice, cancellation invoices and drafts included | `issued` (no for a draft), `open`, `cancelled`, `kind`, `status`; date, due, paid; `net`, `tax`, `gross` |
| `invoiceLines` | position | quantity, unit price, VAT rate, `net` (rounded to cents as `InvoiceMath` does), `issued` of its invoice |
| `payments` | money that came in for an invoice | `b<id>`: a booking assigned to it (date, amount); `i<id>`: an invoice marked as paid by hand without a booking, with its gross amount |
| `expenses` | receipt | supplier, category, `net`, `tax`, `gross`, paid, `toReview` |

Amounts are texts with a point (`"1234.56"`), never floating point numbers. Names, `status` and `kind` come in the language of `Accept-Language`; measures use the yes/no columns, not these words.

**Left out on purpose:** bank details (IBAN, purpose, counterparty), tax numbers, streets, mail addresses, phone numbers, contacts, notes, reasons of a cancellation, every free text of a document,
files. A new column needs the same thought; `DataApiTests` looks for such values in every table.

## Revenue, once

**Umsatz** is the sum of the **net amounts of all issued invoices, by the invoice date**:

`Umsatz = Σ net of invoices where issued = yes`

A cancelled invoice counts at its date and its cancellation invoice (negative) at its own date, so the pair is worth nothing together and a month that is closed does not change afterwards. Drafts do
not count. This is what the overview shows as *Umsatz 2026 (netto, ausgestellt)*; `The_revenue_is_the_one_matbill_shows` compares the two. The page of a customer shows the same invoices **gross**: that is
the measure *Umsatz brutto*. *Umsatz aus Positionen* adds up the positions and gives the same total; it exists because only positions know their product. *Offene Posten* = Σ gross where `open`,
*Kosten* = Σ net of the expenses (gross for a small business), both as on the overview. One difference: the overview counts from 1 January on without an end, "this year" in MatBi ends on 31 December,
so an invoice dated next year only counts there.

## Changes

`UpdateDate` is the clock (see the change feed of the app API): all rows by id, changes by (`UpdateDate`, id) up to the moment of the first page; the state stays 30 seconds behind. `invoiceLines` is replaced
per invoice (`replaceBy: invoiceId`): a changed position touches its invoice, so all of its positions come again. `gone` may name more than what is really gone (its rows then come on the pages).
What is deleted for good without a trace (a test invoice, a restored backup) shows in `total`: MatBi then loads everything again.
