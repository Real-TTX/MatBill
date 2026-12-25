using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace MatBill.Core.Banking;

/// <summary>
/// One booking of a bank statement, whatever it came from (CSV, CAMT, MT940, an online connection). <see cref="Amount"/> is signed: money that came in is positive.
/// </summary>
public sealed record StatementLine(
    DateOnly BookingDate,
    DateOnly? ValueDate,
    decimal Amount,
    string Currency,
    string? CounterpartyName,
    string? CounterpartyIban,
    string? Purpose,
    string? Reference = null,
    string? EndToEndId = null)
{
    /// <summary>The longest texts that are stored with a booking.</summary>
    public const int NameLength = 300;

    public const int IbanLength = 40;

    public const int PurposeLength = 2000;

    public const int EndToEndLength = 100;

    /// <summary>The bank gave <see cref="Reference"/> to this booking (CAMT, MT940, online); a column of a CSV may say the same at many bookings.</summary>
    public bool ReferenceIsOwn { get; init; }

    /// <summary>The bank names no day at all: <see cref="BookingDate"/> is the day it was read, another one every time.</summary>
    public bool DayIsGuessed { get; init; }

    /// <summary>The signed total of the entry this is a part of, when a batch was split; null for a booking of its own. Another export may have the total only.</summary>
    public decimal? BatchTotal { get; init; }

    /// <summary>
    /// How earlier versions of MatBill read this booking when they read it differently (the own company as the counterparty, a batch in wrong parts, an MT940 without its purpose): each entry is one way,
    /// with the bookings they made of it. What they stored is still known by it (<see cref="StatementDedup.Compare"/>).
    /// </summary>
    public IReadOnlyList<IReadOnlyList<StatementLine>> Earlier { get; init; } = [];

    /// <summary>
    /// What identifies a booking when the source gives no id of its own: date, amount, counterparty and purpose. Two equal bookings on one day are told apart
    /// by their place among the equal ones (<see cref="StatementDedup"/>).
    /// </summary>
    public string Fingerprint()
        => StatementDedup.Hash(string.Join('|', BookingDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), Amount.ToString("0.00", CultureInfo.InvariantCulture),
            Normalize(CounterpartyName), Normalize(CounterpartyIban), Normalize(Purpose)));

    /// <summary>The booking with its texts as long as they are stored.</summary>
    public StatementLine Cut() => this with
    {
        CounterpartyName = Cut(CounterpartyName, NameLength),
        CounterpartyIban = Cut(CounterpartyIban?.Replace(" ", "", StringComparison.Ordinal), IbanLength),
        Purpose = Cut(Purpose, PurposeLength),
        EndToEndId = Cut(EndToEndId, EndToEndLength),
    };

    private static string? Cut(string? text, int max) => text is { Length: var length } && length > max ? text[..max] : text;

    private static string Normalize(string? s) => Regex.Replace((s ?? "").ToLowerInvariant(), @"\s+", "");
}

/// <summary>A booking that is stored already, as far as a new file is compared with it.</summary>
public sealed record StoredBooking(string ImportKey, DateOnly BookingDate, decimal Amount, string? CounterpartyName, string? CounterpartyIban, string? Purpose, decimal? BatchTotal = null, string? EndToEndId = null)
{
    /// <summary>The same for a line of a file and for what was stored of it.</summary>
    internal string Fingerprint() => new StatementLine(BookingDate, null, Amount, "", CounterpartyName, CounterpartyIban, Purpose).Fingerprint();
}

/// <summary>
/// A line of a file next to what is stored. <see cref="Key"/> is the one to store it with; <see cref="MaybeTwice"/>: it is not known, but the same money may be there already,
/// written differently by another export.
/// </summary>
public sealed record ComparedLine(StatementLine Line, string Key, bool IsKnown, bool MaybeTwice);

/// <summary>
/// Keeps a booking from being imported twice, also when the same file (or an overlapping one) comes again, without losing one. A key is the fingerprint, with the reference of
/// the bank before it when there is one, then the number among equal bookings ("...:1", "...:2"): two equal coffee payments on one day stay two. The reference alone is no
/// key: many exports write the same one, or "NOTPROVIDED", at every booking.
/// </summary>
public static partial class StatementDedup
{
    /// <summary>How many days apart two exports may put the booking with one reference.</summary>
    public const int DaysAround = 7;

    /// <summary>What banks write where they have no reference, in letters and digits only.</summary>
    private static readonly HashSet<string> NoReference = new(StringComparer.Ordinal)
    {
        "notprovided", "nonref", "nichtangegeben", "keineangabe", "notavailable", "nichtverfuegbar", "nichtvorhanden", "none", "null", "na", "keine",
    };

    [GeneratedRegex("^ref:[0-9a-f]{32}:[0-9a-f]{32}:[0-9]+$")]
    private static partial Regex ReferenceKey();

