using System.Text.Json;
using System.Threading.Channels;
using DeckApi.Data;
using DeckApi.Formats;
using DeckApi.Validation;
using Microsoft.EntityFrameworkCore;

namespace DeckApi.Admin;

public sealed record RevalidationReport(string Format, int Processed, int Changed, int Skipped, int CatalogUnavailable, int SeasonsAdded);

/// <summary>
/// Recomputes legality of every deck of a format, drafts included, in batches. Sealed decks are skipped: their pool
/// can only be read with the owner's own token. A deck legal in the current season gets it in <c>validSeasons</c>;
/// <paramref name="backfill"/> also checks every past season (see <see cref="DeckValidationService.BackfillSeasonsAsync"/>).
/// </summary>
public sealed class DeckRevalidator(DeckDbContext db, DeckValidationService validation, ILogger<DeckRevalidator> logger)
{
    public async Task<RevalidationReport> RunAsync(FormatDefinition format, bool backfill, CancellationToken ct)
    {
        int processed = 0, changed = 0, skipped = 0, unavailable = 0, seasonsAdded = 0;
        Guid? after = null;
        const int batchSize = 200;

        while (true)
        {
            var query = db.Decks.Where(d => d.Format == format.Code);
            if (after is { } last) query = query.Where(d => d.Id.CompareTo(last) > 0);
            var batch = await query.OrderBy(d => d.Id).Take(batchSize).ToListAsync(ct);
            if (batch.Count == 0) break;

            foreach (var deck in batch)
            {
                var before = (deck.Legal, JsonSerializer.Serialize(deck.ValidationErrors));
                var seasonsBefore = deck.ValidSeasons.Length;
                var outcome = await validation.RevalidateAsync(deck, caller: null, ct);
                if (backfill) await validation.BackfillSeasonsAsync(deck, ct);
                seasonsAdded += deck.ValidSeasons.Length - seasonsBefore;
                processed++;
                switch (outcome)
                {
                    case ValidationOutcome.SkippedNeedsCaller: skipped++; break;
                    case ValidationOutcome.CatalogUnavailable: unavailable++; break;
                    default:
                        if (before != (deck.Legal, JsonSerializer.Serialize(deck.ValidationErrors))) changed++;
                        break;
                }
            }
            await db.SaveChangesAsync(ct);
            db.ChangeTracker.Clear();
            after = batch[^1].Id;
        }

        logger.LogInformation("Revalidated {Format} ({Season}): {Processed} processed, {Changed} changed, {Skipped} skipped, {Unavailable} catalog unavailable, {SeasonsAdded} seasons added",
            format.Code, format.Season?.Code, processed, changed, skipped, unavailable, seasonsAdded);
        return new RevalidationReport(format.Code, processed, changed, skipped, unavailable, seasonsAdded);
    }
}

/// <summary>
/// Runs format revalidations in the background, one at a time, so an admin action (e.g. a season switch from the
/// website) answers immediately. A format already waiting or running is not queued twice: a run that ends with rules
/// that changed meanwhile queues the format again.
/// <para>
/// Each finished run stores the fingerprint of the rules it used (<c>format_revalidations</c>).
/// <see cref="EnqueueStaleAsync"/> queues every format whose current rules differ from it: at startup, once the rules
/// and the season selections are loaded, and after each look at CardApi's rules (<see cref="FormatConfigRefresher"/>).
/// A change published while DeckApi was down, or a run cut short by a restart, is revalidated that way.
/// </para>
/// </summary>
public sealed class RevalidationQueue(IServiceScopeFactory scopes, TimeProvider clock, ILogger<RevalidationQueue> logger) : BackgroundService
{
    private readonly Channel<string> _queue = Channel.CreateUnbounded<string>();
    private readonly HashSet<string> _pending = new(StringComparer.Ordinal);
    private string? _running;

