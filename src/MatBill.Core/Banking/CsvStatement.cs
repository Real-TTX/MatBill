using System.Globalization;
using System.Text;
using MatBill.Domain.Billing;

namespace MatBill.Core.Banking;

/// <summary>A CSV file as rows of fields: the header row (found below any lines a bank writes before it) and the data rows.</summary>
public sealed record CsvTable(IReadOnlyList<string> Headers, IReadOnlyList<string[]> Rows, char Delimiter)
{
    /// <summary>The line of the file each row begins in.</summary>
    public IReadOnlyList<int> RowLines { get; init; } = [];

    /// <summary>The IBANs the bank writes above the header: the account of the file.</summary>
    public IReadOnlyList<string> Above { get; init; } = [];

    public int LineOf(int row) => row < RowLines.Count ? RowLines[row] : row + 1;
}

/// <summary>Which column holds what. Columns are indexes into <see cref="CsvTable.Headers"/>; null means the file has no such column.</summary>
public sealed class CsvMapping
{
    public int? BookingDate { get; set; }

    public int? ValueDate { get; set; }

    /// <summary>One column with a signed amount ...</summary>
    public int? Amount { get; set; }

    /// <summary>... or two columns, money out and money in (both written without sign or with).</summary>
    public int? Debit { get; set; }

    public int? Credit { get; set; }

    /// <summary>A column that says "S"/"H" or "Soll"/"Haben" or "D"/"C" for the amount (some banks write the sign there).</summary>
    public int? DebitCreditMark { get; set; }

    /// <summary>The counterparty; with <see cref="Payee"/> beside it the payer.</summary>
    public int? Name { get; set; }

    /// <summary>Who was paid, when the file names both sides in two columns: money that goes out has its counterparty here, money that comes in at <see cref="Name"/>.</summary>
    public int? Payee { get; set; }

    public int? Iban { get; set; }

    /// <summary>The purpose; several columns are joined (some banks split it over many).</summary>
    public List<int> Purpose { get; set; } = [];

    public int? Currency { get; set; }

    public int? Reference { get; set; }

    /// <summary>Turn every amount around (a credit card statement that writes charges as positive numbers).</summary>
    public bool InvertSign { get; set; }

    /// <summary>Skip a row when this column says the booking is not final ("vorgemerkt", "pending").</summary>
    public int? Status { get; set; }

    public CsvMapping Copy() => (CsvMapping)MemberwiseClone();

    public bool IsUsable => BookingDate is not null && (Amount is not null || Debit is not null || Credit is not null);
}

/// <summary>
/// A problem of a statement file as a text key and its arguments in one string (Core has no localizer, and the list of problems stays a list of strings):
/// the key, then each argument after a unit separator. <see cref="Split"/> takes it apart again; a text without the separator is a key or a finished text.
/// </summary>
public static class StatementProblem
{
    public const char Separator = '\u001F';

    public const string MissingColumns = "Banking.Problem.MissingColumns";

    /// <summary>{0} the line of the file, {1} the text that is not a date.</summary>
    public const string BadDate = "Banking.Problem.BadDate";

    /// <summary>{0} the line of the file: a booking without a date.</summary>
    public const string NoDate = "Banking.Problem.NoDate";

    /// <summary>{0} the line of the file, {1} the text that is not a number.</summary>
    public const string BadAmount = "Banking.Problem.BadAmount";

    /// <summary>{0} the line of the file: a booking without an amount.</summary>
    public const string NoAmount = "Banking.Problem.NoAmount";

    /// <summary>{0} the line of the file: a booking that does not say its account, in a file of several.</summary>
    public const string NoAccount = "Banking.Problem.NoAccount";

    /// <summary>{0} the account the file belongs to: it is another one than the chosen one.</summary>
    public const string OtherAccount = "Banking.Problem.OtherAccount";

    /// <summary>The file has several accounts, and none of them is known to be the chosen one.</summary>
    public const string SeveralAccounts = "Banking.Problem.SeveralAccounts";

