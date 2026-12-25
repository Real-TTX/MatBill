using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using MatBill.Domain.Billing;

namespace MatBill.Core.Banking;

/// <summary>What a statement file says besides its bookings: the account it belongs to and its closing balance (below zero when the account is overdrawn).</summary>
public sealed record StatementInfo(string? Iban, decimal? Balance, DateOnly? BalanceDate)
{
    /// <summary>Every account the file has bookings of, as the bank writes it (an IBAN, or bank code and account number).</summary>
    public IReadOnlyList<string> Accounts { get; init; } = [];

    /// <summary>The file has several accounts and none of them is known to be the one it is read for: its bookings must not go into one account.</summary>
    public bool HasSeveral { get; init; }

    /// <summary>The file belongs to another account than the one it is read for.</summary>
    public bool IsOther { get; init; }

    /// <summary>Whether the file has bookings of the account with <paramref name="iban"/>.</summary>
    public bool Names(string? iban) => IbanCheck.Normalize(iban) is { Length: > 0 } wanted && Accounts.Any(id => StatementAccounts.Compare(wanted, id) == AccountMatch.Same);
}

public enum StatementFormat
{
    Csv,
    Camt,
    Mt940,
}

/// <summary>Tells the formats of statement files apart by their content.</summary>
public static class StatementFormats
{
    public static StatementFormat Detect(string text)
    {
        var head = text.TrimStart('﻿', ' ', '\r', '\n', '\t');
        if (head.StartsWith('<') && (head.Contains("camt.05", StringComparison.Ordinal) || head.Contains("<BkToCstmr", StringComparison.Ordinal)))
        {
            return StatementFormat.Camt;
        }

        return Regex.IsMatch(head[..Math.Min(head.Length, 4000)], @"(^|\n):(20|25|60F|61):") ? StatementFormat.Mt940 : StatementFormat.Csv;
    }
}

