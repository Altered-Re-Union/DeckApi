using System.Globalization;

namespace DeckApi.Search;

/// <summary>
/// Parsed case- and accent-insensitive multi-term text filter backed by ICU
/// (<see cref="CompareOptions.IgnoreCase"/> | <see cref="CompareOptions.IgnoreNonSpace"/>)
/// for in-memory matching and LIKE-escaped patterns for PostgreSQL <c>unaccent</c>.
/// </summary>
public readonly struct TextFilter
{
    /// <summary>Upper bound on distinct terms kept from a query to guard SQL plans and loops.</summary>
    public const int MaxTerms = 10;

    private const CompareOptions MatchOptions = CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace;
    private static readonly CompareInfo Compare = CultureInfo.InvariantCulture.CompareInfo;
    private static readonly StringComparer TermComparer = Compare.GetStringComparer(MatchOptions);

    private readonly string[]? _terms;
    private readonly string[]? _sqlLikePatterns;

    private TextFilter(string[] terms, string[] sqlLikePatterns)
    {
        _terms = terms;
        _sqlLikePatterns = sqlLikePatterns;
    }

    public static TextFilter Empty => default;

    public bool IsEmpty => _terms is null or { Length: 0 };

    public IReadOnlyList<string> Terms => _terms ?? [];

    /// <summary>
    /// LIKE-escaped <c>%term%</c> patterns (with curly apostrophes normalized) for SQL
    /// <c>unaccent(column) ILIKE unaccent(pattern) ESCAPE '\'</c> queries.
    /// </summary>
    public IReadOnlyList<string> SqlLikePatterns => _sqlLikePatterns ?? [];

    public static TextFilter Parse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return Empty;

        var terms = raw
            .Replace('\u2018', '\'')
            .Replace('\u2019', '\'')
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Where(t => !TermComparer.Equals(t, string.Empty))
            .Distinct(TermComparer)
            .Take(MaxTerms)
            .ToArray();

        if (terms.Length == 0) return Empty;

        var sqlPatterns = Array.ConvertAll(terms, static t => "%" + EscapeLike(t) + "%");
        return new TextFilter(terms, sqlPatterns);
    }

    public bool Matches(string? text)
    {
        if (IsEmpty) return true;
        if (string.IsNullOrEmpty(text)) return false;

        foreach (var term in _terms!)
        {
            if (Compare.IndexOf(text, term, MatchOptions) < 0)
                return false;
        }

        return true;
    }

    private static string EscapeLike(string value) =>
        value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
}