    /// <summary>The reference in <paramref name="text"/>, or null when the bank says in any of the usual ways that there is none.</summary>
    public static string? Reference(string? text)
        => PaymentMatcher.Compact(text) is { Length: > 0 } said && !NoReference.Contains(said) && said.Any(c => c != '0') ? text!.Trim() : null;

    /// <summary>One key per line, as if nothing were stored yet.</summary>
    public static IReadOnlyList<string> Keys(IReadOnlyList<StatementLine> lines) => [.. Compare(lines, []).Select(c => c.Key)];

    /// <summary>
    /// Compares the lines of a file with the bookings of the account from <see cref="DaysAround"/> days before its first to as many after its last. Every stored booking
    /// stands for one line at most, so of two equal lines the second is new when only one is stored.
    /// <para>Versions up to December 2026 stored "ref:" and the reference alone and lost every further booking with it. Such a booking is known only when its content is the one of
    /// the line (as it is read now, or as they read it: <see cref="StatementLine.Earlier"/>); the other lines with this reference are the lost ones, and they are new.</para>
    /// </summary>
    /// <param name="lines">The bookings of the file.</param>
    /// <param name="stored">The bookings of the account.</param>
    /// <param name="elsewhere">The bookings of other accounts in the same time: a file of several accounts used to go into one.</param>
    public static IReadOnlyList<ComparedLine> Compare(IReadOnlyList<StatementLine> lines, IReadOnlyCollection<StoredBooking> stored, IReadOnlyCollection<StoredBooking>? elsewhere = null)
    {
        var free = new Dictionary<string, List<StoredBooking>>(StringComparer.Ordinal);
        foreach (var booking in stored)
        {
            var id = StoredId(booking);
            if (!free.TryGetValue(id, out var same)) { free[id] = same = []; }
            same.Add(booking);
        }

        // Takes a stored booking for each of the ids, or none at all. Two end-to-end ids that differ are two bookings, whatever else is the same.
        var unsure = new HashSet<string>(StringComparer.Ordinal);
        bool Take(IReadOnlyList<(string Id, string? EndToEnd)> wanted, bool asEarlier)
        {
            var taken = new List<(string Id, StoredBooking Booking)>();
            foreach (var (id, endToEnd) in wanted)
            {
                var fitting = free.GetValueOrDefault(id)?.Where(b => !asEarlier || endToEnd is null || b.EndToEndId is null || b.EndToEndId == endToEnd).ToList() ?? [];
                if (fitting.Count == 0)
                {
                    foreach (var (back, booking) in taken) { free[back].Add(booking); }
                    return false;
                }

                var found = fitting.Find(b => b.EndToEndId == endToEnd) ?? fitting[0];
                free[id].Remove(found);
                taken.Add((id, found));
            }

            // without an end-to-end id nobody can say which of two bookings that were read the same was stored
            if (asEarlier) { unsure.UnionWith(taken.Where(t => t.Booking.EndToEndId is null).Select(t => t.Id)); }
            return taken.Count > 0;
        }

        // The exact ones first, so that no other line takes their booking.
        var known = lines.Select(l => Take([(Id(l), l.Cut().EndToEndId)], asEarlier: false)).ToArray();
        for (var i = 0; i < lines.Count; i++)
        {
            known[i] = known[i] || Take([(EarlierId(lines[i]), lines[i].Cut().EndToEndId)], asEarlier: false)
                || lines[i].Earlier.Any(way => Take([.. way.Select(l => (EarlierId(l), l.Cut().EndToEndId))], asEarlier: true));
        }

        // The bank's own id on the same day over the same amount is the same booking, although the bank writes its texts differently today.
        for (var i = 0; i < lines.Count; i++)
        {
            if (!known[i] && lines[i] is { ReferenceIsOwn: true } line
                && free.Values.SelectMany(b => b).FirstOrDefault(b => (b.BookingDate == line.BookingDate || line.DayIsGuessed) && b.Amount == line.Amount && HasReference(b, line)) is { } same)
            {
                known[i] = free[StoredId(same)].Remove(same);
            }
        }

        var left = free.Values.SelectMany(b => b).ToList();
        var days = left.Select(b => (b.BookingDate, b.Amount)).ToHashSet();
        var batches = left.Where(b => b.BatchTotal is not null).Select(b => (b.BookingDate, b.BatchTotal!.Value)).ToHashSet();
        var others = (elsewhere ?? []).Where(b => (b.CounterpartyName ?? b.Purpose) is not null).Select(b => b.Fingerprint()).ToHashSet(StringComparer.Ordinal);
        bool MaybeTwice(StatementLine l) => days.Contains((l.BookingDate, l.Amount)) || batches.Contains((l.BookingDate, l.Amount))
            || (l.BatchTotal is { } total && days.Contains((l.BookingDate, total)))
            || left.Any(b => b.Amount == l.Amount && Math.Abs(b.BookingDate.DayNumber - l.BookingDate.DayNumber) <= DaysAround && HasReference(b, l))
            || l.Earlier.Any(way => way.Any(e => unsure.Contains(EarlierId(e))))
            || others.Contains(l.Cut().Fingerprint()) || l.Earlier.Any(way => way.All(e => others.Contains(e.Cut().Fingerprint())));

        var keys = stored.Select(b => b.ImportKey).ToHashSet(StringComparer.Ordinal);
        var result = new List<ComparedLine>(lines.Count);
        var numbers = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < lines.Count; i++)
        {
            var id = Id(lines[i]);
            var n = numbers.GetValueOrDefault(id);
            string key;
            do { key = $"{id}:{++n}"; } while (!known[i] && keys.Contains(key));
            numbers[id] = known[i] ? n - 1 : n;
            result.Add(new ComparedLine(lines[i], key, known[i], !known[i] && MaybeTwice(lines[i])));
        }

