using System.Globalization;
using System.Text;

namespace DeckApi.Search;

/// <summary>
/// Parsed case- and accent-insensitive multi-term text filter, safe under
/// <c>InvariantGlobalization=true</c> (does not rely on ICU normalization tables).
/// Parses, deduplicates, and caps query terms once so callers never re-normalize per item
/// and cannot swap haystack and query arguments.
/// </summary>
public readonly struct TextFilter
{
    /// <summary>Upper bound on distinct terms kept from a query to guard SQL plans and loops.</summary>
    public const int MaxTerms = 10;

    private readonly string[]? _foldedTerms;
    private readonly string[]? _sqlLikePatterns;

    private TextFilter(string[] foldedTerms, string[] sqlLikePatterns)
    {
        _foldedTerms = foldedTerms;
        _sqlLikePatterns = sqlLikePatterns;
    }

    public static TextFilter Empty => default;

    public bool IsEmpty => _foldedTerms is null or { Length: 0 };

    /// <summary>Folded, deduplicated, capped terms for in-memory matching.</summary>
    public IReadOnlyList<string> Terms => _foldedTerms ?? [];

    /// <summary>
    /// LIKE-escaped <c>%term%</c> patterns (with curly apostrophes folded) for SQL
    /// <c>unaccent(column) ILIKE unaccent(pattern) ESCAPE '\'</c> queries. Keeping raw
    /// Unicode characters here guarantees exact symmetry with PostgreSQL <c>unaccent</c>.
    /// </summary>
    public IReadOnlyList<string> SqlLikePatterns => _sqlLikePatterns ?? [];

    public static TextFilter Parse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return Empty;

        var normalizedApostrophes = raw.Replace('\u2018', '\'').Replace('\u2019', '\'');
        var rawTokens = normalizedApostrophes.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (rawTokens.Length == 0) return Empty;

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var foldedTerms = new List<string>(Math.Min(rawTokens.Length, MaxTerms));
        var sqlPatterns = new List<string>(Math.Min(rawTokens.Length, MaxTerms));

        foreach (var token in rawTokens)
        {
            var folded = Fold(token);
            if (folded.Length == 0 || !seen.Add(folded))
                continue;

            foldedTerms.Add(folded);
            sqlPatterns.Add("%" + EscapeLike(token) + "%");

            if (foldedTerms.Count >= MaxTerms)
                break;
        }

        return foldedTerms.Count == 0
            ? Empty
            : new TextFilter([.. foldedTerms], [.. sqlPatterns]);
    }

    public bool Matches(string? text)
    {
        if (IsEmpty) return true;
        if (string.IsNullOrEmpty(text)) return false;
        return MatchesFolded(Fold(text));
    }

    /// <summary>Matches against text already normalized with <see cref="Fold"/>.</summary>
    public bool MatchesFolded(ReadOnlySpan<char> foldedText)
    {
        if (IsEmpty) return true;
        if (foldedText.IsEmpty) return false;

        foreach (var term in _foldedTerms!)
        {
            if (!foldedText.Contains(term, StringComparison.Ordinal))
                return false;
        }

        return true;
    }

    public static string Fold(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;

        var sb = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark)
                continue;

            AppendFolded(sb, ch);
        }

        return sb.ToString();
    }

    private static string EscapeLike(string value) =>
        value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    private static void AppendFolded(StringBuilder sb, char ch)
    {
        switch (ch)
        {
            case '\u2018' or '\u2019':
                sb.Append('\'');
                break;
            case 'À' or 'Á' or 'Â' or 'Ã' or 'Ä' or 'Å' or 'Ā' or 'Ă' or 'Ą'
                or 'à' or 'á' or 'â' or 'ã' or 'ä' or 'å' or 'ā' or 'ă' or 'ą':
                sb.Append('a');
                break;
            case 'Ç' or 'Ć' or 'Ĉ' or 'Ċ' or 'Č' or 'ç' or 'ć' or 'ĉ' or 'ċ' or 'č':
                sb.Append('c');
                break;
            case 'Ď' or 'Đ' or 'Ð' or 'ď' or 'đ' or 'ð':
                sb.Append('d');
                break;
            case 'È' or 'É' or 'Ê' or 'Ë' or 'Ē' or 'Ĕ' or 'Ė' or 'Ę' or 'Ě'
                or 'è' or 'é' or 'ê' or 'ë' or 'ē' or 'ĕ' or 'ė' or 'ę' or 'ě':
                sb.Append('e');
                break;
            case 'Ĝ' or 'Ğ' or 'Ġ' or 'Ģ' or 'ĝ' or 'ğ' or 'ġ' or 'ģ':
                sb.Append('g');
                break;
            case 'Ĥ' or 'Ħ' or 'ĥ' or 'ħ':
                sb.Append('h');
                break;
            case 'Ì' or 'Í' or 'Î' or 'Ï' or 'Ĩ' or 'Ī' or 'Ĭ' or 'Į' or 'İ'
                or 'ì' or 'í' or 'î' or 'ï' or 'ĩ' or 'ī' or 'ĭ' or 'į' or 'ı':
                sb.Append('i');
                break;
            case 'Ĵ' or 'ĵ':
                sb.Append('j');
                break;
            case 'Ķ' or 'ķ':
                sb.Append('k');
                break;
            case 'Ĺ' or 'Ļ' or 'Ľ' or 'Ŀ' or 'Ł' or 'ĺ' or 'ļ' or 'ľ' or 'ŀ' or 'ł':
                sb.Append('l');
                break;
            case 'Ñ' or 'Ń' or 'Ņ' or 'Ň' or 'ñ' or 'ń' or 'ņ' or 'ň':
                sb.Append('n');
                break;
            case 'Ò' or 'Ó' or 'Ô' or 'Õ' or 'Ö' or 'Ø' or 'Ō' or 'Ŏ' or 'Ő'
                or 'ò' or 'ó' or 'ô' or 'õ' or 'ö' or 'ø' or 'ō' or 'ŏ' or 'ő':
                sb.Append('o');
                break;
            case 'Ŕ' or 'Ŗ' or 'Ř' or 'ŕ' or 'ŗ' or 'ř':
                sb.Append('r');
                break;
            case 'Ś' or 'Ŝ' or 'Ş' or 'Š' or 'ś' or 'ŝ' or 'ş' or 'š':
                sb.Append('s');
                break;
            case 'Ţ' or 'Ť' or 'Ŧ' or 'ţ' or 'ť' or 'ŧ':
                sb.Append('t');
                break;
            case 'Ù' or 'Ú' or 'Û' or 'Ü' or 'Ũ' or 'Ū' or 'Ŭ' or 'Ů' or 'Ű' or 'Ų'
                or 'ù' or 'ú' or 'û' or 'ü' or 'ũ' or 'ū' or 'ŭ' or 'ů' or 'ű' or 'ų':
                sb.Append('u');
                break;
            case 'Ŵ' or 'ŵ':
                sb.Append('w');
                break;
            case 'Ý' or 'Ŷ' or 'Ÿ' or 'ý' or 'ÿ' or 'ŷ':
                sb.Append('y');
                break;
            case 'Ź' or 'Ż' or 'Ž' or 'ź' or 'ż' or 'ž':
                sb.Append('z');
                break;
            case 'Œ' or 'œ':
                sb.Append("oe");
                break;
            case 'Æ' or 'æ':
                sb.Append("ae");
                break;
            case 'ß' or 'ẞ':
                sb.Append("ss");
                break;
            case 'Þ' or 'þ':
                sb.Append("th");
                break;
            default:
                sb.Append(char.ToLowerInvariant(ch));
                break;
        }
    }
}