    /// <summary>Last finished revalidation per format, for <c>GET /api/admin/formats/{format}/season</c>.</summary>
    public IReadOnlyDictionary<string, (DateTimeOffset FinishedAt, RevalidationReport? Report, string? Error)> Last => _last;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTimeOffset, RevalidationReport?, string?)> _last = new();

    public bool IsPending(string format) { lock (_pending) return _pending.Contains(format) || _running == format; }

    public void Enqueue(string format)
    {
        lock (_pending)
        {
            if (_running == format || !_pending.Add(format)) return;
        }
        _queue.Writer.TryWrite(format);
    }

    /// <summary>
    /// Queues the formats whose current rules are not the ones their decks were last revalidated against, and returns
    /// them. The first time (nothing stored yet) the current rules are recorded as the reference without revalidating:
    /// the decks were validated against them already, as far as anyone knows.
    /// </summary>
    public async Task<IReadOnlyList<string>> EnqueueStaleAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DeckDbContext>();
        var current = FormatFingerprint.Of(scope.ServiceProvider.GetRequiredService<IFormatCatalog>());
        var stored = await db.FormatRevalidations.AsNoTracking().ToDictionaryAsync(r => r.Format, r => r.Fingerprint, StringComparer.Ordinal, ct);

        if (stored.Count == 0)
        {
            foreach (var (format, fingerprint) in current) await StoreAsync(db, format, fingerprint, overwrite: false, ct);
            logger.LogInformation("Format fingerprints recorded for {Count} formats (first run): nothing revalidated", current.Count);
            return [];
        }

        var stale = current.Where(kv => stored.GetValueOrDefault(kv.Key) != kv.Value).Select(kv => kv.Key).Order(StringComparer.Ordinal).ToList();
        foreach (var format in stale) Enqueue(format);
        if (stale.Count > 0) logger.LogInformation("Rules changed since the last revalidation of {Formats}: revalidation queued", string.Join(", ", stale));
        return stale;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Hosted services start in order: the rules (FormatConfigRefresher) and the season selections are loaded.
        try
        {
            await EnqueueStaleAsync(stoppingToken);
        }
        catch (Exception e) when (!stoppingToken.IsCancellationRequested)
        {
            logger.LogWarning(e, "Could not check which formats changed since their last revalidation");
        }

        await foreach (var code in _queue.Reader.ReadAllAsync(stoppingToken))
        {
            lock (_pending)
            {
                _pending.Remove(code);
                _running = code;
            }
            var requeue = false;
            try
            {
                using var scope = scopes.CreateScope();
                var catalog = scope.ServiceProvider.GetRequiredService<IFormatCatalog>();
                var format = catalog.Find(code);
                if (format is null) continue;
                var fingerprint = FormatFingerprint.Of(format);
                var report = await scope.ServiceProvider.GetRequiredService<DeckRevalidator>().RunAsync(format, backfill: false, stoppingToken);
                await StoreAsync(scope.ServiceProvider.GetRequiredService<DeckDbContext>(), code, fingerprint, overwrite: true, stoppingToken);
                _last[code] = (clock.GetUtcNow(), report, null);
                requeue = catalog.Find(code) is { } now && FormatFingerprint.Of(now) != fingerprint;
            }
            catch (Exception e) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(e, "Background revalidation of {Format} failed", code);
                _last[code] = (clock.GetUtcNow(), null, e.Message);
            }
            finally
            {
                lock (_pending) _running = null;
            }
            if (requeue) Enqueue(code);
        }
    }

    /// <summary>Upsert: several instances may record the same format at once.</summary>
    private Task StoreAsync(DeckDbContext db, string format, string fingerprint, bool overwrite, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        return overwrite
            ? db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO format_revalidations (format, fingerprint, revalidated_at) VALUES ({format}, {fingerprint}, {now})
                ON CONFLICT (format) DO UPDATE SET fingerprint = excluded.fingerprint, revalidated_at = excluded.revalidated_at
                """, ct)
            : db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO format_revalidations (format, fingerprint, revalidated_at) VALUES ({format}, {fingerprint}, {now})
                ON CONFLICT (format) DO NOTHING
                """, ct);
    }
}
