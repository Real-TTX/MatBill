using System.Text.RegularExpressions;

namespace MatBill.Core.Banking;

/// <summary>
/// The number of a document, and whether a purpose names another one: then nothing is booked without a person. It never says which document is meant.
/// <list type="bullet">
/// <item>The own number is there, with or without its letters. Only the exact amount is booked, so another number is a doubt only when it has the letters of the
/// own one, stands behind a word for a document, or makes a list with the own number.</item>
/// <item>The own number is not there. Then every number that could be one of the same kind is a doubt, and every number behind a word for a document.</item>
/// </list>
/// </summary>
internal sealed partial class DocumentNumbers
{
    /// <summary>A shorter number counts only as a word of its own, and its digits only behind a word for a document: "12" is in every date.</summary>
    private const int Short = 4;

    /// <summary>How many digits more another number may have: a longer run is a reference of a bank or a time.</summary>
    private const int MoreDigits = 3;

    private const int LongestNumber = 60;

    /// <summary>What stands where a day, an amount or an account was; ";" is where the own number was.</summary>
    private const string Gone = " ~ ";

    private const string Here = " ; ";

    private const string NoDigitBefore = "(?<![0-9])";

    private const string NoDigitBehind = "(?![0-9])";

    private const string AYear = "(?:19|20)[0-9]{2}";

    /// <summary>Words that say that the number behind them is that of a document.</summary>
    private const string Document = "(?<![a-z])(?:re|renr|rg|rgnr|rnr|rech|inv|invnr|invno|(?:rechn|invoice|faktura|beleg)[a-z]*)(?![a-z])";

    private const string Nr = "(?<![a-z])(?:nr|nummer|no)(?![a-z])";

    /// <summary>"Auftrag Nr. 12", "Haus Nr. 12" are not the number of an invoice.</summary>
    private const string NotOfOtherThings = "(?<!(?<![a-z0-9])(?:kunden?|kdn?|auftrags?|bestell(?:ung)?|konto|kto|mandats?|vertrags?|art(?:ikel)?|haus|tel|steuer|ust|kasse|filiale)[^a-z0-9~]{1,3})";

    /// <summary>What may stand between such a word and the number: "Rechnung vom ~ Nr. 41", "Rechnung 2026 41"; "von Studio 54" does not go on.</summary>
    private const string Between = "(?>(?:[^a-z0-9;]|" + Nr + "|(?<![a-z0-9])(?:" + AYear + "|(?:vom|von|v|am)(?=[^a-z0-9;~]*~))(?![a-z0-9])){0,20})";

    /// <summary>Up to two more words before the number.</summary>
    private const string Words = "(?:(?<![a-z0-9])(?!(?:vom|von|v|am|nr|nummer|no)(?![a-z0-9]))[a-z]+(?![a-z0-9])" + Between + "){0,2}";

    /// <summary>What joins the numbers of a list.</summary>
    private const string Joined = @"(?: *(?:[,/&+-]|(?:und|u|sowie|bis|nr)(?![a-z])\.?))+ *";

    /// <summary>Behind "2026" or "26": the rest of a day, "20261003".</summary>
    private const string MonthAndDay = "(?:0[1-9]|1[0-2])(?:0[1-9]|[12][0-9]|3[01])" + NoDigitBehind;

    /// <summary>Not the beginning of a longer number, an amount or a time.</summary>
    private const string Ended = "(?![0-9]|[.:][0-9]|,[0-9]{2}(?![0-9])| ?(?:eur|\u20ac|uhr))";

    /// <summary>", 0171 1234567" behind the own number.</summary>
    private const string NoPhone = "(?! *[,/-]? *0[0-9]{2,4}[-/ ]{1,3}(?!20)[1-9][0-9]{5,8}(?![0-9]))";

    /// <summary>"Auftrag 2026-0017, RE-2026-0042": the word before a number says what it is.</summary>
    private const string NoWordBefore = "(?<![a-z0-9][^a-z0-9,;~+&]{0,4})";

