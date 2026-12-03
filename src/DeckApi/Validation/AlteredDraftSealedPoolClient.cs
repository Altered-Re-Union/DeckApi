using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.Extensions.Caching.Memory;

namespace DeckApi.Validation;

/// <summary>
/// Outcome of a sealed pool lookup. <see cref="Unavailable"/> (altered-draft unreachable, timed out or answering an
/// error) is not a verdict on the deck: the validation keeps it pending instead of storing it as illegal. A missing
/// pool (<see cref="Pool"/> null, not unavailable) is a verdict: no pool is linked to that deck.
/// </summary>
public sealed record SealedPoolLookup(IReadOnlyDictionary<string, int>? Pool, bool Unavailable)
{
    public static readonly SealedPoolLookup NotLinked = new(null, false);
    public static readonly SealedPoolLookup Failed = new(null, true);
}

/// <summary>
/// Sealed pool membership, ported from the PHP <c>AlteredDraftSealedPoolClient</c>:
/// <c>GET {AlteredDraft:BaseUrl}/api/tournament-pool-by-deck?deckId=...</c> with the caller's own bearer
/// (altered-draft resolves the Keycloak sub itself, so a caller only ever sees their own pool).
///
/// altered-draft links each pool to the id of the deck it created. It creates them on DeckApi, so that is
/// <c>Deck.Id</c>; decks it created on the old decks-api were imported with the same id. The old-API id is only
/// tried as a fallback (a deck whose id was taken at import), never first: a deck recreated on the old API gets
/// a new id there that altered-draft does not know.
///
/// Cached per (sub, deckId): 1 h on success, 30 s on an error. A 404 (no pool linked to that deck) is not cached:
/// altered-draft creates the deck first and links it right after, and the next write must see the link.
/// No caller, or altered-draft not configured, is a definitive "not linked": the sealed validator then fails closed.
/// </summary>
public sealed class AlteredDraftSealedPoolClient(HttpClient http, IMemoryCache cache, ILogger<AlteredDraftSealedPoolClient> logger)
{
    private sealed record PoolResponse(Dictionary<string, int>? Cards);

    /// <summary>
    /// The pool of the first of <paramref name="deckIds"/> altered-draft knows (distinct ids, in order). Unavailable
    /// when no pool was found and at least one lookup failed: the missing link may only be a failed call.
    /// </summary>
    public async Task<SealedPoolLookup> GetPoolCountsAsync(IEnumerable<Guid> deckIds, string? sub, string? bearerToken, CancellationToken ct)
    {
        var unavailable = false;
        foreach (var deckId in deckIds.Distinct())
        {
            var lookup = await GetPoolCountsAsync(deckId, sub, bearerToken, ct);
            if (lookup.Pool is not null) return lookup;
            unavailable |= lookup.Unavailable;
        }
        return unavailable ? SealedPoolLookup.Failed : SealedPoolLookup.NotLinked;
    }

    public async Task<SealedPoolLookup> GetPoolCountsAsync(Guid deckId, string? sub, string? bearerToken, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(sub) || string.IsNullOrEmpty(bearerToken) || http.BaseAddress is null) return SealedPoolLookup.NotLinked;

        var key = $"sealed-pool:{sub}:{deckId}";
        if (cache.TryGetValue(key, out SealedPoolLookup? cached) && cached is not null) return cached;

        SealedPoolLookup result;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/tournament-pool-by-deck?deckId={deckId}");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
            using var response = await http.SendAsync(request, ct);
            if (response.IsSuccessStatusCode)
            {
                var cards = (await response.Content.ReadFromJsonAsync<PoolResponse>(ct))?.Cards;
                result = cards is null ? SealedPoolLookup.Failed : new SealedPoolLookup(cards, false);
            }
            else
            {
                logger.LogInformation("altered-draft pool lookup for deck {DeckId} returned {Status}", deckId, (int)response.StatusCode);
                if (response.StatusCode == HttpStatusCode.NotFound) return SealedPoolLookup.NotLinked; // not cached, see above
                result = SealedPoolLookup.Failed;
            }
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            if (ct.IsCancellationRequested) throw;
            logger.LogWarning(e, "altered-draft pool lookup failed for deck {DeckId}", deckId);
            result = SealedPoolLookup.Failed;
        }

        cache.Set(key, result, result.Unavailable ? TimeSpan.FromSeconds(30) : TimeSpan.FromHours(1));
        return result;
    }
}
