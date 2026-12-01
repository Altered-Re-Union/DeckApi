using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DeckApi.Deckfmt;

/// <summary>Outcome of one look at <c>Deckfmt:ManifestUrl</c>: the table files loaded, the ones refused and why.</summary>
public sealed record DeckfmtRefresh(IReadOnlyList<string> Loaded, IReadOnlyList<string> Refused, string? Error);

/// <summary>
/// Follows the Deckfmt tables CardApi publishes (<c>Deckfmt:ManifestUrl</c>, <c>deckfmt/manifest.json</c> in the
/// formats bucket: <c>{latest, versions: [{version, revision, path, sha256}]}</c>), so a new set decodes and encodes
/// without a redeploy. Read at startup (before the first request), then every <c>Deckfmt:RefreshSeconds</c> (default
/// 600, 0 = startup only). A table is loaded when it is newer than the one in use, matches its sha256 and keeps every
/// code of the revision it replaces (<see cref="DeckfmtTables.TryAdd"/>); anything else keeps the tables in use, the
/// embedded ones at worst. Empty <c>Deckfmt:ManifestUrl</c>: the embedded tables only.
/// </summary>
public sealed partial class DeckfmtTablesRefresher(
    DeckfmtTables tables, IHttpClientFactory httpFactory, IConfiguration config, TimeProvider clock,
    ILogger<DeckfmtTablesRefresher> logger) : BackgroundService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly HashSet<string> _reported = new(StringComparer.Ordinal);

    public Uri? ManifestUrl => config["Deckfmt:ManifestUrl"] is { Length: > 0 } url ? new Uri(url) : null;

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        if (ManifestUrl is not null) await RefreshAsync(cancellationToken);
        await base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var seconds = config.GetValue("Deckfmt:RefreshSeconds", 600);
        if (ManifestUrl is null || seconds <= 0) return;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(seconds), clock, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            await RefreshAsync(stoppingToken);
        }
    }

    public async Task<DeckfmtRefresh> RefreshAsync(CancellationToken ct)
    {
        if (ManifestUrl is not { } url) return new DeckfmtRefresh([], [], "Deckfmt:ManifestUrl is not configured.");
        var loaded = new List<string>();
        var refused = new List<string>();
        await _gate.WaitAsync(ct);
        try
        {
            var http = httpFactory.CreateClient(nameof(DeckfmtTablesRefresher));
            var manifest = await http.GetFromJsonAsync<Manifest>(url, JsonOptions, ct)
                ?? throw new InvalidDataException("Empty Deckfmt manifest.");
            foreach (var entry in manifest.Versions.OrderBy(e => e.Version).ThenBy(e => e.Revision))
            {
                if (tables.Versions.TryGetValue(entry.Version, out var known) && known.Revision >= entry.Revision) continue;
                if (Refusal(entry, await FetchAsync(http, url, entry, ct)) is { } why) refused.Add($"{entry.Path}: {why}");
                else loaded.Add(entry.Path);
            }
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or InvalidDataException
                                  && !ct.IsCancellationRequested)
        {
            logger.LogWarning(e, "Deckfmt tables from {Url} not read, the tables in use stay", url);
            return new DeckfmtRefresh(loaded, refused, e.Message);
        }
        finally
        {
            _gate.Release();
        }

        if (loaded.Count > 0)
            logger.LogInformation("Deckfmt tables loaded from {Url}: {Tables}; encoding with version {Latest}", url, string.Join(", ", loaded), tables.Latest);
        foreach (var reason in refused.Where(_reported.Add))
            logger.LogWarning("Deckfmt table refused, the tables in use stay: {Reason}", reason);
        return new DeckfmtRefresh(loaded, refused, null);
    }

    /// <summary>The table file of an entry, or null when its name is not a table file's (it must sit next to the manifest).</summary>
    private static async Task<byte[]?> FetchAsync(HttpClient http, Uri manifestUrl, ManifestEntry entry, CancellationToken ct) =>
        TableFileName().IsMatch(entry.Path) ? await http.GetByteArrayAsync(new Uri(manifestUrl, entry.Path), ct) : null;

    private string? Refusal(ManifestEntry entry, byte[]? file)
    {
        if (file is null) return "not a table file name (vN.rM.json)";
        if (!string.Equals(Convert.ToHexStringLower(SHA256.HashData(file)), entry.Sha256, StringComparison.OrdinalIgnoreCase))
            return "sha256 does not match the manifest";
        DeckfmtConfig table;
        try
        {
            table = DeckfmtConfig.Parse(file);
        }
        catch (Exception e) when (e is JsonException or ArgumentException)
        {
            return e.Message;
        }
        if (table.Version != entry.Version || table.Revision != entry.Revision)
            return $"holds v{table.Version}.r{table.Revision}, not v{entry.Version}.r{entry.Revision}";
        return tables.TryAdd(table);
    }

    [GeneratedRegex(@"^v\d{1,4}\.r\d{1,4}\.json$")]
    private static partial Regex TableFileName();

    private sealed record Manifest(int Latest, List<ManifestEntry> Versions);

    private sealed record ManifestEntry(int Version, int Revision, string Path, string Sha256);
}