/// <summary>
/// ISO 20022 statements (camt.052, camt.053, camt.054), the format every European bank exports. Entries with several transactions (a batch) become one line per
/// transaction when the transactions carry their own amounts and these add up to the entry. Namespaces of all versions are accepted (the names of the elements decide).
/// </summary>
public static class CamtStatement
{
    /// <summary>
    /// The bookings, the account and the closing balance. With <paramref name="account"/> (an IBAN) only its statements are read when the file has any.
    /// Booked entries that cannot be read are named in <paramref name="problems"/>.
    /// </summary>
    public static (List<StatementLine> Lines, StatementInfo Info) Read(string xml, string? account = null, List<string>? problems = null)
    {
        problems ??= [];
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
        using var reader = XmlReader.Create(new StringReader(xml), settings);
        var doc = XDocument.Load(reader, LoadOptions.SetLineInfo);
        var lines = new List<StatementLine>();
        (decimal Amount, DateOnly? Date, bool Booked)? closing = null;
        var statements = doc.Descendants().Where(e => e.Name.LocalName is "Stmt" or "Rpt" or "Ntfctn").ToList();
        var ids = statements.ConvertAll(s => StatementAccounts.Id(Path(s, "Acct", "Id", "IBAN")?.Value ?? Path(s, "Acct", "Id", "Othr", "Id")?.Value));
        var (keep, info) = StatementAccounts.Choose(ids, account);

        for (var i = 0; i < statements.Count; i++)
        {
            var stmt = statements[i];
            if (!keep[i])
            {
                if (ids[i] is null && Child(stmt, "Ntry") is not null) { problems.Add(StatementProblem.Of(StatementProblem.NoAccount, Line(stmt))); }
                continue;
            }

            foreach (var bal in stmt.Elements().Where(e => e.Name.LocalName == "Bal"))
            {
                var code = Path(bal, "Tp", "CdOrPrtry", "Cd")?.Value;
                if (code is "CLBD" or "CLAV" && Amount(bal) is { } amount)
                {
                    // the booked balance counts, the available one only without it; of several days the last
                    var next = (Amount: Child(bal, "CdtDbtInd")?.Value.Trim() == "DBIT" ? -Math.Abs(amount) : amount, Date: Date(Path(bal, "Dt")), Booked: code == "CLBD");
                    if (closing is not { } old || (next.Booked && !old.Booked) || (next.Booked == old.Booked && (next.Date ?? DateOnly.MinValue) >= (old.Date ?? DateOnly.MinValue)))
                    {
                        closing = next;
                    }
                }
            }

            foreach (var entry in stmt.Elements().Where(e => e.Name.LocalName == "Ntry"))
            {
                if (Path(entry, "Sts", "Cd")?.Value is "PDNG" || Path(entry, "Sts")?.Value == "PDNG")
                {
                    continue;
                }

                var sign = Child(entry, "CdtDbtInd")?.Value == "DBIT" ? -1m : 1m;
                var booking = Date(Child(entry, "BookgDt")) ?? Date(Child(entry, "ValDt"));
                if (booking is null)
                {
                    problems.Add(StatementProblem.Date(Line(entry), (Child(entry, "BookgDt") ?? Child(entry, "ValDt"))?.Value));
                    continue;
                }

                if (Amount(entry) is not { } total)
                {
                    problems.Add(StatementProblem.Amount(Line(entry), Child(entry, "Amt")?.Value));
                    continue;
                }

                var valueDate = Date(Child(entry, "ValDt"));
                var currency = Child(entry, "Amt")?.Attribute("Ccy")?.Value ?? "EUR";
                var entryRef = Child(entry, "AcctSvcrRef")?.Value;
                var details = entry.Descendants().Where(e => e.Name.LocalName == "TxDtls").ToList();
                decimal SignOf(XElement tx) => Child(tx, "CdtDbtInd")?.Value is { } own ? (own == "DBIT" ? -1m : 1m) : sign;
                StatementLine Booking(XElement tx, decimal amount, decimal txSign, string? part)
                {
                    var party = txSign > 0 ? "Dbtr" : "Cdtr";
                    var name = PartyName(tx, party) ?? PartyName(tx, txSign > 0 ? "UltmtDbtr" : "UltmtCdtr");
                    var partyIban = Path(tx, "RltdPties", party + "Acct", "Id", "IBAN")?.Value;
                    var purpose = string.Join(" ", tx.Descendants().Where(e => e.Name.LocalName == "Ustrd").Select(e => e.Value.Trim()));
                    var structured = tx.Descendants().FirstOrDefault(e => e.Name.LocalName == "CdtrRefInf")?.Descendants().FirstOrDefault(e => e.Name.LocalName == "Ref")?.Value;
                    if (string.IsNullOrWhiteSpace(purpose))
                    {
                        purpose = structured ?? Child(entry, "AddtlNtryInf")?.Value ?? "";
                    }

                    return new StatementLine(booking.Value, valueDate, amount, currency, name, partyIban, string.IsNullOrWhiteSpace(purpose) ? null : SepaPurpose.Squeeze(purpose),
                        Path(tx, "Refs", "AcctSvcrRef")?.Value ?? (entryRef is null ? null : entryRef + part), StatementDedup.Reference(Path(tx, "Refs", "EndToEndId")?.Value)) { ReferenceIsOwn = true };
                }

                var amounts = details.Count > 1 && details.All(d => Amount(d) is not null);
                var parts = amounts ? details.Select((d, n) => Booking(d, SignOf(d) * Amount(d)!.Value, SignOf(d), $"/{n + 1}")).ToList() : [];

                // a batch is split only when its parts are the entry to the cent: else money would appear or disappear
                if (amounts && details.All(d => (Currency(d) ?? currency) == currency) && parts.Sum(p => p.Amount) == sign * total)
                {
                    lines.AddRange(parts.Select(p => p with { BatchTotal = sign * total }));
                }
                else if (details.Count == 1)
                {
                    lines.Add(Booking(details[0], SignOf(details[0]) * total, SignOf(details[0]), null));
                }
                else
                {
                    // one booking of its own, or a batch that stays whole: earlier versions stored its parts, or all of it as a payment to the first one
                    lines.Add(new StatementLine(booking.Value, valueDate, sign * total, currency, null, null, Child(entry, "AddtlNtryInf")?.Value, entryRef)
                    {
                        ReferenceIsOwn = true,
                        Earlier = details.Count == 0 ? [] : [amounts ? parts : [Booking(details[0], SignOf(details[0]) * total, SignOf(details[0]), null)]],
                    });
                }
            }
        }

        return (lines, info with { Balance = closing?.Amount, BalanceDate = closing?.Date });
    }

