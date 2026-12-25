namespace MatBill.Core.Banking;

/// <summary>What an account id of a file says about the account the file is read for.</summary>
public enum AccountMatch
{
    /// <summary>The two cannot be compared (a customer number, no IBAN at the account).</summary>
    Unknown,

    Same,

    /// <summary>It is clearly another one.</summary>
    Other,
}

/// <summary>
/// The accounts of a statement file as the bank writes them: an IBAN, bank code and account number, or only a number. Decides which bookings belong to the
/// account the file is read for; what cannot be decided is said, never mixed.
/// </summary>
public static class StatementAccounts
{
    /// <summary>The id as it is compared: without spaces and dashes, without a currency behind it; null when there is none.</summary>
    public static string? Id(string? text)
    {
        var id = IbanCheck.Normalize(text);
        if (id.Length > 4 && id[^3..].All(char.IsAsciiLetterUpper) && char.IsAsciiDigit(id[^4]) && (IbanCheck.IsValid(id[..^3]) || !IbanCheck.IsValid(id)))
        {
            // one IBAN in 97 stays valid with "EUR" behind it: what is valid without the currency is the account
            id = id[..^3];
        }

        return id.Length == 0 ? null : id.Length > 60 ? id[..60] : id;
    }

    /// <summary>Whether <paramref name="id"/> has the form of an IBAN.</summary>
    public static bool IsIban(string id) => id.Length is >= 15 and <= 34
        && id[..2].All(char.IsAsciiLetterUpper) && char.IsAsciiDigit(id[2]) && char.IsAsciiDigit(id[3]) && id[4..].All(char.IsAsciiLetterOrDigit);

    /// <summary>
    /// Whether <paramref name="id"/> is the account with the IBAN <paramref name="wanted"/>. A German IBAN holds bank code and account number, so "37040044/532013000"
    /// is compared with them. A bare number that is not equal says nothing: some banks write a customer number there.
    /// </summary>
    public static AccountMatch Compare(string wanted, string id)
    {
        if (wanted.Length == 0)
        {
            return AccountMatch.Unknown;
        }

        if (id == wanted)
        {
            return AccountMatch.Same;
        }

        if (IsIban(id))
        {
            return AccountMatch.Other;
        }

        if (wanted.Length != 22 || !wanted.StartsWith("DE", StringComparison.Ordinal))
        {
            return wanted.Length > 4 && string.Concat(id.Where(char.IsAsciiLetterOrDigit)) == wanted[4..] ? AccountMatch.Same : AccountMatch.Unknown;
        }

        var slash = id.LastIndexOf('/');
        var (bank, number) = slash < 0 ? ("", id) : (id[..slash], id[(slash + 1)..]);
        if (bank.Length == 0 && number.Length == 18)
        {
            (bank, number) = (number[..8], number[8..]);
        }

        if (number.Length is 0 or > 10 || !number.All(char.IsAsciiDigit))
        {
            return AccountMatch.Unknown;
        }

        if (bank.Length == 8 && bank.All(char.IsAsciiDigit) && bank != wanted[4..12])
        {
            return AccountMatch.Other;
        }

        var own = wanted[12..];
        return number.PadLeft(10, '0') == own ? AccountMatch.Same

            // some banks leave out the "00" of the main account
            : bank.Length == 0 || (number + "00").PadLeft(10, '0') == own ? AccountMatch.Unknown
            : AccountMatch.Other;
    }

    /// <summary>
    /// Which parts of a file belong to the account <paramref name="account"/>, by the id each part carries. With the account among them only its parts are kept; a part
    /// without an id is kept only in a file of one account.
    /// </summary>
    public static (bool[] Keep, StatementInfo Info) Choose(IReadOnlyList<string?> ids, string? account)
    {
        var wanted = IbanCheck.Normalize(account);
        var known = ids.OfType<string>().Distinct(StringComparer.Ordinal).ToList();
        var matches = known.ToDictionary(id => id, id => Compare(wanted, id), StringComparer.Ordinal);
        var same = matches.ContainsValue(AccountMatch.Same);
        var info = new StatementInfo(same ? wanted : known.Count == 1 && IsIban(known[0]) ? known[0] : null, null, null)
        {
            Accounts = known,
            HasSeveral = !same && known.Count > 1,
            IsOther = !same && known.Count == 1 && matches[known[0]] == AccountMatch.Other,
        };
        return ([.. ids.Select(id => !same || (id is null ? known.Count == 1 : matches[id] == AccountMatch.Same))], info);
    }

    /// <summary>
    /// The rows of a CSV that belong to <paramref name="account"/>: by the column with the own account when the file has one, else by the IBAN the bank writes above the table.
    /// </summary>
    public static (CsvTable Rows, StatementInfo Info) OfTable(CsvTable table, string? account, List<string> problems)
    {
        if (CsvStatement.OwnAccountColumn(table.Headers) is { } column)
        {
            var ids = table.Rows.Select(r => column < r.Length ? Id(r[column]) : null).ToList();
            var (keep, info) = Choose(ids, account);
            for (var i = 0; i < ids.Count; i++)
            {
                if (!keep[i] && ids[i] is null && table.Rows[i].Count(f => f.Length > 0) > 2)
                {
                    problems.Add(StatementProblem.Of(StatementProblem.NoAccount, table.LineOf(i)));
                }
            }

            var kept = Enumerable.Range(0, ids.Count).Where(i => keep[i]).ToList();
            return (table with { Rows = [.. kept.Select(i => table.Rows[i])], RowLines = [.. kept.Select(table.LineOf)] }, info);
        }

        // Several IBANs above the table (a reference account beside the own one): only the wanted one among them says something.
        var wanted = IbanCheck.Normalize(account);
        return table.Above.Contains(wanted) ? (table, new StatementInfo(wanted, null, null) { Accounts = [wanted] })
            : table.Above.Count == 1 ? (table, Choose([table.Above[0]], account).Info)
            : (table, new StatementInfo(null, null, null));
    }

    /// <summary>Some exports write the account itself beside the counterparty: it is never the other side.</summary>
    public static List<StatementLine> WithoutOwn(IEnumerable<StatementLine> lines, params string?[] own)
    {
        var ibans = own.Select(IbanCheck.Normalize).Where(i => i.Length > 0).ToHashSet(StringComparer.Ordinal);
        return
        [
            .. lines.Select(l => l.CounterpartyIban is not null && ibans.Contains(IbanCheck.Normalize(l.CounterpartyIban))
                ? l with { CounterpartyIban = null, Earlier = [[l with { Earlier = [] }], .. l.Earlier] }
                : l),
        ];
    }
}
