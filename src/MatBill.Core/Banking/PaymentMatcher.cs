using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;

namespace MatBill.Core.Banking;

/// <summary>
/// Something a payment can settle: an open invoice (money comes in) or an open expense (money goes out). <see cref="Amount"/> is positive, <see cref="Paid"/> is
/// what earlier bookings paid of it.
/// </summary>
public sealed record OpenItem(long Id, string Kind, string? Number, decimal Amount, string? PartyName, DateOnly Date, string? PartyIban = null, decimal Paid = 0)
{
    /// <summary>What is still to pay.</summary>
    public decimal Rest => Amount - Paid;
}

/// <summary>A booking as the matcher sees it.</summary>
public sealed record PaymentInfo(decimal Amount, DateOnly Date, string? Name, string? Iban, string? Purpose);

/// <summary>
/// An item the booking could pay, its points and why. <see cref="Reasons"/> are text keys of the interface (<see cref="MatchReason"/>), translated by the page;
/// <see cref="MatchReason.Number"/> takes the number of the item as its argument. <see cref="AmountFits"/>: the booking settles the item, with nothing left over.
/// </summary>
public sealed record MatchCandidate(OpenItem Item, int Score, IReadOnlyList<string> Reasons, bool AmountFits);

/// <summary>The reasons of a match as text keys (Core has no localizer: the Banking pages translate them).</summary>
public static class MatchReason
{
    /// <summary>The number of the item is in the purpose; the text takes the number as {0}.</summary>
    public const string Number = "Banking.Reason.Number";

    public const string ExactAmount = "Banking.Reason.ExactAmount";

    public const string OnlyItemWithAmount = "Banking.Reason.OnlyItemWithAmount";

    public const string CashDiscount = "Banking.Reason.CashDiscount";

    public const string PartnerIban = "Banking.Reason.PartnerIban";

    public const string PartnerName = "Banking.Reason.PartnerName";

    public const string PaidBeforeDocument = "Banking.Reason.PaidBeforeDocument";

    /// <summary>The purpose seems to name another document: a person has to decide.</summary>
    public const string OtherNumber = "Banking.Reason.OtherNumber";
}

/// <summary>
/// Finds what a booking pays. Each open item gets points: its number in the purpose (60), the exact amount still to pay (40), that amount after a discount of
/// up to 3 % (15), the name or the IBAN of the counterparty (25), the only open item with this amount (20); a payment long before the item was written loses 30.
/// A booking is assigned by itself when the best item has 80 points or more and 20 more than the second, and only when its amount settles that item: with any
/// other amount the item is a suggestion, however clear the number and the name are. In doubt it stays a suggestion too: when the purpose seems to name another
/// document (<see cref="DocumentNumbers"/>), and when the money came before the document was written and does not name it.
/// </summary>
public static partial class PaymentMatcher
{
    public const int AutoThreshold = 80;

    public const int AutoMargin = 20;

    /// <summary>The largest cash discount ("Skonto") a payment may take off and still settle the item.</summary>
    public const decimal MaxCashDiscount = 0.03m;

    /// <summary>For how many of the best items the purpose is searched for other numbers: the rest is far from being assigned.</summary>
    private const int CheckedForOtherNumbers = 5;

    /// <summary>The numbers of the open items taken apart, once for all bookings of a statement.</summary>
    private static readonly ConditionalWeakTable<OpenItem, DocumentNumbers> Numbers = [];

    private static readonly HashSet<string> Noise = new(StringComparer.Ordinal)
    {
        "gmbh", "ag", "kg", "ug", "ohg", "gbr", "ek", "e", "k", "co", "und", "the", "ltd", "inc", "mbh", "haftungsbeschrankt", "herr", "frau", "dr", "von", "der", "die", "das", "partner",
    };