    private static int Line(XElement e) => ((IXmlLineInfo)e).LineNumber;

    private static string? PartyName(XElement tx, string party)
    {
        var p = tx.Descendants().FirstOrDefault(e => e.Name.LocalName == party && e.Parent?.Name.LocalName == "RltdPties");
        return p?.Descendants().FirstOrDefault(e => e.Name.LocalName == "Nm")?.Value.Trim();
    }

    private static XElement? Child(XElement e, string name) => e.Elements().FirstOrDefault(x => x.Name.LocalName == name);

    private static XElement? Path(XElement e, params string[] names)
    {
        XElement? current = e;
        foreach (var n in names)
        {
            current = current is null ? null : Child(current, n);
        }

        return current;
    }

    private static decimal? Amount(XElement e)
    {
        return AmountElement(e) is { } amt && decimal.TryParse(amt.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var v) ? v : null;
    }

    private static XElement? AmountElement(XElement e) => Child(e, "Amt") ?? Path(e, "AmtDtls", "TxAmt", "Amt");

    private static string? Currency(XElement e) => AmountElement(e)?.Attribute("Ccy")?.Value;

    private static DateOnly? Date(XElement? e)
    {
        var text = e is null ? null : (Child(e, "Dt") ?? Child(e, "DtTm"))?.Value ?? (e.HasElements ? null : e.Value);
        if (text is not null && DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var dt))
        {
            return DateOnly.FromDateTime(dt);
        }

        // 30 February: banks count thirty days a month
        return text?.Trim() is { Length: 10 } day && day[4] == '-' && day[7] == '-' && int.TryParse(day[..4], out var y) && int.TryParse(day[5..7], out var m) && int.TryParse(day[8..], out var d)
            ? CsvStatement.BankDay(y, m, d)
            : null;
    }
}

/// <summary>
/// SWIFT MT940, the older statement format that many banks and accounting programs still offer. The German structured field :86: (?20 to ?29 purpose,
/// ?31 IBAN, ?32 and ?33 name, SEPA tags inside the purpose) is read; an unstructured :86: is the purpose as a whole.
/// </summary>
public static partial class Mt940Statement
{
    [GeneratedRegex(@"^(?<date>\d{6})(?<entry>\d{4})?(?<mark>R?[CD])(?<fund>[A-Z])?(?<amount>\d+,\d*)(?<type>[A-Z]\w{3})?(?<rest>.*)$", RegexOptions.Singleline)]
    private static partial Regex Line61();

    [GeneratedRegex(@"^:(?<tag>\d{2}[A-Z]?):", RegexOptions.Multiline)]
    private static partial Regex TagRegex();

    [GeneratedRegex(@"^(?<mark>[CD])(?<date>\d{6})(?<cur>[A-Z]{3})(?<amount>\d+,\d*)")]
    private static partial Regex BalanceField();

    /// <summary>
    /// The bookings, the account and the closing balance. With <paramref name="account"/> (an IBAN) only its statements are read when the file has any.
    /// A :61: that cannot be read is named in <paramref name="problems"/>.
    /// </summary>
    public static (List<StatementLine> Lines, StatementInfo Info) Read(string text, string? account = null, List<string>? problems = null)
    {
        problems ??= [];
        var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal);
        var matches = TagRegex().Matches(normalized);
        var statements = new List<Statement>();
        var current = new Statement();
        (DateOnly Date, DateOnly? Value, decimal Amount, string? Ref)? pending = null;
        var line = 1;
        var counted = 0;

