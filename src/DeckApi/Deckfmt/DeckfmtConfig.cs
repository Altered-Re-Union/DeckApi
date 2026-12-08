using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DeckApi.Deckfmt;

/// <summary>
/// Loads the mapping tables (sets, factions, rarities, products) that
/// EncodableCard/CardRefElements need, from the embedded Deckfmt/Config/v*.json
/// files -- one file per wire-format version, discovered by scanning this
/// assembly's embedded resources so a new version needs nothing but a new
/// json file (see README for what still requires touching the structural
/// Encode/Decode code: a genuinely new bit layout, not just new values).
/// CardApi publishes the tables too (deckfmt/manifest.json): newer revisions
/// and versions are loaded at runtime by DeckfmtTablesRefresher, so a new set
/// needs no redeploy; the embedded ones stay the fallback.
///
/// Adding a set/faction/rarity/product that fits the CURRENT bit-packing
/// scheme is a data-only change: add it to the latest version's json. A
/// structural change (different bit widths, a new "has extra field" rule --
/// see InstanceNumberAppliesToAllRarities) needs a new version file, because
/// a blob already encoded under an older version must keep decoding exactly
/// as it always did.
/// </summary>
public sealed class DeckfmtConfig
{
    public int Version { get; }

    /// <summary>Revision of the table within its version: 1 for the embedded ones, CardApi appends sets as new revisions.</summary>
    public int Revision { get; }

    /// <summary>
    /// When false, the 16-bit instance number is only read when Rarity ==
    /// Unique (RarityId 3) -- any other rarity's card id carrying a trailing
    /// number (e.g. a serialized/numbered non-unique print) silently loses
    /// it. When true (every shipped version so far), the instance number is
    /// an explicit flag independent of rarity, so any rarity can carry one.
    ///
    /// Version history (one Deckfmt/Config/vN.json each):
    ///   v1 -- initial layout.
    ///   v2 -- MUSUBI numberInFactionBits 5 -> 7: its cards go up to 74 but
    ///         v1 could only encode up to 31. Everything else is identical,
    ///         so v1 blobs keep decoding exactly as before.
    /// </summary>
    public bool InstanceNumberAppliesToAllRarities { get; }

    /// <summary>
    /// <c>Prefix</c>: what the set's card ids start with, <c>ALT</c> (official cards, the default when the table names
    /// none) or <c>FAN</c> (fan content, published by CardApi as <c>"prefix": "FAN"</c>). The wire format does not carry
    /// it: the set id says it.
    /// </summary>
    public sealed record SetInfo(int Id, string Code, int NumberInFactionBits, bool LegacyRarityBits, string Prefix = DefaultPrefix);

    public const string DefaultPrefix = "ALT";

    private readonly Dictionary<int, SetInfo> _setsById;
    private readonly Dictionary<string, SetInfo> _setsByCode;
    private readonly Dictionary<int, string> _factionCodeById;
    private readonly Dictionary<string, int> _factionIdByCode;
    private readonly Dictionary<int, string> _rarityCodeById;
    private readonly Dictionary<string, int> _rarityIdByCode;
    private readonly Dictionary<int, string> _productCodeById;
    private readonly Dictionary<string, int> _productIdByCode;

    private DeckfmtConfig(Dto dto)
    {
        Version = dto.Version;
        Revision = dto.Revision;
        InstanceNumberAppliesToAllRarities = dto.InstanceNumberAppliesToAllRarities;

        _setsById = dto.Sets.ToDictionary(
            s => s.Id, s => new SetInfo(s.Id, s.Code, s.NumberInFactionBits, s.LegacyRarityBits, s.Prefix ?? DefaultPrefix));
        _setsByCode = dto.Sets.ToDictionary(
            s => s.Code, s => new SetInfo(s.Id, s.Code, s.NumberInFactionBits, s.LegacyRarityBits, s.Prefix ?? DefaultPrefix));
        _factionCodeById = dto.Factions.ToDictionary(f => f.Id, f => f.Code);
        _factionIdByCode = dto.Factions.ToDictionary(f => f.Code, f => f.Id);
        _rarityCodeById = dto.Rarities.ToDictionary(r => r.Id, r => r.Code);
        _rarityIdByCode = dto.Rarities.ToDictionary(r => r.Code, r => r.Id);
        _productCodeById = dto.Products.ToDictionary(p => p.Id, p => p.Code);
        _productIdByCode = dto.Products.ToDictionary(p => p.Code, p => p.Id);
    }

    public bool HasSetId(int id) => _setsById.ContainsKey(id);

    public bool HasProductId(int id) => _productCodeById.ContainsKey(id);

    public SetInfo SetById(int id) =>
        _setsById.TryGetValue(id, out var set)
            ? set
            : throw new DecodingException($"Invalid SetCode ID ({id})");

    public SetInfo SetByCode(string code) =>
        _setsByCode.TryGetValue(code, out var set)
            ? set
            : throw new ArgumentException($"Unrecognized set code: {code}");

    public string FactionCode(int id) =>
        _factionCodeById.TryGetValue(id, out var code)
            ? code
            : throw new EncodingException($"Invalid faction: {id}");

    public int FactionId(string code) =>
        _factionIdByCode.TryGetValue(code, out var id)
            ? id
            : throw new ArgumentException($"Unrecognized faction: {code}");