    private const string NotInANumber = "(?<![0-9.]|[a-z0-9][-/]|[a-z])";

    private const string NoDocument = "(?!(?:re|rg|rnr|rech|inv)[a-z]{0,8}[^a-z0-9]{0,3}[0-9])";

    private static readonly TimeSpan Limit = TimeSpan.FromMilliseconds(200);

    private readonly string _letters;

    /// <summary>The number is written like a day, 2026-10-04.</summary>
    private readonly bool _likeADay;

    private readonly Regex? _own;

    private readonly Regex? _ownDigits;

    /// <summary>Another number with the letters of the own one.</summary>
    private readonly Regex? _alike;

    /// <summary>The own number is there: another one behind a word for a document or in a list with it.</summary>
    private readonly Regex? _beside;

    /// <summary>The own number is not there: "Rechnung 4711", "Rg.Nr. 12", "Nr. 12", "RE4711", and any number of the same kind.</summary>
    private readonly Regex _instead;

    /// <param name="number">The number as it is written on the document, folded (<see cref="PaymentMatcher.Fold"/>).</param>
    public DocumentNumbers(string number)
    {
        var compact = PaymentMatcher.Compact(number);
        var digits = string.Concat(compact.Where(char.IsAsciiDigit)).TrimStart('0');
        var onlyDigits = compact.All(char.IsAsciiDigit);
        _letters = string.Concat(compact.TakeWhile(char.IsAsciiLetterLower));
        var instead = $"(?:{Document}|{NotOfOtherThings}{Nr}){Between}{Words}(?<![0-9])(?!0*{digits}(?![a-z0-9]))[a-z]*[0-9]";
        _instead = Pattern(instead);
        if (compact.Length is 0 or > LongestNumber || (onlyDigits && compact.Length < Short))
        {
            return;
        }

        if (!onlyDigits)
        {
            _own = Own(compact);
            _alike = Alike(compact);
        }

        if (!Plain().IsMatch(number))
        {
            // letters among the digits ("A12-B34"): nobody leaves only some of them out
            return;
        }

        var groups = Groups().Matches(number).Select(m => m.Value).ToList();
        if (groups is [{ Length: >= 7 } run] && Year().IsMatch(run[..4]))
        {
            groups = [run[..4], run[4..]];
        }

        // the group that counts is the last one, but the first in "42/2026"
        var yearFirst = Year().IsMatch(groups[0]);
        var yearLast = groups.Count > 1 && !yearFirst && Year().IsMatch(groups[^1]);
        var at = groups.Count - (yearLast ? 2 : 1);
        var length = groups[at].Length;
        _likeADay = yearFirst && groups is [_, { Length: 2 }, { Length: 2 }];

        // between a year and a longer number may be anything, else only a dash, a slash or a dot
        var (sign, most) = yearFirst && groups[^1].Length >= 3 ? ("[^a-z0-9;~]", 3) : ("[-/.]", 1);
        string With(string counter, string between, Func<string, string> others) => string.Join(between, groups.Select((g, i) => i == at ? counter : others(g)));

        // 2026-0043 and 20260043, but not 20261003
        var one = $"(?!{AYear}{NoDigitBehind})[0-9]{{{length}}}";
        var whole = $"(?:{With(yearLast ? "[0-9]{1,6}" : one, $"{sign}{{1,{most}}}", Shape)}|(?!{groups[0]}{MonthAndDay}){With(one, string.Empty, g => g)}){Ended}";
        var any = $"(?:{whole}|{one}{Ended})";
        _beside = Pattern($"{Document}{Between}{any}|;{NoPhone}(?:{Joined}{any}| *{whole})|{NoWordBefore}(?:{any}{Joined}|{whole} *(?:(?:vom|v|am)\\.? *)?);");
        if (groups.Sum(g => g.Length) < Short)
        {
            return;
        }

        // "R2026-0042" and "Nr. 2026-0042" are the own number, "GS-2026-0042" is not
        _ownDigits = Pattern($"(?:(?<![a-z])(?<letters>[a-z]+)[-/]?)?{NoDigitBefore}{With(groups[at], $"{sign}{{0,{most}}}", g => g)}{NoDigitBehind}");

        // 2026-98 is another one than 2026-101, which has no zeros before it
        var least = yearFirst && groups[at][0] != '0' ? Math.Max(length - 1, 1) : length;

        // "Oktober 2026 1190,00" is an amount, "2026-0041,42" is not; "10/2026" is a month, unless the own number is 42/2026
        var counter = groups.Count == 1 ? $"(?!{AYear}{NoDigitBehind})[0-9]{{{length},{(onlyDigits ? string.Empty : length + MoreDigits)}}}"
            : yearLast ? "[0-9]{1,6}"
            : $"(?![1-9][0-9]*,[0-9]{{2}}{NoDigitBehind})[0-9]{{{least},{length + MoreDigits}}}";
        var noMonth = yearLast ? string.Empty : $"(?!(?:0[1-9]|1[0-2])[-/.]{AYear}{NoDigitBehind})";
        _instead = Pattern($"{instead}|{NoDigitBefore}{noMonth}{With(counter, $"{sign}{{0,{most}}}", Shape)}{NoDigitBehind}");
    }

