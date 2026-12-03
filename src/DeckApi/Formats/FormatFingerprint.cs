using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DeckApi.Formats;

/// <summary>
/// Hash of what a format's legality depends on: its rules (seasons and their bans included), the current season, the
/// effective ban lists (shared lists included) and the unique pool. Two definitions with the same fingerprint give
/// every deck the same legality. Ban lists a format allows (sandbox, sealed) are left out: they do not change it.
/// </summary>
public static class FormatFingerprint
{
    public static string Of(FormatDefinition f)
    {
        var rules = JsonSerializer.Serialize(f, FormatCatalog.JsonOptions)
            + "|" + f.Season?.Code
            + "|" + (f.AllowBanned ? "" : string.Join(',', f.EffectiveBanned))
            + "|" + (f.AllowSuspended ? "" : string.Join(',', f.EffectiveSuspended))
            + "|" + string.Join(',', (f.UniqueAllowlistRefs ?? []).Order(StringComparer.Ordinal));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(rules)));
    }

    /// <summary>Per format: the fingerprint of its current season's rules.</summary>
    public static Dictionary<string, string> Of(IFormatCatalog catalog) =>
        catalog.All.ToDictionary(f => f.Code, Of, StringComparer.Ordinal);
}
