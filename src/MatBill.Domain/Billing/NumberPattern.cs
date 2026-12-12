using System.Globalization;
using System.Text.RegularExpressions;

namespace MatBill.Domain.Billing;

/// <summary>
/// The pattern of a number range ("RE-{YYYY}-{NNNN}"): <c>{YYYY}</c> the year, <c>{YY}</c> its last two digits, <c>{MM}</c> the month and <c>{N…}</c> the
/// counter with as many digits as there are Ns. The counter starts again with a new year when the pattern has the year, and with a new month when it has the month.
/// The German tokens of earlier versions (<c>{JJJJ}</c>, <c>{JJ}</c>) still work, so saved patterns keep their meaning.
/// </summary>
public static partial class NumberPattern
{
    [GeneratedRegex(@"\{(YYYY|YY|JJJJ|JJ|MM|N+)\}")]
    private static partial Regex TokenRegex();

    [GeneratedRegex(@"\{N+\}")]
    private static partial Regex CounterRegex();

    [GeneratedRegex(@"\{(YYYY|YY|JJJJ|JJ)\}")]
    private static partial Regex YearRegex();

    /// <summary>What is wrong with a pattern, as the key of a text (<c>NumberPattern.*</c> in Resources/Texts), or null when it can be used.</summary>
    public static string? Problem(string? pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
        {
            return "NumberPattern.Empty";
        }

        if (CounterRegex().Matches(pattern).Count != 1)
        {
            return "NumberPattern.Counter";
        }

        if (pattern.Length > 40)
        {
            return "NumberPattern.TooLong";
        }

        var rest = TokenRegex().Replace(pattern, string.Empty);
        return rest.Contains('{') || rest.Contains('}') ? "NumberPattern.Unknown" : null;
    }

    /// <summary>The period in which the counter counts: "2026", "2026-10" or "" for a counter that never starts again.</summary>
    public static string PeriodKey(string pattern, DateOnly date)
    {
        var year = YearRegex().IsMatch(pattern);
        var month = pattern.Contains("{MM}", StringComparison.Ordinal);
        return (year, month) switch
        {
            (true, true) => date.ToString("yyyy-MM", CultureInfo.InvariantCulture),
            (true, false) => date.ToString("yyyy", CultureInfo.InvariantCulture),
            (false, true) => date.ToString("yyyy-MM", CultureInfo.InvariantCulture),
            _ => string.Empty,
        };
    }

    public static string Format(string pattern, DateOnly date, long counter)
        => TokenRegex().Replace(pattern, m => m.Groups[1].Value switch
        {
            "YYYY" or "JJJJ" => date.ToString("yyyy", CultureInfo.InvariantCulture),
            "YY" or "JJ" => date.ToString("yy", CultureInfo.InvariantCulture),
            "MM" => date.ToString("MM", CultureInfo.InvariantCulture),
            var n => counter.ToString(new string('0', n.Length), CultureInfo.InvariantCulture),
        });

    /// <summary>The texts of the problems (the keys <see cref="Problem"/> returns), English and German – the same as MatBill's catalog (Resources/Texts/NumberPattern.json; MatBill's test holds them together). MatBill Desktop shows the German one.</summary>
    public static readonly IReadOnlyDictionary<string, (string En, string De)> Texts = new Dictionary<string, (string En, string De)>(StringComparer.Ordinal)
    {
        ["NumberPattern.Empty"] = ("The pattern must not be empty.", "Das Muster darf nicht leer sein."),
        ["NumberPattern.Counter"] = ("The pattern needs exactly one counter, for example {NNNN}.", "Das Muster braucht genau einen Zähler, zum Beispiel {NNNN}."),
        ["NumberPattern.TooLong"] = ("The pattern is too long (40 characters at most).", "Das Muster ist zu lang (höchstens 40 Zeichen)."),
        ["NumberPattern.Unknown"] = ("Unknown placeholder. Allowed are {YYYY}, {YY}, {MM} and {NNNN}.", "Unbekannter Platzhalter. Erlaubt sind {YYYY}, {YY}, {MM} und {NNNN}."),
    };

    /// <summary>The text of a problem's key in a language (<c>de</c> or <c>en</c>); the key itself when it is unknown.</summary>
    public static string Describe(string key, string language = "de")
        => Texts.TryGetValue(key, out var text) ? (language == "en" ? text.En : text.De) : key;
}