    /// <summary>Whether <paramref name="purpose"/> (folded) seems to name another document.</summary>
    public bool NamesAnother(string purpose)
    {
        try
        {
            var text = purpose.Replace(';', ',').Replace('~', ' ');
            var rest = _own?.Replace(text, Here) ?? text;
            var named = rest != text;
            rest = GermanIban().Replace(rest, Gone);
            rest = LongWord().Replace(rest, m => IbanCheck.IsValid(m.Value) ? Gone : m.Value);
            rest = Day().Replace(rest, Gone);
            rest = _likeADay ? rest : IsoDay().Replace(rest, Gone);

            // before customer numbers go: "Kundennr. 10815RE-2026-0041"; beside the own number the letters must begin a word: "Ware 2026 ..." is none
            if (_alike?.Matches(rest).Any(m => !named || m.Index == 0 || !char.IsAsciiLetterLower(rest[m.Index - 1])) == true)
            {
                return true;
            }

            rest = Money().Replace(Labelled().Replace(rest, Gone), Gone);
            rest = _ownDigits?.Replace(rest, m =>
            {
                if (m.Groups["letters"] is { Success: true } letters && !IsWord(letters.Value))
                {
                    return m.Value;
                }

                named = true;
                return Here;
            }) ?? rest;
            return named ? _beside?.IsMatch(rest) == true : _instead.IsMatch(rest);
        }
        catch (RegexMatchTimeoutException)
        {
            return true;
        }
    }

    private static Regex Pattern(string pattern) => new(pattern, RegexOptions.CultureInvariant, Limit);

    /// <summary>Another group of the same kind: a year for a year, else as many digits.</summary>
    private static string Shape(string group) => Year().IsMatch(group) ? AYear : $"[0-9]{{{group.Length}}}";

    /// <summary>The number itself with its letters, whatever separates its characters, and no longer number that only begins with it.</summary>
    private static Regex Own(string number)
    {
        var (before, after) = number.Length < Short ? ("(?<![a-z0-9])", "(?![a-z0-9])") : (char.IsAsciiDigit(number[0]) ? NoDigitBefore : string.Empty, char.IsAsciiDigit(number[^1]) ? NoDigitBehind : string.Empty);
        return Pattern(before + string.Join("[^a-z0-9]*", number.Select(c => c.ToString())) + after);
    }