    /// <summary>A booking without a readable date: <paramref name="text"/> is what stands there.</summary>
    public static string Date(int line, string? text) => string.IsNullOrWhiteSpace(text) ? Of(NoDate, line) : Of(BadDate, line, Short(text));

    /// <summary>A booking without a readable amount: <paramref name="text"/> is what stands there.</summary>
    public static string Amount(int line, string? text) => string.IsNullOrWhiteSpace(text) ? Of(NoAmount, line) : Of(BadAmount, line, Short(text));

    private static string Short(string text) => text.Trim() is { Length: > 60 } t ? t[..60] + "…" : text.Trim();

    public static string Of(string key, params object?[] arguments)
        => arguments.Length == 0
            ? key
            : key + Separator + string.Join(Separator, arguments.Select(a => (Convert.ToString(a, CultureInfo.InvariantCulture) ?? "").Replace(Separator, ' ')));

    public static (string Key, string[] Arguments) Split(string problem)
    {
        var parts = problem.Split(Separator);
        return (parts[0], parts[1..]);
    }
}

/// <summary>Reads the CSV exports of any bank: the delimiter, the encoding, the header row, the columns, German or English numbers and dates.</summary>
public static class CsvStatement
{
    private static readonly char[] Delimiters = [';', ',', '\t', '|'];

