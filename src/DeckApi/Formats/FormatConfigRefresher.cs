using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using DeckApi.Admin;

namespace DeckApi.Formats;

/// <summary>Outcome of one look at <c>Formats:ConfigUrl</c>.</summary>
/// <param name="Version">The <c>version</c> CardApi wrote in the file, null when not loaded yet.</param>
/// <param name="Changed">Formats whose rules this file changed.</param>
/// <param name="Revalidating">Formats queued for revalidation: the changed ones, plus any whose rules differ from the
/// ones their decks were last revalidated against (<see cref="RevalidationQueue.EnqueueStaleAsync"/>).</param>
public sealed record FormatConfigReload(bool Loaded, int? Version, IReadOnlyList<string> Changed, string? Error)
{
    public IReadOnlyList<string> Revalidating { get; init; } = [];
}

/// <summary>
/// Follows the format rules CardApi publishes (<c>Formats:ConfigUrl</c>, its <c>deck-formats.json</c> in the formats
/// bucket): ban lists, seasons and the other rules, edited in the website admin. The file is read at startup (before
/// the API serves requests), every <c>Formats:ConfigRefreshSeconds</c> (default 300, 0 = startup only) and on
/// <c>POST /api/admin/formats/reload</c>, which CardApi calls right after publishing. Season pool files
/// (<c>uniqueAllowlist</c>) are read next to it. A file that cannot be read or loaded keeps the current rules.
/// Formats whose rules changed are revalidated in the background. After each look (file changed or not), so are the
/// formats whose rules are not the ones their decks were last revalidated against: a publication missed during a
/// restart, a season that started on its date. At startup that check is the queue's (<see cref="RevalidationQueue"/>),
/// once the season selections are loaded too.
/// </summary>
public sealed class FormatConfigRefresher(
    FormatCatalog catalog, IHttpClientFactory httpFactory, RevalidationQueue revalidations, IConfiguration config,
    TimeProvider clock, ILogger<FormatConfigRefresher> logger) : BackgroundService
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _etag;

    public Uri? ConfigUrl => config["Formats:ConfigUrl"] is { Length: > 0 } url ? new Uri(url) : null;

    /// <summary>The <c>version</c> of the file in use, null while the embedded / <c>ConfigPath</c> rules are.</summary>
    public int? Version { get; private set; }
    public DateTimeOffset? LoadedAt { get; private set; }

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        if (ConfigUrl is not null)
        {
            // Startup: the rules are in place before the first request; the decks were validated against them already.
            var result = await RefreshAsync(force: true, revalidate: false, cancellationToken);
            if (result.Error is not null) logger.LogWarning("Format rules from {Url} not loaded, embedded rules in use: {Error}", ConfigUrl, result.Error);
        }
        await base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var seconds = config.GetValue("Formats:ConfigRefreshSeconds", 300);
        if (ConfigUrl is null || seconds <= 0) return;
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
            await RefreshAsync(force: false, revalidate: true, stoppingToken);
        }
    }

    /// <param name="force">Reads the file even when its ETag did not change.</param>
    public async Task<FormatConfigReload> RefreshAsync(bool force, bool revalidate, CancellationToken ct)
    {
        var result = await LoadAsync(force, ct);
        if (!revalidate || !result.Loaded) return result;
        foreach (var code in result.Changed) revalidations.Enqueue(code);
        IReadOnlyList<string> stale = [];
        try
        {
            stale = await revalidations.EnqueueStaleAsync(ct);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(e, "Could not check which formats changed since their last revalidation");
        }
        return result with { Revalidating = result.Changed.Union(stale).Order(StringComparer.Ordinal).ToList() };
    }

    private async Task<FormatConfigReload> LoadAsync(bool force, CancellationToken ct)
    {
        if (ConfigUrl is not { } url) return new FormatConfigReload(false, null, [], "Formats:ConfigUrl is not configured.");
        await _gate.WaitAsync(ct);
        try
        {
            var http = httpFactory.CreateClient(nameof(FormatConfigRefresher));
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
            if (!force && _etag is not null) request.Headers.IfNoneMatch.Add(new EntityTagHeaderValue(_etag));
            using var response = await http.SendAsync(request, ct);
            if (response.StatusCode == HttpStatusCode.NotModified) return new FormatConfigReload(true, Version, [], null);
            response.EnsureSuccessStatusCode();
            var bytes = await response.Content.ReadAsByteArrayAsync(ct);
            var file = JsonSerializer.Deserialize<FormatConfigFile>(bytes, FormatCatalog.JsonOptions)
                ?? throw new InvalidDataException("Empty format file.");
            using var doc = JsonDocument.Parse(bytes);
            int? version = doc.RootElement.TryGetProperty("version", out var v) && v.TryGetInt32(out var n) ? n : null;

            // Pools are fetched before anything changes: a missing one keeps the current rules.
            var pools = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            foreach (var name in file.Formats.Select(f => f.UniqueAllowlist)
                         .Concat(file.Formats.SelectMany(f => f.Seasons).Select(s => s.UniqueAllowlist))
                         .OfType<string>().Distinct())
                pools[name] = await http.GetByteArrayAsync(new Uri(url, name), ct);

            var before = FormatFingerprint.Of(catalog);
            catalog.Replace(file, name => pools.TryGetValue(name, out var pool) ? new MemoryStream(pool) : null);
            var after = FormatFingerprint.Of(catalog);
            var changed = after.Where(kv => before.GetValueOrDefault(kv.Key) != kv.Value).Select(kv => kv.Key).Order(StringComparer.Ordinal).ToList();

            _etag = response.Headers.ETag?.Tag;
            Version = version;
            LoadedAt = clock.GetUtcNow();
            if (changed.Count > 0)
                logger.LogInformation("Format rules v{Version} loaded from {Url}; changed: {Formats}", version, url, string.Join(", ", changed));
            return new FormatConfigReload(true, version, changed, null);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or InvalidDataException or FileNotFoundException
                                  && !ct.IsCancellationRequested)
        {
            logger.LogWarning(e, "Format rules from {Url} not reloaded", url);
            return new FormatConfigReload(false, Version, [], e.Message);
        }
        finally
        {
            _gate.Release();
        }
    }
}
