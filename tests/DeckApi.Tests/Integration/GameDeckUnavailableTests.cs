using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DeckApi.Cards;
using DeckApi.Data;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using static DeckApi.Tests.Integration.IntegrationTestHelpers;

namespace DeckApi.Tests.Integration;

public sealed class GameDeckUnavailableFactory : SearchBackedDeckApiFactory
{
    // Start SearchApi down so the card catalog stays unloaded until the test explicitly reloads it.
    protected override void ConfigureSearch(FakeUniquesSearch search) =>
        search.FailWith(StatusCodes.Status503ServiceUnavailable);
}

/// <summary>Verifies HTTP 503 contract on <c>GET /api/decks/{id}/game</c> for unloaded catalogs and SearchApi outages.</summary>
public sealed class GameDeckUnavailableTests(GameDeckUnavailableFactory factory) : IClassFixture<GameDeckUnavailableFactory>
{
    private static readonly CatalogCard CoreUnique = JsonSerializer.Deserialize<CatalogCard>("""
        {
          "reference": "ALT_CORE_B_AX_04_U_1",
          "name": { "en_US": "Card AX 4", "fr_FR": "Carte AX 4" },
          "cardType": { "reference": "CHARACTER" }, "rarity": { "reference": "UNIQUE" }, "faction": { "code": "AX" },
          "mainCost": 3, "recallCost": 2, "forestPower": 2,
          "abilities": [
            { "kind": "main", "line": 1, "output": { "idGd": 152 } }
          ]
        }
        """, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

    [Fact]
    public async Task Game_endpoint_returns_503_when_catalog_unloaded_and_when_search_api_fails_on_uniques()
    {
        var owner = factory.ClientFor("user-503");
        var anonymous = factory.CreateClient();
        var catalog = factory.Services.GetRequiredService<ICardCatalog>();
        Assert.False(catalog.IsLoaded);

        var nonUniqueDeck = await Json(await owner.PostAsJsonAsync("/api/decks", DeckBody("No Uniques", TestCards.StandardAxDeck(), format: "frontier", isPublic: true)));
        var nonUniqueId = nonUniqueDeck["id"]!.GetValue<string>();

        var coreUniqueLines = TestCards.StandardAxDeck();
        coreUniqueLines.Add(new DeckLine("ALT_CORE_B_AX_04_U_1", 1));
        var coreUniqueDeck = await Json(await owner.PostAsJsonAsync("/api/decks", DeckBody("Core Unique", coreUniqueLines, format: "frontier", isPublic: true)));
        var coreUniqueId = coreUniqueDeck["id"]!.GetValue<string>();

        // 1. Unloaded catalog -> 503 for BOTH non-Unique and Unique decks (never 500 or corrupt 200).
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await anonymous.GetAsync($"/api/decks/{nonUniqueId}/game")).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await anonymous.GetAsync($"/api/decks/{coreUniqueId}/game")).StatusCode);

        // 2. Load catalog via reload endpoint -> non-Unique and known CORE Unique decks now return 200.
        factory.Search.SetData(TestCards.Catalog(), [CoreUnique]);
        var reload = new HttpRequestMessage(HttpMethod.Post, "/api/admin/cards/reload");
        reload.Headers.Add("X-Api-Key", DeckApiFactory.MaintenanceKey);
        Assert.Equal(HttpStatusCode.OK, (await anonymous.SendAsync(reload)).StatusCode);
        Assert.True(catalog.IsLoaded);

        var okNonUnique = await anonymous.GetAsync($"/api/decks/{nonUniqueId}/game?locale=en");
        Assert.Equal(HttpStatusCode.OK, okNonUnique.StatusCode);
        var okNonUniqueJson = await Json(okNonUnique);
        // Saved before catalog load (HeroFaction was null), still emits faction via hero fallback.
        Assert.Equal("AX", okNonUniqueJson["faction"]!["reference"]!.GetValue<string>());
        Assert.Equal("Hero AX", okNonUniqueJson["alterator"]!["name"]!.GetValue<string>());

        var okCoreUnique = await anonymous.GetAsync($"/api/decks/{coreUniqueId}/game?locale=en");
        Assert.Equal(HttpStatusCode.OK, okCoreUnique.StatusCode);

        // 3. FUGUE Unique (set outside embedded UniqueFactionRanges) while SearchApi is down -> 503 with ONE SearchApi call.
        var fugueLines = TestCards.StandardAxDeck();
        fugueLines.Add(new DeckLine("ALT_FUGUE_B_AX_04_U_1", 1));
        var fugueDeck = await Json(await owner.PostAsJsonAsync("/api/decks", DeckBody("Fugue Unique", fugueLines, format: "frontier", isPublic: true)));
        var fugueId = fugueDeck["id"]!.GetValue<string>();

        factory.Search.FailWith(StatusCodes.Status503ServiceUnavailable);
        var lookupsBefore = factory.Search.ReferenceLookupCount;
        var fugueResp = await anonymous.GetAsync($"/api/decks/{fugueId}/game");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, fugueResp.StatusCode);
        Assert.Equal(lookupsBefore + 1, factory.Search.ReferenceLookupCount);

        // 4. CORE Unique missing from SearchApi during outage -> 503 with ONE SearchApi call.
        var uncachedCoreLines = TestCards.StandardAxDeck();
        uncachedCoreLines.Add(new DeckLine("ALT_CORE_B_AX_04_U_2", 1));
        var uncachedCoreDeck = await Json(await owner.PostAsJsonAsync("/api/decks", DeckBody("Uncached Core Unique", uncachedCoreLines, format: "frontier", isPublic: true)));
        var uncachedCoreId = uncachedCoreDeck["id"]!.GetValue<string>();

        var lookupsBeforeCore = factory.Search.ReferenceLookupCount;
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await anonymous.GetAsync($"/api/decks/{uncachedCoreId}/game")).StatusCode);
        Assert.Equal(lookupsBeforeCore + 1, factory.Search.ReferenceLookupCount);

        // 5. SearchApi returns 200 OK without the FUGUE Unique -> nonexistent Unique returns 200 without elements in ONE call.
        factory.Search.SetData(TestCards.Catalog(), [CoreUnique]);
        var lookupsBeforeMissingFugue = factory.Search.ReferenceLookupCount;
        var missingFugueResp = await anonymous.GetAsync($"/api/decks/{fugueId}/game");
        Assert.Equal(HttpStatusCode.OK, missingFugueResp.StatusCode);
        Assert.Equal(lookupsBeforeMissingFugue + 1, factory.Search.ReferenceLookupCount);
        var missingFugueJson = await Json(missingFugueResp);
        var fugueCard = missingFugueJson["deckCardsByType"]!["character"]!["deckUserListCard"]!.AsArray()
            .Select(l => l!["card"]!.AsObject())
            .Single(c => c["reference"]!.GetValue<string>() == "ALT_FUGUE_B_AX_04_U_1");
        Assert.Null(fugueCard["elements"]);
    }
}