    /// <summary>The text of a file: UTF-8 when it is valid UTF-8 (with or without BOM), else Windows-1252, which most German banks still write.</summary>
    public static string Decode(byte[] bytes)
    {
        try
        {
            return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes).TrimStart('﻿');
        }
        catch (DecoderFallbackException)
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding(1252).GetString(bytes);
        }
    }

    public static CsvTable Read(string text)
    {
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var delimiter = DetectDelimiter(lines);
        var numbers = new List<int>();
        var all = Parse(lines, delimiter, numbers);
        var filled = Enumerable.Range(0, all.Count).Where(i => all[i].Any(f => f.Length > 0)).ToList();
        var records = filled.ConvertAll(i => all[i]);
        if (records.Count == 0)
        {
            return new CsvTable([], [], delimiter);
        }

        // The header is the first row (of the first 40) that has the most fields and is followed by a row with a date in it: banks put account details above it.
        var width = records.Take(40).Max(r => r.Length);
        var header = 0;
        for (var i = 0; i < Math.Min(records.Count - 1, 40); i++)
        {
            if (records[i].Length >= Math.Max(3, width - 1) && !records[i].Any(f => TryDate(f, out _)) && records[i + 1].Any(f => TryDate(f, out _)))
            {
                header = i;
                break;
            }
        }

        var headers = records[header].Select(h => h.Trim()).ToArray();

        // A short row is a remark of the bank, unless it begins with a day: then the file broke off in a booking, which has to be named.
        var rows = Enumerable.Range(header + 1, records.Count - header - 1).Where(i => records[i].Length >= Math.Min(headers.Length, 3) || TryDate(records[i][0], out _)).ToList();
        return new CsvTable(headers, [.. rows.Select(i => records[i])], delimiter)
        {
            RowLines = [.. rows.Select(i => numbers[filled[i]])],
            Above = [.. records.Take(header).SelectMany(r => r).Select(StatementAccounts.Id).OfType<string>().Where(IbanCheck.IsValid).Distinct(StringComparer.Ordinal)],
        };
    }

    private static char DetectDelimiter(string text)
    {
        var sample = text.Split('\n').Where(l => l.Length > 0).Take(30).ToList();
        return Delimiters.OrderByDescending(d => sample.Select(l => CountOutsideQuotes(l, d)).Where(c => c > 0).GroupBy(c => c).Select(g => g.Count() * g.Key).DefaultIfEmpty(0).Max()).First();
    }

    private static int CountOutsideQuotes(string line, char d)
    {
        var count = 0;
        var quoted = false;
        foreach (var c in line)
        {
            if (c == '"') { quoted = !quoted; }
            else if (c == d && !quoted) { count++; }
        }

        return count;
    }

    /// <summary>RFC 4180 with the liberties of bank exports: quoted fields with "" for a quote and line breaks inside quotes. <paramref name="numbers"/> takes the line each row begins in.</summary>
    public static List<string[]> Parse(string text, char delimiter, List<int>? numbers = null)
    {
        var line = 1;
        var begin = 1;
        var result = new List<string[]>();
        var fields = new List<string>();
        var field = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\n') { line++; }
            if (quoted)
            {
                if (c == '"' && i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                else if (c == '"') { quoted = false; }
                else { field.Append(c); }
                continue;
            }

            if (c == '"' && field.Length == 0) { quoted = true; }
            else if (c == delimiter) { fields.Add(field.ToString().Trim()); field.Clear(); }
            else if (c == '\n') { fields.Add(field.ToString().Trim()); field.Clear(); result.Add([.. fields]); fields.Clear(); numbers?.Add(begin); begin = line; }
            else { field.Append(c); }
        }

        if (field.Length > 0 || fields.Count > 0)
        {
            fields.Add(field.ToString().Trim());
            result.Add([.. fields]);
            numbers?.Add(begin);
        }

        return result;
    }

    // ------------------------------------------------------------------------------------------------ the columns

    private static readonly (string Field, string[] Names)[] Synonyms =
    [
        ("BookingDate", ["buchungstag", "buchungsdatum", "buchung", "datum", "date", "booking date", "transaction date", "belegdatum", "umsatzdatum", "started date", "completed date"]),
        ("ValueDate", ["valuta", "valutadatum", "wertstellung", "wert", "value date"]),
        ("Amount", ["betrag", "betrag (eur)", "betrag in eur", "umsatz", "umsatz in eur", "amount", "amount (eur)", "betrag eur", "summe"]),
        ("Debit", ["soll", "ausgang", "lastschrift", "belastung", "debit", "abgang", "auszahlung"]),
        ("Credit", ["haben", "eingang", "gutschrift", "credit", "zugang", "einzahlung"]),
        ("DebitCreditMark", ["soll/haben", "s/h", "soll / haben", "credit/debit", "debit/credit"]),
        ("Name", ["beguenstigter/zahlungspflichtiger", "begünstigter/zahlungspflichtiger", "auftraggeber/empfänger", "auftraggeber / begünstigter", "zahlungsempfänger*in", "zahlungspflichtige*r", "name zahlungsbeteiligter", "empfänger", "auftraggeber", "zahlungsempfänger", "name", "counterparty", "payee", "beschreibung", "description", "gegenkonto name"]),
        ("Iban", ["kontonummer/iban", "iban zahlungsbeteiligter", "iban", "konto-nr.", "kontonummer", "iban/kontonummer", "gegenkonto iban", "account"]),
        ("Purpose", ["verwendungszweck", "buchungstext", "zahlungsreferenz", "purpose", "reference", "referenz", "text", "vorgang/verwendungszweck", "buchungsdetails", "verwendungszweck 1", "verwendungszweck 2"]),
        ("Currency", ["währung", "waehrung", "currency", "whrg"]),
        ("Reference", ["kundenreferenz", "end-to-end-referenz", "transaktions-id", "transaction id", "id", "buchungsreferenz", "primanota"]),
        ("Status", ["status", "buchungsstatus", "state", "info"]),
    ];

    /// <summary>The headers of exports that name both sides of a booking: who paid, who was paid.</summary>
    private static readonly (string Payer, string Payee)[] BothSides =
    [
        ("zahlungspflichtige*r", "zahlungsempfänger*in"), ("zahlungspflichtiger", "zahlungsempfänger"), ("zahlungspflichtiger", "begünstigter"),
        ("auftraggeber", "empfänger"), ("auftraggeber", "begünstigter"), ("absender", "empfänger"), ("payer", "payee"),
    ];

    /// <summary>What the headers of the own account hold: it stands beside the counterparty in many exports and must never be taken for it.</summary>
    private static readonly string[] OwnAccount = ["auftragskonto", "auftraggeberkonto", "kontoinhaber"];

    private static string Plain(string header) => header.Trim().Trim('"').ToLowerInvariant();

    private static bool IsOwnAccount(string header) => OwnAccount.Any(o => Plain(header).Contains(o, StringComparison.Ordinal));

    /// <summary>The column with the account the bookings belong to, the one with the IBAN first; null when the file has none.</summary>
    internal static int? OwnAccountColumn(IReadOnlyList<string> headers)
    {
        var names = headers.Select(Plain).ToList();
        var column = names.FindIndex(n => n.Contains("iban", StringComparison.Ordinal) && IsOwnAccount(n));
        column = column >= 0 ? column : names.FindIndex(n => n is "auftragskonto" or "auftraggeberkonto");
        return column >= 0 ? column : null;
    }

    /// <summary>The columns of payer and payee when the headers have both.</summary>
    private static (int Payer, int Payee)? Sides(IReadOnlyList<string> headers)
    {
        var names = headers.Select(Plain).ToList();
        foreach (var (payer, payee) in BothSides)
        {
            if (names.IndexOf(payer) is >= 0 and var from && names.IndexOf(payee) is >= 0 and var to) { return (from, to); }
        }

        return null;
    }

    /// <summary>
    /// The columns an earlier version kept at an account, put right: it took the own account for the counterparty's and one of the columns of payer and payee for both.
    /// </summary>
    public static CsvMapping Corrected(CsvTable table, CsvMapping kept)
    {
        var mapping = kept.Copy();
        bool Own(int? i) => i is { } x && x < table.Headers.Count && IsOwnAccount(table.Headers[x]);
        if (Own(mapping.Iban)) { mapping.Iban = null; }
        if (Own(mapping.Name)) { mapping.Name = null; }
        if (mapping.Payee is null && Sides(table.Headers) is var (payer, payee) && (mapping.Name is null || mapping.Name == payer || mapping.Name == payee))
        {
            (mapping.Name, mapping.Payee) = (payer, payee);
        }

        return mapping;
    }

    /// <summary>The same columns as earlier versions read them: what is stored of a file from then has these names and IBANs (<see cref="StatementLine.Earlier"/>).</summary>
    private static List<CsvMapping> Before(CsvTable table, CsvMapping mapping)
    {
        var old = Guess(table, before: true);
        bool Own(int? i) => i is { } x && IsOwnAccount(table.Headers[x]);
        CsvMapping With(int? name)
        {
            var copy = mapping.Copy();
            (copy.Name, copy.Payee) = (name ?? (Own(old.Name) ? old.Name : null), null);
            copy.Iban ??= Own(old.Iban) ? old.Iban : null;
            return copy;
        }

        return mapping.Payee is null ? [With(mapping.Name)] : [With(mapping.Payee), With(mapping.Name)];
    }

    /// <summary>A first guess of the columns from the headers (German and English names of the common banks) and from what the rows hold.</summary>
    public static CsvMapping Guess(CsvTable table) => Guess(table, before: false);

    private static CsvMapping Guess(CsvTable table, bool before)
    {
        var mapping = new CsvMapping();
        var names = table.Headers.Select(Plain).ToArray();
        var used = before ? [] : Enumerable.Range(0, names.Length).Where(i => IsOwnAccount(names[i])).ToHashSet();

        int? Find(string field, bool exactFirst = true)
        {
            var list = Synonyms.First(s => s.Field == field).Names;
            foreach (var n in list)
            {
                for (var i = 0; i < names.Length; i++)
                {
                    if (!used.Contains(i) && names[i] == n) { used.Add(i); return i; }
                }
            }

            if (!exactFirst)
            {
                return null;
            }

            foreach (var n in list.Where(n => n.Length >= 4))
            {
                for (var i = 0; i < names.Length; i++)
                {
                    if (!used.Contains(i) && names[i].Contains(n, StringComparison.Ordinal)) { used.Add(i); return i; }
                }
            }

            return null;
        }

        mapping.BookingDate = Find("BookingDate");
        mapping.ValueDate = Find("ValueDate");
        mapping.DebitCreditMark = Find("DebitCreditMark", exactFirst: false);
        mapping.Amount = Find("Amount");
        if (mapping.Amount is null)
        {
            mapping.Debit = Find("Debit");
            mapping.Credit = Find("Credit");
        }

        mapping.Iban = Find("Iban");
        if (!before && Sides(table.Headers) is var (payer, payee) && used.Add(payer) && used.Add(payee))
        {
            (mapping.Name, mapping.Payee) = (payer, payee);
        }

        mapping.Name ??= Find("Name");
        mapping.Currency = Find("Currency");
        mapping.Reference = Find("Reference", exactFirst: false);
        mapping.Status = Find("Status", exactFirst: false);
        while (Find("Purpose") is { } purpose)
        {
            mapping.Purpose.Add(purpose);
        }

        // Without a known name: the first column that holds dates and the first one that holds amounts.
        mapping.BookingDate ??= FirstColumn(table, used, f => TryDate(f, out _));
        if (mapping.Amount is null && mapping.Debit is null && mapping.Credit is null)
        {
            mapping.Amount = FirstColumn(table, used, f => f.Any(char.IsDigit) && Amount.TryParse(f, out _) && (f.Contains(',') || f.Contains('.')));
        }

        return mapping;
    }

    private static int? FirstColumn(CsvTable table, HashSet<int> used, Func<string, bool> test)
    {
        for (var i = 0; i < table.Headers.Count; i++)
        {
            if (!used.Contains(i) && table.Rows.Take(10).Where(r => i < r.Length && r[i].Length > 0).DefaultIfEmpty().All(r => r is not null && test(r[i])) && table.Rows.Any(r => i < r.Length && r[i].Length > 0))
            {
                used.Add(i);
                return i;
            }
        }

        return null;
    }

    // ------------------------------------------------------------------------------------------------ the bookings

    /// <summary>The bookings of the table with <paramref name="mapping"/>. A row that cannot be read is skipped and named in <paramref name="problems"/> (as <see cref="StatementProblem"/>).</summary>
    public static List<StatementLine> Lines(CsvTable table, CsvMapping mapping, List<string> problems, string defaultCurrency = "EUR")
    {
        var result = new List<StatementLine>();
        if (!mapping.IsUsable)
        {
            problems.Add(StatementProblem.Of(StatementProblem.MissingColumns));
            return result;
        }

        var before = Before(table, mapping);
        for (var r = 0; r < table.Rows.Count; r++)
        {
            var row = table.Rows[r];
            var line = table.LineOf(r);
            string? Get(int? i) => i is { } x && x < row.Length && row[x].Length > 0 ? row[x] : null;

            if (Get(mapping.Status) is { } status && IsPending(status))
            {
                continue;
            }

            if (!TryDate(Get(mapping.BookingDate), out var date))
            {
                // a remark of one or two cells without an amount is no booking; everything else is named, whether its day is wrong or missing
                if (row.Count(f => f.Length > 0) > 2 || (Get(mapping.Amount) ?? Get(mapping.Debit) ?? Get(mapping.Credit)) is not null)
                {
                    problems.Add(StatementProblem.Date(line, Get(mapping.BookingDate)));
                }

                continue;
            }

            decimal amount;
            if (mapping.Amount is not null)
            {
                if (!Amount.TryParse(Get(mapping.Amount), out amount))
                {
                    problems.Add(StatementProblem.Amount(line, Get(mapping.Amount)));
                    continue;
                }
            }
            else
            {
                // one of the two is empty; a text that is no number must not become a booking over nothing
                var (paid, received) = (Get(mapping.Debit), Get(mapping.Credit));
                decimal debit = 0m, credit = 0m;
                var bad = paid is not null && !Amount.TryParse(paid, out debit) ? paid : received is not null && !Amount.TryParse(received, out credit) ? received : null;
                if (bad is not null || (paid is null && received is null))
                {
                    problems.Add(StatementProblem.Amount(line, bad));
                    continue;
                }

                amount = Math.Abs(credit) - Math.Abs(debit);
            }

            if (Get(mapping.DebitCreditMark) is { } mark)
            {
                var m = mark.Trim().ToUpperInvariant();
                if (m is "S" or "SOLL" or "D" or "DEBIT" or "DBIT" or "-") { amount = -Math.Abs(amount); }
                else if (m is "H" or "HABEN" or "C" or "CREDIT" or "CRDT" or "+") { amount = Math.Abs(amount); }
            }

            if (mapping.InvertSign)
            {
                amount = -amount;
            }

            var purpose = string.Join(" ", mapping.Purpose.Select(i => Get(i)).Where(p => p is not null));
            StatementLine Booking(CsvMapping m) => new(
                date,
                ValueDate(Get(m.ValueDate)),
                amount,
                Get(m.Currency)?.ToUpperInvariant() is { Length: 3 } currency && currency.All(char.IsAsciiLetterUpper) ? currency : defaultCurrency,
                Get(m.Payee is not null && amount < 0m ? m.Payee : m.Name),
                Get(m.Iban)?.Replace(" ", "", StringComparison.Ordinal),
                purpose.Length == 0 ? null : SepaPurpose.Squeeze(purpose),
                Get(m.Reference),
                SepaPurpose.EndToEnd(purpose));

            var booking = Booking(mapping);
            result.Add(booking with { Earlier = [.. before.Select(Booking).Where(b => b != booking).Select(b => (IReadOnlyList<StatementLine>)[b])] });
        }

        return result;
    }

    private static bool IsPending(string status)
    {
        var s = status.ToLowerInvariant();
        return s.Contains("vorgemerkt", StringComparison.Ordinal) || s.Contains("pending", StringComparison.Ordinal) || s.Contains("nicht gebucht", StringComparison.Ordinal);
    }

    private static readonly string[] DateFormats = ["dd.MM.yyyy", "d.M.yyyy", "dd.MM.yy", "d.M.yy", "yyyy-MM-dd", "dd/MM/yyyy", "yyyy/MM/dd", "dd-MM-yyyy", "yyyyMMdd", "yyyy-MM-dd HH:mm:ss", "dd.MM.yyyy HH:mm", "yyyy-MM-ddTHH:mm:ss"];

    /// <summary>A value date: 30.02. is the last day of February (banks count thirty days a month); null for what is no day at all.</summary>
    private static DateOnly? ValueDate(string? text)
    {
        if (TryDate(text, out var day))
        {
            return day;
        }

        var parts = (text ?? "").Trim().Split('.', '-');
        if (parts.Length == 3 && parts[0].Length == 4)
        {
            Array.Reverse(parts);
        }

        return parts.Length == 3 && parts.All(p => p.Length is 1 or 2 or 4 && p.All(char.IsAsciiDigit)) && parts[2].Length != 1
            ? BankDay(int.Parse(parts[2], CultureInfo.InvariantCulture) + (parts[2].Length == 2 ? 2000 : 0), int.Parse(parts[1], CultureInfo.InvariantCulture), int.Parse(parts[0], CultureInfo.InvariantCulture))
            : null;
    }

    /// <summary>The day, with the 29th to 31st of a shorter month as its last day; null for what no calendar and no bank knows.</summary>
    internal static DateOnly? BankDay(int year, int month, int day)
        => year is > 1990 and < 2100 && month is >= 1 and <= 12 && day is >= 1 and <= 31 ? new DateOnly(year, month, Math.Min(day, DateTime.DaysInMonth(year, month))) : null;

    public static bool TryDate(string? text, out DateOnly date)
    {
        date = default;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var t = text.Trim().Trim('"');
        if (DateTime.TryParseExact(t, DateFormats, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var dt) && dt.Year is > 1990 and < 2100)
        {
            date = DateOnly.FromDateTime(dt);
            return true;
        }

        return false;
    }
}
