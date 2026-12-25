using System.Text.Json;
using System.Text.Json.Nodes;
using DeckApi.Cards;
using DeckApi.Data;
using DeckApi.Decks;
using DeckApi.Search;

namespace DeckApi.Tests.Decks;

/// <summary>A deck as the game engines read it: nextgen-rust's <c>convert::reunion_deck</c> is the reader.</summary>
public class GameDeckPresenterTests
{
    private const string Unique = "ALT_CORE_B_AX_04_U_1";
    private const string AltArt = "ALT_CORE_A_AX_05_R1";

    /// <summary>uniques-search-api's answer for a Unique (the fields read).</summary>
    private static readonly CatalogCard UniqueCard = JsonSerializer.Deserialize<CatalogCard>("""
        {
          "reference": "ALT_CORE_B_AX_04_U_1",
          "name": { "en_US": "Card AX 4", "fr_FR": "Carte AX 4" },
          "cardType": { "reference": "CHARACTER" }, "rarity": { "reference": "UNIQUE" }, "faction": { "code": "YZ" },
          "cardSubTypes": [{ "reference": "MAGE" }],
          "mainCost": 4, "recallCost": 2, "mountainPower": 2,
          "abilities": [
            { "kind": "echo", "line": 1, "trigger": { "idGd": 192, "text": {} }, "condition": { "idGd": 191, "text": {} }, "output": { "idGd": 338, "text": {} } },
            { "kind": "main", "line": 1, "trigger": { "idGd": 22, "text": {} }, "condition": { "idGd": 191, "text": {} }, "output": { "idGd": 152, "text": {} } },
            { "kind": "main", "line": 2, "trigger": { "idGd": 24, "text": {} }, "output": { "idGd": 500, "text": {} } }
          ]
        }
        """, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

    /// <summary>The synthetic catalog, with a Unique's card when uniques-search-api answers.</summary>
    private sealed class Catalog(CatalogCard? unique, bool known = true, bool loaded = true, bool upstreamFailed = false) : ICardCatalog
    {
        private readonly CardCatalog _inner = TestCards.LoadedCatalog();
        public int ResolveCalls { get; private set; }
        public bool IsLoaded => loaded;
        public DateTimeOffset? LoadedAt => loaded ? _inner.LoadedAt : null;
        public int Count => loaded ? _inner.Count : 0;
        public FamilyInfo? GetFamily(string family) => loaded ? _inner.GetFamily(family) : null;
        public CatalogCard? GetPrint(string reference) => loaded ? _inner.GetPrint(reference) : null;
        public string? CanonicalReference(string reference) => loaded ? _inner.CanonicalReference(reference) : null;
        public IReadOnlyCollection<string> FamiliesMatchingName(TextFilter filter) => loaded ? _inner.FamiliesMatchingName(filter) : [];

        public Task<IReadOnlyDictionary<string, ResolvedCard>> ResolveAsync(IEnumerable<string> references, CancellationToken ct)
        {
            ResolveCalls++;
            if (!loaded) throw new CatalogUnavailableException();
            return Task.FromResult<IReadOnlyDictionary<string, ResolvedCard>>(references.Distinct().ToDictionary(r => r, _ => new ResolvedCard(null, known, false, null, null)));
        }

        public Task<IReadOnlyDictionary<string, CatalogCard>> GetCardsAsync(IEnumerable<string> references, CancellationToken ct) =>
            Task.FromResult<IReadOnlyDictionary<string, CatalogCard>>(references.Distinct()
                .Select(r => r == unique?.Reference ? unique : (loaded ? _inner.GetPrint(r) : null)).OfType<CatalogCard>().ToDictionary(c => c.Reference));

        public async Task<CardLookupResult> LookupCardsAsync(IEnumerable<string> references, CancellationToken ct) =>
            new(await GetCardsAsync(references, ct), upstreamFailed);
    }

    private static Deck Deck(params DeckLine[] lines)
    {
        var deck = new Deck
        {
            Id = Guid.Parse("01a2a7b2-1d8a-710b-9eff-f02639ba0518"),
            Name = "Test",
            Format = "frontier",
            Compressed = "",
            Legal = false,
            LegalityDetail = [new LegalityRule("hero", true), new LegalityRule("deckSize", false)],
            AltArtOverrides = new AltArtOverrides { Cards = new() { ["ALT_CORE_B_AX_05_R1"] = [new DeckLine(AltArt, 1)] } },
        };
        DeckContent.Apply(deck, lines, null);
        (deck.HeroReference, deck.HeroFaction) = (TestCards.AxHero, "AX");
        return deck;
    }

    private static readonly DeckLine[] Lines = [new(TestCards.AxHero, 1), new("ALT_CORE_B_AX_05_R1", 3), new(Unique, 1)];
    private static readonly DeckLine[] NonUniqueLines = [new(TestCards.AxHero, 1), new("ALT_CORE_B_AX_05_R1", 3)];

    private static JsonObject CardOf(JsonObject deck, string group, string reference) =>
        deck["deckCardsByType"]![group]!["deckUserListCard"]!.AsArray().Select(l => l!["card"]!.AsObject()).Single(c => c["reference"]!.GetValue<string>() == reference);

    [Fact]
    public async Task Gives_the_hero_the_cards_by_type_the_format_and_the_legality()
    {
        var json = (await new GameDeckPresenter(new Catalog(UniqueCard)).RenderAsync(Deck(Lines), null, default))!;

        Assert.Equal("frontier", json["format"]!.GetValue<string>());
        Assert.Equal("AX", json["faction"]!["reference"]!.GetValue<string>());
        Assert.Equal(TestCards.AxHero, json["alterator"]!["reference"]!.GetValue<string>());
        Assert.Equal("Hero AX (fr)", json["alterator"]!["name"]!.GetValue<string>());
        Assert.Equal(4, json["cardQuantity"]!.GetValue<int>()); // without the hero
        Assert.Equal("""{"globalValidity":false,"hero":true,"deckSize":false}""", json["deckLegality"]!["resume"]!.ToJsonString());
        Assert.Equal(["character", "hero"], json["deckCardsByType"]!.AsObject().Select(g => g.Key).Order());
    }

    [Fact]
    public async Task Gives_a_Unique_its_own_costs_powers_faction_and_abilities_the_support_one_last()
    {
        var json = (await new GameDeckPresenter(new Catalog(UniqueCard)).RenderAsync(Deck(Lines), "en", default))!;
        var card = CardOf(json, "character", Unique);

        Assert.Equal("Card AX 4", card["name"]!.GetValue<string>());
        Assert.Equal("YZ", card["mainFaction"]!["reference"]!.GetValue<string>());
        Assert.Equal("""{"MAIN_COST":4,"RECALL_COST":2,"FOREST_POWER":0,"MOUNTAIN_POWER":2,"OCEAN_POWER":0}""", card["elements"]!.ToJsonString());
        Assert.Equal("""[{"effects":[22,191,152]},{"effects":[24,500]},{"effects":[192,191,338]}]""", card["uniqueReduced"]!.ToJsonString());
        Assert.Null(card["playsAs"]);
    }

    [Fact]
    public async Task Tells_the_card_an_alternate_art_plays_as()
    {
        var json = (await new GameDeckPresenter(new Catalog(UniqueCard)).RenderAsync(Deck(Lines), null, default))!;

        Assert.Equal("ALT_CORE_B_AX_05_R1", CardOf(json, "character", AltArt)["playsAs"]!.GetValue<string>());
        Assert.Null(CardOf(json, "character", "ALT_CORE_B_AX_05_R1")["playsAs"]);
        Assert.Null(CardOf(json, "character", AltArt)["uniqueReduced"]);
    }

    [Fact]
    public async Task Is_unavailable_while_a_Unique_that_exists_cannot_be_read()
    {
        Assert.Null(await new GameDeckPresenter(new Catalog(null)).RenderAsync(Deck(Lines), null, default));

        // One that does not exist stays in the deck, without contents: the deck is illegal, and the game says so
        var json = (await new GameDeckPresenter(new Catalog(null, known: false)).RenderAsync(Deck(Lines), null, default))!;
        Assert.Null(CardOf(json, "character", Unique)["elements"]);
    }

    [Fact]
    public async Task Is_unavailable_when_catalog_is_not_loaded_for_both_unique_and_non_unique_decks()
    {
        var catalog = new Catalog(null, loaded: false);
        Assert.Null(await new GameDeckPresenter(catalog).RenderAsync(Deck(Lines), null, default));
        Assert.Null(await new GameDeckPresenter(catalog).RenderAsync(Deck(NonUniqueLines), null, default));
        Assert.Equal(0, catalog.ResolveCalls);
    }

    [Fact]
    public async Task Is_unavailable_immediately_when_upstream_lookup_fails_without_calling_resolve()
    {
        var catalog = new Catalog(null, known: false, upstreamFailed: true);
        Assert.Null(await new GameDeckPresenter(catalog).RenderAsync(Deck(Lines), null, default));
        Assert.Null(await new GameDeckPresenter(catalog).RenderAsync(Deck(new(TestCards.AxHero, 1), new("ALT_FUGUE_B_AX_04_U_1", 1)), null, default));
        Assert.Equal(0, catalog.ResolveCalls);
    }

    [Fact]
    public async Task Resolves_non_booster_unique_print_via_booster_reference_and_emits_playsAs()
    {
        const string nonBoosterUnique = "ALT_CORE_A_AX_04_U_1";
        var deck = Deck(new(TestCards.AxHero, 1), new(nonBoosterUnique, 1));

        var json = (await new GameDeckPresenter(new Catalog(UniqueCard)).RenderAsync(deck, "en", default))!;
        var card = CardOf(json, "character", nonBoosterUnique);

        Assert.Equal(Unique, card["playsAs"]!.GetValue<string>());
        Assert.Equal("Card AX 4", card["name"]!.GetValue<string>());
        Assert.NotNull(card["elements"]);
        Assert.NotNull(card["uniqueReduced"]);
    }

    [Fact]
    public async Task Emits_alterator_playsAs_for_alt_art_hero_and_falls_back_to_hero_faction()
    {
        // Pre-catalog deck: promo hero stored directly and HeroFaction left null
        var deck = Deck(new("ALT_CORE_P_AX_01_C", 1), new("ALT_CORE_B_AX_05_R1", 3));
        deck.HeroReference = null;
        deck.HeroFaction = null;
        deck.AltArtOverrides = null;

        var json = (await new GameDeckPresenter(new Catalog(UniqueCard)).RenderAsync(deck, "en", default))!;

        Assert.Equal("AX", json["faction"]!["reference"]!.GetValue<string>());
        Assert.Equal("ALT_CORE_P_AX_01_C", json["alterator"]!["reference"]!.GetValue<string>());
        Assert.Equal(TestCards.AxHero, json["alterator"]!["playsAs"]!.GetValue<string>());
    }

    [Fact]
    public async Task Orders_abilities_by_kind_case_insensitively_and_line_and_handles_null_abilities()
    {
        var outOfOrder = JsonSerializer.Deserialize<CatalogCard>("""
            {
              "reference": "ALT_CORE_B_AX_04_U_1",
              "name": { "en_US": "Card AX 4" },
              "cardType": { "reference": "CHARACTER" }, "rarity": { "reference": "UNIQUE" }, "faction": { "code": "AX" },
              "mainCost": 3, "recallCost": 2,
              "abilities": [
                { "kind": "ECHO", "line": 1, "output": { "idGd": 338 } },
                { "kind": "MAIN", "line": 2, "output": { "idGd": 500 } },
                { "kind": "main", "line": 1, "output": { "idGd": 152 } }
              ]
            }
            """, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

        var json = (await new GameDeckPresenter(new Catalog(outOfOrder)).RenderAsync(Deck(Lines), "en", default))!;
        Assert.Equal("""[{"effects":[152]},{"effects":[500]},{"effects":[338]}]""",
            CardOf(json, "character", Unique)["uniqueReduced"]!.ToJsonString());

        var nullAbilities = JsonSerializer.Deserialize<CatalogCard>("""
            {
              "reference": "ALT_CORE_B_AX_04_U_1",
              "name": { "en_US": "Card AX 4" },
              "cardType": { "reference": "CHARACTER" }, "rarity": { "reference": "UNIQUE" }, "faction": { "code": "AX" },
              "abilities": null
            }
            """, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

        var nullJson = (await new GameDeckPresenter(new Catalog(nullAbilities)).RenderAsync(Deck(Lines), "en", default))!;
        Assert.Equal("[]", CardOf(nullJson, "character", Unique)["uniqueReduced"]!.ToJsonString());
    }
}
