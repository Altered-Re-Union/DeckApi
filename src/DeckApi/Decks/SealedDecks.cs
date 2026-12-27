using System.Security.Claims;
using DeckApi.Auth;
using DeckApi.Data;

namespace DeckApi.Decks;

/// <summary>
/// Sealed decks are always archived (<c>isDraft: true</c>), whatever the owner or the old API says. A sealed deck only
/// makes sense in its tournament: BGA does not get it from the player's deck list (altered-bga-api lists
/// <c>isDraft=false</c> decks only) but from altered-draft's sealed decklist, then loads it by id, where
/// <c>isDraft</c> is ignored. Archiving keeps them out of every other BGA table.
/// </summary>
public static class SealedDecks
{
    public const string Format = "sealed";

    public static void KeepArchived(Deck deck)
    {
        if (deck.Format == Format) deck.IsDraft = true;
    }

    /// <summary>
    /// altered-draft (<c>X-Api-Key</c> = <c>ApiKeys:AlteredDraft</c>) relaying a player's own token. BGA's tokens only
    /// carry <c>read-decks</c>, and altered-draft must still save the random deck of a player who built none.
    /// </summary>
    public static bool IsSealedService(HttpRequest request, IConfiguration config) =>
        ApiKeyAuthenticationHandler.Matches(request.Headers[ApiKeyAuthenticationHandler.HeaderName], config["ApiKeys:AlteredDraft"]);

    /// <summary>
    /// Behind <see cref="AuthPolicies.WriteDecksOrSealedService"/>: without <c>write-deck</c>, the caller got in with
    /// altered-draft's key, which only opens sealed decks.
    /// </summary>
    public static bool MayWrite(ClaimsPrincipal user, IConfiguration config, string? format) =>
        format == Format || DeckClaims.CanWrite(user, config);
}
