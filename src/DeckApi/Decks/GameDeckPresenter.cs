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
    /// <summary>The deck; null when the contents of one of its Uniques cannot be read now (uniques-search-api unreachable).</summary>
    public async Task<JsonObject?> RenderAsync(Deck deck, string? locale, CancellationToken ct)
    {
        var cardLocale = locale ?? DeckPresenter.DefaultCardLocale;
        var lines = DeckContent.Read(deck)
            .SelectMany(line => DeckCanonicalizer.Materialize([line], deck.AltArtOverrides).Select(print => (Canonical: line.Reference, Print: print)))
            .ToList();
        var cards = await catalog.GetCardsAsync(lines.SelectMany(l => new[] { l.Print.Reference, l.Canonical }), ct);
        var uniques = lines.Select(l => l.Canonical).Where(r => IsUnique(r) && !cards.ContainsKey(r)).ToList();
        if (uniques.Count > 0)
        {
            // A Unique that does not exist stays without contents (the deck is illegal); one that does must not
            var resolved = await catalog.ResolveAsync(uniques, ct);
            if (uniques.Any(r => resolved[r].Known)) return null;
        }

        var byType = new JsonObject();
        JsonObject? hero = null;
        var count = 0;
        foreach (var (canonical, print) in lines)
        {
            // A print missing from the card data (some promos): the card is its canonical one
            var card = cards.GetValueOrDefault(print.Reference) ?? cards.GetValueOrDefault(canonical);
            var type = card?.CardType?.Reference;
            var json = Card(print.Reference, canonical, card, cardLocale);
            var group = GroupOf(type);
            if (group == "hero") hero ??= json;
            else count += print.Quantity;
            if (byType[group] is not JsonObject lineGroup) byType[group] = lineGroup = new JsonObject { ["deckUserListCard"] = new JsonArray() };
            lineGroup["deckUserListCard"]!.AsArray().Add(new JsonObject { ["quantity"] = print.Quantity, ["card"] = json });
        }

        var result = new JsonObject
        {
            ["id"] = deck.Id.ToString(),
            ["name"] = deck.Name,
            ["format"] = deck.Format,
            ["faction"] = deck.HeroFaction is { } faction ? new JsonObject { ["reference"] = faction } : null,
        };
        var resume = new JsonObject { ["globalValidity"] = deck.Legal };
        foreach (var rule in deck.LegalityDetail ?? []) resume[rule.Rule] = rule.Ok;
        result["deckLegality"] = new JsonObject { ["resume"] = resume };
        if (hero is not null)
        {
            result["alterator"] = new JsonObject { ["reference"] = hero["reference"]!.GetValue<string>(), ["name"] = hero["name"]?.GetValue<string>() };
            if (hero["playsAs"] is { } playsAs) result["alterator"]!["playsAs"] = playsAs.GetValue<string>();
        }
        result["cardQuantity"] = count;
        result["deckCardsByType"] = byType;
        return result;
    }

    private static bool IsUnique(string reference) => CardReference.TryParse(reference, out var r) && r.IsUnique;

    private static JsonObject Card(string reference, string canonical, CatalogCard? card, string locale)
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
        var unique = IsUnique(canonical);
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
            json["uniqueReduced"] = new JsonArray(card.Abilities
                .OrderBy(a => a.Kind == "echo" ? 1 : 0)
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
