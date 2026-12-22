-- Invoices and expenses that are marked as paid although their bank bookings add up to another amount.
-- Earlier versions marked them as paid without comparing the amount. This list only reads (READ ONLY, rolled back at the end) and works with those versions too:
--
--   docker exec -i <database container> psql -U postgres -d matbill < scripts/check-bank-matches.sql
--
-- "difference" is what the bookings paid more (+) or less (-) than the document asks for, "automatic" says that MatBill assigned a booking by itself.
-- To correct one: Banking > the booking > "Zuordnung aufheben" opens the document again. The same list in MatBill: Banking, filter "Bezahlt, Betrag weicht ab".
BEGIN TRANSACTION READ ONLY;

WITH paid AS (
    SELECT 'invoice' AS kind, i."Number" AS number, i."RecipientName" AS party, i."GrossTotal" AS total, i."PaidDate" AS paid_on,
           sum(t."Amount") AS booked, count(*) AS bookings, bool_or(t."MatchedAutomatically") AS automatic, max(t."BookingDate") AS last_booking
    FROM "Invoice" i JOIN "BankTransaction" t ON t."InvoiceId" = i."Id"
    WHERE i."Status" = 'Paid' AND i."UpdateState" <> 0
    GROUP BY i."Id"
    UNION ALL
    SELECT 'expense', e."Number", e."Supplier", e."GrossAmount", e."PaidDate",
           -sum(t."Amount"), count(*), bool_or(t."MatchedAutomatically"), max(t."BookingDate")
    FROM "Expense" e JOIN "BankTransaction" t ON t."ExpenseId" = e."Id"
    WHERE e."Status" = 'Paid' AND e."UpdateState" <> 0
    GROUP BY e."Id"
)
SELECT CASE WHEN booked > total THEN 'too much'
            WHEN booked >= total - ceil(total * 3) / 100 THEN 'cash discount up to 3 %'
            ELSE 'TOO LITTLE' END AS finding,
       kind, number, party, total, booked, booked - total AS difference, automatic, bookings, last_booking, paid_on
FROM paid
WHERE booked <> total
ORDER BY booked >= total - ceil(total * 3) / 100, automatic DESC, abs(booked - total) DESC, number;

ROLLBACK;
