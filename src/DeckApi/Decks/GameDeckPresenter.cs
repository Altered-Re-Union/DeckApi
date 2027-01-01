using System.Text.Json.Nodes;
using DeckApi.Cards;
using DeckApi.Data;

namespace DeckApi.Decks;

/// <summary>
/// A deck as Altered Arena's game engines read it (the app, its lobby, nextgen-rust), in the shape of the old
/// <c>GET /api/bga/decks/{id}</c>: its cards by type (<c>deckCardsByType</c>), the hero in <c>alterator</c>, its legality in
/// <c>deckLegality.resume</c>, each Unique with its contents (<c>elements</c>: costs and powers; <c>uniqueReduced</c>: the
/// <c>idGd</c> of each ability's Trigger, Condition and Output, main abilities then the support one). Added to that shape:
/// <list type="bullet">
/// <item><c>format</c> of the deck;</item>
/// <item><c>playsAs</c> of a card shown in another print than its canonical one (an alternate art, a promo): the canonical
/// reference, which the engines know.</item>
/// </list>
/// </summary>
public sealed class GameDeckPresenter(ICardCatalog catalog)
{
    /// <summary>The deck; null when the card catalog is not loaded or a Unique's contents cannot be read now.</summary>
    public async Task<JsonObject?> RenderAsync(Deck deck, string? locale, CancellationToken ct)
    {
        if (!catalog.IsLoaded) return null;

        var cardLocale = locale ?? DeckPresenter.DefaultCardLocale;
        var lines = DeckContent.Read(deck)
            .SelectMany(line =>
            {
                var parsed = CardReference.TryParse(line.Reference, out var r) ? r : null;
                var canonical = CanonicalOf(line.Reference, parsed);
                var uniqueRef = parsed is { IsUnique: true } ? parsed : null;
                return DeckCanonicalizer.Materialize([line], deck.AltArtOverrides)
                    .Select(print => (
                        Canonical: canonical,
                        UniqueRef: uniqueRef,
                        LookupRef: uniqueRef is not null ? canonical : print.Reference,
                        Print: print));
            })
            .ToList();

        var (cards, upstreamFailed) = await catalog.LookupCardsAsync(
            lines.SelectMany(l => l.LookupRef == l.Canonical ? [l.Canonical] : new[] { l.LookupRef, l.Canonical }), ct);

        var missingUniques = lines
            .Where(l => l.UniqueRef is not null && !cards.ContainsKey(l.Canonical))
            .Select(l => l.UniqueRef!)
            .DistinctBy(r => r.BoosterReference, StringComparer.Ordinal)
            .ToList();
        if (missingUniques.Count > 0 && (upstreamFailed || missingUniques.Any(catalog.IsKnownUnique)))
            return null;

        var byType = new JsonObject();
        (string Reference, string Canonical, CatalogCard? Card)? hero = null;
        var count = 0;
        foreach (var (canonical, uniqueRef, lookupRef, print) in lines)
        {
            // A print missing from the card data (some promos, non-booster Uniques): the card is its canonical one
            var card = cards.GetValueOrDefault(lookupRef) ?? cards.GetValueOrDefault(canonical);
            var type = card?.CardType?.Reference;
            var json = Card(print.Reference, canonical, uniqueRef is not null, card, cardLocale);
            var group = GroupOf(type);
            if (group == "hero") hero ??= (print.Reference, canonical, card);
            else count += print.Quantity;
            if (byType[group] is not JsonObject lineGroup) byType[group] = lineGroup = new JsonObject { ["deckUserListCard"] = new JsonArray() };
            lineGroup["deckUserListCard"]!.AsArray().Add(new JsonObject { ["quantity"] = print.Quantity, ["card"] = json });
        }

        var faction = deck.HeroFaction ?? hero?.Card?.Faction?.Code;
        var result = new JsonObject
        {
            ["id"] = deck.Id.ToString(),
            ["name"] = deck.Name,
            ["format"] = deck.Format,
            ["faction"] = faction is not null ? new JsonObject { ["reference"] = faction } : null,
        };
        var resume = new JsonObject { ["globalValidity"] = deck.Legal };
        foreach (var rule in deck.LegalityDetail ?? []) resume[rule.Rule] = rule.Ok;
        result["deckLegality"] = new JsonObject { ["resume"] = resume };
        if (hero is { } h)
        {
            var alterator = new JsonObject
            {
                ["reference"] = h.Reference,
                ["name"] = h.Card is null ? null : CatalogCard.Localize(h.Card.Name, cardLocale),
            };
            if (h.Reference != h.Canonical) alterator["playsAs"] = h.Canonical;
            result["alterator"] = alterator;
        }
        result["cardQuantity"] = count;
        result["deckCardsByType"] = byType;
        return result;
    }

    private string CanonicalOf(string reference, CardReference? parsed) =>
        catalog.CanonicalReference(reference)
        ?? (parsed is { IsUnique: true } ? parsed.BoosterReference : reference);

    private static JsonObject Card(string reference, string canonical, bool unique, CatalogCard? card, string locale)
    {
        var json = new JsonObject
        {
            ["reference"] = reference,
            ["name"] = card is null ? null : CatalogCard.Localize(card.Name, locale),
            ["cardType"] = new JsonObject { ["reference"] = card?.CardType?.Reference },
            ["subTypes"] = new JsonArray((card?.CardSubTypes ?? []).Select(s => (JsonNode?)s.Reference).ToArray()),
            ["rarity"] = new JsonObject { ["reference"] = card?.Rarity?.Reference },
            ["mainFaction"] = new JsonObject { ["reference"] = card?.Faction?.Code },
        };
        if (reference != canonical) json["playsAs"] = canonical;
        if (card is null) return json;
        // A Unique has every power, 0 when the card data leaves it out: the engines ask for them all
        int? none = unique ? 0 : null;
        json["elements"] = new JsonObject
        {
            ["MAIN_COST"] = card.MainCost,
            ["RECALL_COST"] = card.RecallCost,
            ["FOREST_POWER"] = card.ForestPower ?? none,
            ["MOUNTAIN_POWER"] = card.MountainPower ?? none,
            ["OCEAN_POWER"] = card.OceanPower ?? none,
        };
        if (unique)
        {
            json["uniqueReduced"] = new JsonArray((card.Abilities ?? [])
                .OrderBy(a => string.Equals(a.Kind, "echo", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
                .ThenBy(a => a.Line ?? int.MaxValue)
                .Select(a => (JsonNode)new JsonObject
                {
                    ["effects"] = new JsonArray(new[] { a.Trigger, a.Condition, a.Output }
                        .Where(p => p?.IdGd > 0).Select(p => (JsonNode)p!.IdGd).ToArray()),
                }).ToArray());
        }
        return json;
    }

    /// <summary>The group of a card in <c>deckCardsByType</c>; a card whose type is not known is with the characters.</summary>
    private static string GroupOf(string? type) => type switch
    {
        null => "character",
        _ when type.Contains("HERO", StringComparison.OrdinalIgnoreCase) => "hero",
        _ when type.Contains("PERMANENT", StringComparison.OrdinalIgnoreCase) => "permanent",
        _ => type.ToLowerInvariant(),
    };
}