    public string RarityCode(int id) =>
        _rarityCodeById.TryGetValue(id, out var code)
            ? code
            : throw new EncodingException($"Invalid rarity: {id}");

    public int RarityId(string code) =>
        _rarityIdByCode.TryGetValue(code, out var id)
            ? id
            : throw new ArgumentException($"Unrecognized rarity: {code}");

    /// <summary>Booster (the default product) is null and isn't in the table -- "B" maps to it.</summary>
    public string? ProductCode(int? id) => id switch
    {
        null => "B",
        _ when _productCodeById.TryGetValue(id.Value, out var code) => code,
        _ => throw new EncodingException($"Invalid product: {id}"),
    };

    public int? ProductId(string code) => code switch
    {
        "B" => null,
        _ when _productIdByCode.TryGetValue(code, out var id) => id,
        _ => throw new ArgumentException($"Unrecognized product: {code}"),
    };

    // The tables in use: the embedded ones, then the ones CardApi publishes (DeckfmtTables, DeckfmtTablesRefresher).
    public static int Latest => DeckfmtTables.Shared.Latest;

    public static bool IsKnownVersion(int version) => DeckfmtTables.Shared.Versions.ContainsKey(version);

    public static DeckfmtConfig For(int version) =>
        DeckfmtTables.Shared.Versions.TryGetValue(version, out var config)
            ? config
            : throw new DecodingException($"Invalid version ({version})");

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <summary>A table in the Deckfmt/Config/vN.json shape (CardApi's deckfmt/vN.rM.json adds <c>revision</c>).</summary>
    public static DeckfmtConfig Parse(ReadOnlySpan<byte> json)
    {
        var dto = JsonSerializer.Deserialize<Dto>(json, JsonOptions) ?? throw new JsonException("Empty Deckfmt table.");
        if (dto.Version < 1 || dto.Sets.Count == 0 || dto.Factions.Count == 0 || dto.Rarities.Count == 0)
            throw new JsonException("Not a Deckfmt table: version, sets, factions and rarities are required.");
        return new DeckfmtConfig(dto);
    }

    /// <summary>The embedded Deckfmt/Config/v*.json tables.</summary>
    public static IReadOnlyList<DeckfmtConfig> LoadEmbedded()
    {
        var assembly = Assembly.GetExecutingAssembly();
        var configs = new List<DeckfmtConfig>();
        foreach (var resourceName in assembly.GetManifestResourceNames())
        {
            if (!resourceName.Contains(".Deckfmt.Config.", StringComparison.Ordinal) ||
                !resourceName.EndsWith(".json", StringComparison.Ordinal))
            {
                continue;
            }

            using var stream = assembly.GetManifestResourceStream(resourceName)
                ?? throw new InvalidOperationException($"Could not open embedded resource {resourceName}");
            var dto = JsonSerializer.Deserialize<Dto>(stream, JsonOptions)
                ?? throw new InvalidOperationException($"Empty deckfmt config resource {resourceName}");
            configs.Add(new DeckfmtConfig(dto));
        }

        if (configs.Count == 0)
        {
            throw new InvalidOperationException("No Deckfmt/Config/v*.json embedded resources were found.");
        }

        return configs;
    }

    /// <summary>
    /// Why <paramref name="newer"/> (a later revision of this version) cannot replace this table, null when it can: it
    /// must keep every set, faction, rarity and product with the same id and bits, so a blob already encoded decodes
    /// exactly as before. It may only add codes.
    /// </summary>
    public string? CannotBeReplacedBy(DeckfmtConfig newer)
    {
        if (newer.Version != Version) return $"version {newer.Version} is not {Version}";
        if (newer.InstanceNumberAppliesToAllRarities != InstanceNumberAppliesToAllRarities)
            return "instanceNumberAppliesToAllRarities changed";
        foreach (var (id, set) in _setsById)
        {
            if (!newer._setsById.TryGetValue(id, out var other) || other != set) return $"set {id} ({set.Code}) changed or removed";
        }
        foreach (var (kind, mine, theirs) in new[]
                 {
                     ("faction", _factionCodeById, newer._factionCodeById),
                     ("rarity", _rarityCodeById, newer._rarityCodeById),
                     ("product", _productCodeById, newer._productCodeById),
                 })
        {
            foreach (var (id, code) in mine)
            {
                if (!theirs.TryGetValue(id, out var other) || other != code) return $"{kind} {id} ({code}) changed or removed";
            }
        }
        return null;
    }

    private sealed class Dto
    {
        public int Version { get; init; }
        public int Revision { get; init; } = 1;
        public bool InstanceNumberAppliesToAllRarities { get; init; }
        public List<ProductDto> Products { get; init; } = [];
        public List<FactionDto> Factions { get; init; } = [];
        public List<RarityDto> Rarities { get; init; } = [];
        public List<SetDto> Sets { get; init; } = [];
    }

    private sealed class ProductDto
    {
        public int Id { get; init; }
        public string Code { get; init; } = "";
    }

    private sealed class FactionDto
    {
        public int Id { get; init; }
        public string Code { get; init; } = "";
    }

    private sealed class RarityDto
    {
        public int Id { get; init; }
        public string Code { get; init; } = "";
    }

    private sealed class SetDto
    {
        public int Id { get; init; }
        public string Code { get; init; } = "";
        public int NumberInFactionBits { get; init; }
        public bool LegacyRarityBits { get; init; }
        public string? Prefix { get; init; }
    }
}