    /// <summary>Another number of the same kind: the same letters with as many digits or more.</summary>
    private static Regex Alike(string number)
        => Pattern((number.Length < Short ? "(?<![a-z0-9])" : string.Empty) + string.Join("[^a-z0-9;~]{0,3}", number.Select(c => char.IsAsciiDigit(c) ? "[0-9]" : c.ToString())));

    /// <summary>Whether letters directly before the digits say no more than that a number follows, or are those of the number itself.</summary>
    private bool IsWord(string letters) => letters == _letters || NumberWord().IsMatch(letters);

    [GeneratedRegex("[0-9]+")]
    private static partial Regex Groups();

    /// <summary>A number whose digits stand together behind its letters.</summary>
    [GeneratedRegex("^[^0-9]*[0-9]+([^a-z0-9]+[0-9]+)*[^a-z0-9]*$")]
    private static partial Regex Plain();

    [GeneratedRegex("^(?:r|" + Document + "|" + Nr + ")$")]
    private static partial Regex NumberWord();

    [GeneratedRegex("^" + AYear + "$")]
    private static partial Regex Year();

    [GeneratedRegex("(?<![a-z0-9])de[0-9]{2}( ?[0-9]{4}){4} ?[0-9]{2}(?![a-z0-9])")]
    private static partial Regex GermanIban();

    [GeneratedRegex("(?<![a-z0-9])[a-z]{2}[0-9]{2}[a-z0-9]{11,30}(?![a-z0-9])")]
    private static partial Regex LongWord();

    /// <summary>"03.10.2026", "3.10.", "3. Oktober 2026"; not a number with letters or a dash before it.</summary>
    [GeneratedRegex(NotInANumber + @"(?:0?[1-9]|[12][0-9]|3[01])\. ?(?:(?:0?[1-9]|1[0-2])\.(?: ?(?:19|20)[0-9]{2}(?![-/]?[0-9])|[0-9]{2})?|(?:jan|feb|maerz|mrz|apr|mai|jun|jul|aug|sep|okt|nov|dez)[a-z]*\.?(?: ?(?:19|20)[0-9]{2}(?![-/]?[0-9]))?)(?![0-9])")]
    private static partial Regex Day();

    /// <summary>"2026-10-03".</summary>
    [GeneratedRegex(NotInANumber + "(?:19|20)[0-9]{2}-(?:0[1-9]|1[0-2])-(?:0[1-9]|[12][0-9]|3[01])(?![0-9])")]
    private static partial Regex IsoDay();

    /// <summary>"Kundennr. 10815", "Kd.-Nr. K-10815", "Mandat M-2026-0815": numbers that say what they are, up to the letters of a document.</summary>
    [GeneratedRegex("(?<![a-z])(?:(?:(?:kunden|kdn|kd|mitglieds?|vertrags?|mandats?|glaeubiger|konto|kto)[ .-]{0,2}(?:nr|nummer|no|id|referenz|ref)|mandat|mref|cred|blz)[ .:+#-]{0,4}"
        + NoDocument + "[a-z]{0,6}-?[0-9](?:" + NoDocument + "[a-z0-9])*(?:[-.](?=[a-z0-9]*[0-9])(?:" + NoDocument + "[a-z0-9])+)*|(?:kunde|kd)[ .:]{0,3}[0-9]+(?![-/.]?[a-z0-9]))")]
    private static partial Regex Labelled();

    /// <summary>"1.190,00 EUR", "100 Euro", "EUR 119,00": an amount that says its currency.</summary>
    [GeneratedRegex("(?<![0-9a-z.,]|[0-9a-z][-/])(?:[0-9][0-9.]*[.,][0-9]{2} ?(?:euro?(?![a-z])|\u20ac)|[1-9][0-9]{0,2}(?:\\.[0-9]{3})* ?(?:euro?(?![a-z])|\u20ac)(?! ?[0-9]))|(?:(?<![a-z])euro?|\u20ac) ?[0-9][0-9.]*[.,][0-9]{2}(?![0-9])")]
    private static partial Regex Money();
}