    public static IReadOnlyList<MatchCandidate> Candidates(PaymentInfo payment, IEnumerable<OpenItem> items)
    {
        var list = items.Where(i => i.Rest > 0).ToList();
        var amount = Math.Abs(payment.Amount);
        var purpose = Compact(payment.Purpose);
        var nameTokens = Tokens(payment.Name);
        var sameAmount = list.Count(i => i.Rest == amount);
        var result = new List<MatchCandidate>();

        foreach (var item in list)
        {
            var score = 0;
            var reasons = new List<string>();
            var fits = Fits(item.Amount, item.Paid, amount);
            if (!string.IsNullOrWhiteSpace(item.Number) && Compact(item.Number) is { Length: >= 4 } number && purpose.Contains(number, StringComparison.Ordinal))
            {
                score += 60;
                reasons.Add(MatchReason.Number);
            }

            if (item.Rest == amount)
            {
                score += 40;
                reasons.Add(MatchReason.ExactAmount);
                if (sameAmount == 1)
                {
                    score += 20;
                    reasons.Add(MatchReason.OnlyItemWithAmount);
                }
            }
            else if (fits)
            {
                score += 15;
                reasons.Add(MatchReason.CashDiscount);
            }

            var iban = (payment.Iban ?? "").Replace(" ", "", StringComparison.Ordinal);
            if (iban.Length > 10 && string.Equals(iban, item.PartyIban?.Replace(" ", "", StringComparison.Ordinal), StringComparison.OrdinalIgnoreCase))
            {
                score += 25;
                reasons.Add(MatchReason.PartnerIban);
            }
            else if (NameMatches(nameTokens, Tokens(item.PartyName)) || NameMatches(Tokens(item.PartyName), Tokens(payment.Purpose), all: true))
            {
                score += 25;
                reasons.Add(MatchReason.PartnerName);
            }

            if (payment.Date < item.Date.AddDays(-7))
            {
                score -= 30;
                reasons.Add(MatchReason.PaidBeforeDocument);
            }
            else if (payment.Date < item.Date && !reasons.Contains(MatchReason.Number))
            {
                reasons.Add(MatchReason.PaidBeforeDocument);
            }

            if (score >= 25)
            {
                result.Add(new MatchCandidate(item, score, reasons, fits));
            }
        }

        var said = Fold(payment.Purpose);
        return
        [
            .. result.OrderByDescending(c => c.Score).ThenBy(c => Math.Abs(c.Item.Date.DayNumber - payment.Date.DayNumber))
                .Select((c, i) => i < CheckedForOtherNumbers && Numbers.GetValue(c.Item, o => new DocumentNumbers(Fold(o.Number))).NamesAnother(said) ? c with { Reasons = [.. c.Reasons, MatchReason.OtherNumber] } : c),
        ];
    }

    /// <summary>
    /// Whether a payment settles an item of which <paramref name="paid"/> was paid before: it pays all that is left, or all but a cash discount (rounded up to
    /// the cent, as payers do). An item that is open although that much was paid before waits for its full rest: somebody did not accept the discount.
    /// </summary>
    public static bool Settles(decimal total, decimal paid, decimal amount)
    {
        var enough = total - Math.Ceiling(total * MaxCashDiscount * 100) / 100;
        return paid + amount >= total || (paid < enough && paid + amount >= enough);
    }

    /// <summary>Whether a payment settles an item and nothing is left over: only then it is assigned without asking.</summary>
    public static bool Fits(decimal total, decimal paid, decimal amount) => paid + amount <= total && Settles(total, paid, amount);

    /// <summary>Whether a candidate is sure on its own: enough points, the amount fits and nothing speaks against it.</summary>
    public static bool IsClear(MatchCandidate c)
        => c.Score >= AutoThreshold && c.AmountFits && !c.Reasons.Contains(MatchReason.OtherNumber)
            && (!c.Reasons.Contains(MatchReason.PaidBeforeDocument) || c.Reasons.Contains(MatchReason.Number));

    /// <summary>The item to assign without asking, or null when none is clear enough, the amount does not fit or something speaks against it.</summary>
    public static MatchCandidate? Auto(IReadOnlyList<MatchCandidate> candidates)
    {
        if (candidates.Count == 0 || !IsClear(candidates[0]))
        {
            return null;
        }

        return candidates.Count == 1 || candidates[0].Score - candidates[1].Score >= AutoMargin ? candidates[0] : null;
    }

    /// <summary>Letters and digits only, lower case: "RE-2026 / 0042" and "re20260042" are the same.</summary>
    public static string Compact(string? text) => NonAlnum().Replace(Fold(text), "");

    private static HashSet<string> Tokens(string? text)
        => [.. Separators().Split(Fold(text)).Where(t => t.Length >= 3 && !Noise.Contains(t))];

    /// <summary>The words of a name are found: at least half of them (or all of the item's in the purpose, with <paramref name="all"/>).</summary>
    private static bool NameMatches(HashSet<string> a, HashSet<string> b, bool all = false)
    {
        if (a.Count == 0 || b.Count == 0)
        {
            return false;
        }

        var common = a.Count(b.Contains);
        return all ? common == a.Count : common * 2 >= Math.Min(a.Count, b.Count) && common > 0;
    }

    internal static string Fold(string? text)
    {
        // German spelling first: "Müller" and "Mueller" are the same name.
        var s = (text ?? "").ToLowerInvariant().Replace("ß", "ss", StringComparison.Ordinal).Replace("ä", "ae", StringComparison.Ordinal)
            .Replace("ö", "oe", StringComparison.Ordinal).Replace("ü", "ue", StringComparison.Ordinal).Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(s.Length);
        foreach (var c in s)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
            {
                sb.Append(c);
            }
        }

        return sb.ToString();
    }

    [GeneratedRegex("[^a-z0-9]")]
    private static partial Regex NonAlnum();

    [GeneratedRegex("[^a-z0-9]+")]
    private static partial Regex Separators();
}
