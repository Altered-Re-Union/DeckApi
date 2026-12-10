using System.Globalization;
using System.Text;

namespace DeckApi.Cards;

/// <summary>
/// Case- and accent-insensitive text normalization and matching, safe under
/// <c>InvariantGlobalization=true</c> (does not rely on ICU normalization tables).
/// </summary>
public static class TextSearch
{
    public static string Normalize(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;

        var sb = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark)
                continue;

            var folded = FoldChar(ch);
            if (folded is not null)
            {
                sb.Append(folded);
                continue;
            }

            sb.Append(char.ToLowerInvariant(ch));
        }

        return sb.ToString();
    }

    public static string[] Terms(string? query)
    {
        var normalized = Normalize(query).Trim();
        return normalized.Length == 0
            ? []
            : normalized.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
    }

    public static bool Matches(string? haystack, string? query)
    {
        var terms = Terms(query);
        if (terms.Length == 0) return true;
        if (string.IsNullOrEmpty(haystack)) return false;

        var h = Normalize(haystack);
        foreach (var term in terms)
        {
            if (!h.Contains(term, StringComparison.Ordinal))
                return false;
        }

        return true;
    }

    private static string? FoldChar(char ch) => ch switch
    {
        '\u2018' or '\u2019' => "'",
        'À' or 'Á' or 'Â' or 'Ã' or 'Ä' or 'Å' or 'Ā' or 'Ă' or 'Ą' or 'à' or 'á' or 'â' or 'ã' or 'ä' or 'å' or 'ā' or 'ă' or 'ą' => "a",
        'Ç' or 'Ć' or 'Ĉ' or 'Ċ' or 'Č' or 'ç' or 'ć' or 'ĉ' or 'ċ' or 'č' => "c",
        'Ď' or 'Đ' or 'Ð' or 'ď' or 'đ' or 'ð' => "d",
        'È' or 'É' or 'Ê' or 'Ë' or 'Ē' or 'Ĕ' or 'Ė' or 'Ę' or 'Ě' or 'è' or 'é' or 'ê' or 'ë' or 'ē' or 'ĕ' or 'ė' or 'ę' or 'ě' => "e",
        'Ĝ' or 'Ğ' or 'Ġ' or 'Ģ' or 'ĝ' or 'ğ' or 'ġ' or 'ģ' => "g",
        'Ĥ' or 'Ħ' or 'ĥ' or 'ħ' => "h",
        'Ì' or 'Í' or 'Î' or 'Ï' or 'Ĩ' or 'Ī' or 'Ĭ' or 'Į' or 'İ' or 'ì' or 'í' or 'î' or 'ï' or 'ĩ' or 'ī' or 'ĭ' or 'į' or 'ı' => "i",
        'Ĵ' or 'ĵ' => "j",
        'Ķ' or 'ķ' => "k",
        'Ĺ' or 'Ļ' or 'Ľ' or 'Ŀ' or 'Ł' or 'ĺ' or 'ļ' or 'ľ' or 'ŀ' or 'ł' => "l",
        'Ñ' or 'Ń' or 'Ņ' or 'Ň' or 'ñ' or 'ń' or 'ņ' or 'ň' => "n",
        'Ò' or 'Ó' or 'Ô' or 'Õ' or 'Ö' or 'Ø' or 'Ō' or 'Ŏ' or 'Ő' or 'ò' or 'ó' or 'ô' or 'õ' or 'ö' or 'ø' or 'ō' or 'ŏ' or 'ő' => "o",
        'Ŕ' or 'Ŗ' or 'Ř' or 'ŕ' or 'ŗ' or 'ř' => "r",
        'Ś' or 'Ŝ' or 'Ş' or 'Š' or 'ś' or 'ŝ' or 'ş' or 'š' => "s",
        'Ţ' or 'Ť' or 'Ŧ' or 'ţ' or 'ť' or 'ŧ' => "t",
        'Ù' or 'Ú' or 'Û' or 'Ü' or 'Ũ' or 'Ū' or 'Ŭ' or 'Ů' or 'Ű' or 'Ų' or 'ù' or 'ú' or 'û' or 'ü' or 'ũ' or 'ū' or 'ŭ' or 'ů' or 'ű' or 'ų' => "u",
        'Ŵ' or 'ŵ' => "w",
        'Ý' or 'Ŷ' or 'Ÿ' or 'ý' or 'ÿ' or 'ŷ' => "y",
        'Ź' or 'Ż' or 'Ž' or 'ź' or 'ż' or 'ž' => "z",
        'Œ' or 'œ' => "oe",
        'Æ' or 'æ' => "ae",
        'ß' or 'ẞ' => "ss",
        'Þ' or 'þ' => "th",
        _ => null,
    };
}