        return result;
    }

    /// <summary>A key without its number.</summary>
    private static string Id(StatementLine line) => Reference(line.Reference) is { } reference ? $"ref:{Hash(reference)}:{line.Fingerprint()}" : "fp:" + line.Fingerprint();

    /// <summary>What <see cref="StoredId"/> says of the booking an earlier version stored for this line.</summary>
    private static string EarlierId(StatementLine line)
        => string.IsNullOrWhiteSpace(line.Reference) ? "fp:" + line.Fingerprint() : $"ref:{line.Reference.Trim()}|{line.Cut().Fingerprint()}";

    private static string StoredId(StoredBooking booking)
        => IsReferenceAlone(booking.ImportKey) ? $"{booking.ImportKey}|{booking.Fingerprint()}" : booking.ImportKey[..Math.Max(booking.ImportKey.LastIndexOf(':'), 0)];

    private static bool IsReferenceAlone(string key) => key.StartsWith("ref:", StringComparison.Ordinal) && !ReferenceKey().IsMatch(key);

    private static bool HasReference(StoredBooking booking, StatementLine line)
        => Reference(line.Reference) is { } reference
            && (IsReferenceAlone(booking.ImportKey) ? booking.ImportKey.AsSpan(4).SequenceEqual(reference) : booking.ImportKey.StartsWith($"ref:{Hash(reference)}:", StringComparison.Ordinal));

    internal static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..32].ToLowerInvariant();
}

/// <summary>The purpose of a SEPA transfer as banks write it: tags such as "EREF+", "SVWZ+", "MREF+" are taken apart.</summary>
public static partial class SepaPurpose
{
    private const string Tags = @"(EREF|KREF|MREF|CRED|DEBT|SVWZ|ABWA|ABWE|IBAN|BIC|COAM|OAMT)\+";

    // Not within a word of letters. Upper case only, as banks write the tags.
    [GeneratedRegex("(?<![A-Za-z])" + Tags)]
    private static partial Regex TagRegex();

    [GeneratedRegex("^" + Tags)]
    private static partial Regex FirstTagRegex();

    /// <summary>
    /// The pieces of a purpose (subfields or lines of MT940) as one text. A piece that begins with a tag stands apart from what is before it ("EREF+NOTPROVIDED", "SVWZ+..."); all
    /// others follow without a space, because banks cut words and numbers in two.
    /// </summary>
    public static string Join(IEnumerable<string> pieces) => string.Concat(pieces.Select(p => FirstTagRegex().IsMatch(p) ? " " + p : p)).TrimStart();

    /// <summary>The text of the purpose ("SVWZ+") without the other tags; the whole text when it has no tags.</summary>
    public static string Clean(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return "";
        }

        var tags = Split(text);
        if (tags.Count == 0)
        {
            return Squeeze(text);
        }

        return tags.TryGetValue("SVWZ", out var svwz) ? svwz : Squeeze(TagRegex().Split(text)[0]);
    }

    /// <summary>The end-to-end reference ("EREF+"), or null when there is none or it says NOTPROVIDED.</summary>
    public static string? EndToEnd(string? text)
        => text is not null && Split(text).TryGetValue("EREF", out var eref) ? StatementDedup.Reference(eref) : null;

    public static Dictionary<string, string> Split(string text)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var matches = TagRegex().Matches(text);
        for (var i = 0; i < matches.Count; i++)
        {
            var start = matches[i].Index + matches[i].Length;
            var end = i + 1 < matches.Count ? matches[i + 1].Index : text.Length;
            result[matches[i].Groups[1].Value.ToUpperInvariant()] = Squeeze(text[start..end]);
        }

        return result;
    }

    public static string Squeeze(string text) => Regex.Replace(text, @"\s+", " ").Trim();
}
