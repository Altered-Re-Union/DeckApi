namespace DeckApi.Deckfmt;

/// <summary>
/// The Deckfmt tables this process decodes and encodes with, one per wire-format version: the embedded
/// Deckfmt/Config/v*.json first, then the revisions and versions CardApi publishes (<see cref="DeckfmtTablesRefresher"/>).
/// A table is only ever added or replaced by a later revision that keeps every code of the one it replaces
/// (<see cref="DeckfmtConfig.CannotBeReplacedBy"/>): a blob encoded with any table this process used still decodes.
/// </summary>
public sealed class DeckfmtTables
{
    /// <summary>The tables behind <see cref="DeckfmtConfig.For"/>, <see cref="DeckfmtConfig.Latest"/>.</summary>
    public static DeckfmtTables Shared { get; } = new(DeckfmtConfig.LoadEmbedded());

    private readonly Lock _gate = new();
    private IReadOnlyDictionary<int, DeckfmtConfig> _versions;

    public DeckfmtTables(IEnumerable<DeckfmtConfig> tables)
    {
        _versions = tables.ToDictionary(t => t.Version);
        if (_versions.Count == 0) throw new ArgumentException("At least one Deckfmt table is needed.", nameof(tables));
    }

    public IReadOnlyDictionary<int, DeckfmtConfig> Versions => Volatile.Read(ref _versions);

    /// <summary>The version new blobs are encoded with.</summary>
    public int Latest => Versions.Keys.Max();

    /// <summary>Adds a version, or a later revision of one. Returns why it was refused, null when it is in use.</summary>
    public string? TryAdd(DeckfmtConfig table)
    {
        lock (_gate)
        {
            var current = _versions;
            if (current.TryGetValue(table.Version, out var known))
            {
                if (table.Revision <= known.Revision) return $"revision {table.Revision} is not newer than {known.Revision}";
                if (known.CannotBeReplacedBy(table) is { } why) return why;
            }
            Volatile.Write(ref _versions, new Dictionary<int, DeckfmtConfig>(current) { [table.Version] = table });
            return null;
        }
    }
}