        void Flush(string? info)
        {
            if (pending is not { } p)
            {
                return;
            }

            StatementLine Booked((string? Name, string? Iban, string? Purpose, string? EndToEnd) read)
                => new(p.Date, p.Value, p.Amount, "EUR", read.Name, read.Iban, read.Purpose, p.Ref, read.EndToEnd) { ReferenceIsOwn = true };

            // earlier versions joined the pieces without a space: behind a letter ("NOTPROVIDED") the next tag was not seen, and the purpose was lost
            var booked = Booked(Info86(info));
            var before = Booked(Info86(info, string.Concat));
            current.Lines.Add(before.Purpose == booked.Purpose ? booked : booked with { Earlier = [[before]] });
            pending = null;
        }

        for (var i = 0; i < matches.Count; i++)
        {
            var tag = matches[i].Groups["tag"].Value;
            var start = matches[i].Index + matches[i].Length;
            var end = i + 1 < matches.Count ? matches[i + 1].Index : normalized.Length;
            var value = normalized[start..end].TrimEnd('\n', '-', ' ');
            line += normalized.AsSpan(counted, matches[i].Index - counted).Count('\n');
            counted = matches[i].Index;

            if (tag == "20" || statements.Count == 0)
            {
                // every message begins with :20: and has its own account
                Flush(null);
                statements.Add(current = new Statement { Line = line });
            }

            switch (tag)
            {
                case "25":
                    current.Account ??= StatementAccounts.Id(value);
                    break;
                case "60F" or "60M":
                    current.Currency ??= BalanceField().Match(value) is { Success: true } opening ? opening.Groups["cur"].Value : null;
                    break;
                case "61":
                    Flush(null);
                    pending = Booking(value.Replace("\n", "", StringComparison.Ordinal), line, current.Problems);
                    break;
                case "86":
                    Flush(value);
                    break;
                case "62F":
                    Flush(null);
                    var b = BalanceField().Match(value);
                    if (b.Success)
                    {
                        current.Currency ??= b.Groups["cur"].Value;
                        if (BankDay(b.Groups["date"].Value) is { } day && TryAmount(b.Groups["amount"].Value, out var amount))
                        {
                            (current.Balance, current.BalanceDate) = (b.Groups["mark"].Value == "D" ? -amount : amount, day);
                        }
                    }

                    break;
            }
        }

        Flush(null);

        // a message without :25: goes on with the account of the one before it
        for (var i = 1; i < statements.Count; i++)
        {
            statements[i].Account ??= statements[i - 1].Account;
        }

        var (keep, about) = StatementAccounts.Choose([.. statements.Select(s => s.Account)], account);
        var kept = statements.Where((_, i) => keep[i]).ToList();
        problems.AddRange(kept.SelectMany(s => s.Problems));
        problems.AddRange(statements.Where((s, i) => !keep[i] && s.Account is null && s.Lines.Count > 0).Select(s => StatementProblem.Of(StatementProblem.NoAccount, s.Line)));
        var last = kept.Where(s => s.Balance is not null).OrderBy(s => s.BalanceDate).LastOrDefault();
        return ([.. kept.SelectMany(s => s.Lines.Select(l => l with { Currency = s.Currency ?? "EUR" }))], about with { Balance = last?.Balance, BalanceDate = last?.BalanceDate });
    }

    private static (DateOnly Date, DateOnly? Value, decimal Amount, string? Ref)? Booking(string value, int line, List<string> problems)
    {
        if (BankDay(value[..Math.Min(value.Length, 6)]) is not { } valueDate)
        {
            problems.Add(StatementProblem.Date(line, value[..Math.Min(value.Length, 6)]));
            return null;
        }

        var m = Line61().Match(value);
        if (!m.Success || !TryAmount(m.Groups["amount"].Value, out var amount))
        {
            problems.Add(StatementProblem.Amount(line, value));
            return null;
        }

        var booking = valueDate;
        if (m.Groups["entry"].Success && int.TryParse(m.Groups["entry"].Value[..2], out var month) && int.TryParse(m.Groups["entry"].Value[2..], out var day))
        {
            var year = valueDate.Year + (month == 1 && valueDate.Month == 12 ? 1 : month == 12 && valueDate.Month == 1 ? -1 : 0);
            if (month is >= 1 and <= 12 && day >= 1 && day <= DateTime.DaysInMonth(year, month)) { booking = new DateOnly(year, month, day); }
        }

        var rest = m.Groups["rest"].Value;
        var bankRef = rest.Contains("//", StringComparison.Ordinal) ? rest[(rest.IndexOf("//", StringComparison.Ordinal) + 2)..].Trim() : null;
        return (booking, valueDate, m.Groups["mark"].Value is "D" or "RC" ? -amount : amount, string.IsNullOrWhiteSpace(bankRef) ? null : bankRef);
    }

    /// <summary>One message of the file: it has its own account, currency and balance.</summary>
    private sealed class Statement
    {
        public int Line { get; init; }

        public string? Account { get; set; }

        public string? Currency { get; set; }

        public decimal? Balance { get; set; }

        public DateOnly? BalanceDate { get; set; }

        public List<StatementLine> Lines { get; } = [];

        public List<string> Problems { get; } = [];
    }

    /// <summary>The field :86:: structured (German "?20" subfields) or plain text.</summary>
    public static (string? Name, string? Iban, string? Purpose, string? EndToEnd) Info86(string? text) => Info86(text, SepaPurpose.Join);

    private static (string? Name, string? Iban, string? Purpose, string? EndToEnd) Info86(string? text, Func<IEnumerable<string>, string> join)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return (null, null, null, null);
        }

        var flat = text.Replace("\n", "", StringComparison.Ordinal);
        var separator = flat.Length > 3 && !char.IsLetterOrDigit(flat[3]) && flat[3] != ' ' ? flat[3] : '?';
        if (!flat.Contains(separator + "20", StringComparison.Ordinal) && !flat.Contains(separator + "32", StringComparison.Ordinal))
        {
            var plain = join(text.Split('\n'));
            return (null, null, SepaPurpose.Clean(plain) is { Length: > 0 } whole ? whole : null, SepaPurpose.EndToEnd(plain));
        }

        var fields = new Dictionary<int, List<string>>();
        foreach (var part in flat.Split(separator).Skip(1))
        {
            if (part.Length >= 2 && int.TryParse(part[..2], out var code))
            {
                if (!fields.TryGetValue(code, out var pieces)) { fields[code] = pieces = []; }
                pieces.Add(part[2..]);
            }
        }

        IEnumerable<string> Pieces(IEnumerable<int> codes) => codes.Where(fields.ContainsKey).SelectMany(c => fields[c]);
        var raw = join(Pieces(Enumerable.Range(20, 10).Concat(Enumerable.Range(60, 4))));
        var purpose = SepaPurpose.Clean(raw);
        var name = string.Concat(Pieces([32, 33])).Trim();
        var iban = fields.TryGetValue(31, out var ib) ? string.Concat(ib).Trim() : null;
        return (name.Length == 0 ? null : name, string.IsNullOrWhiteSpace(iban) ? null : iban, purpose.Length == 0 ? null : purpose, SepaPurpose.EndToEnd(raw));
    }

    private static bool TryAmount(string text, out decimal amount) => decimal.TryParse(text.Replace(',', '.'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out amount);

    /// <summary>A day as "yyMMdd"; the value date may be 30 February, because banks count thirty days a month.</summary>
    private static DateOnly? BankDay(string s)
        => s.Length == 6 && s.All(char.IsAsciiDigit) ? CsvStatement.BankDay(2000 + int.Parse(s[..2], CultureInfo.InvariantCulture), int.Parse(s[2..4], CultureInfo.InvariantCulture), int.Parse(s[4..], CultureInfo.InvariantCulture)) : null;
}
