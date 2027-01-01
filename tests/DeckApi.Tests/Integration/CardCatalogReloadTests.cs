using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using DeckApi.Cards;
using DeckApi.Data;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DeckApi.Tests.Integration;

public sealed class CardCatalogReloadFactory : SearchBackedDeckApiFactory
{
    protected override void ConfigureSearch(FakeUniquesSearch search) =>
        search.SetData([MakeNonUnique("At Dusk — Draw a card.")], [MakeUnique("At Dusk — Boost 1.")]);

    public static CatalogCard MakeNonUnique(string mainEffectEn) => new()
    {
        Reference = "ALT_CORE_B_AX_04_C",
        Name = new() { ["en_US"] = "Kelon Elemental" },
        Faction = new("AX", "Axiom"),
        CardType = new("CHARACTER", new() { ["en_US"] = "Character" }),
        Rarity = new("COMMON", "Common"),
        MainEffect = new() { ["en_US"] = mainEffectEn },
    };

    public static CatalogCard MakeUnique(string mainEffectEn) => new()
    {
        Reference = "ALT_CORE_B_AX_04_U_100",
        Name = new() { ["en_US"] = "Kelon Elemental" },
        Faction = new("AX", "Axiom"),
        CardType = new("CHARACTER", new() { ["en_US"] = "Character" }),
        Rarity = new("UNIQUE", "Unique"),
        MainEffect = new() { ["en_US"] = mainEffectEn },
    };
}

/// <summary>CardApi triggers <c>POST /api/admin/cards/reload</c> after publishing a search index.</summary>
public sealed class CardCatalogReloadTests : IClassFixture<CardCatalogReloadFactory>
{
    private readonly CardCatalogReloadFactory _factory;

    public CardCatalogReloadTests(CardCatalogReloadFactory factory) => _factory = factory;

    private static HttpRequestMessage ReloadRequest()
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/admin/cards/reload");
        req.Headers.Add("X-Api-Key", DeckApiFactory.MaintenanceKey);
        return req;
    }

    [Fact]
    public async Task Reload_endpoint_requires_key_refreshes_snapshot_invalidates_unique_cache_and_keeps_old_catalog_on_error()
    {
        var client = _factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsync("/api/admin/cards/reload", null)).StatusCode);

        var catalog = _factory.Services.GetRequiredService<ICardCatalog>();
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!catalog.IsLoaded && DateTime.UtcNow < deadline)
            await Task.Delay(50);
        Assert.True(catalog.IsLoaded);
        Assert.Equal("At Dusk — Draw a card.", catalog.GetPrint("ALT_CORE_B_AX_04_C")?.MainEffect["en_US"]);

        // Prime cached Unique card.
        var initialUnique = await catalog.GetCardsAsync(["ALT_CORE_B_AX_04_U_100"], CancellationToken.None);
        Assert.Equal("At Dusk — Boost 1.", initialUnique["ALT_CORE_B_AX_04_U_100"].MainEffect["en_US"]);
        var lookupsBefore = _factory.Search.ReferenceLookupCount;

        // Publish updated effect text upstream, then reload DeckApi.
        _factory.Search.SetData(
            [CardCatalogReloadFactory.MakeNonUnique("At Duuusk — Draw a card.")],
            [CardCatalogReloadFactory.MakeUnique("At Duuusk — Boost 1.")]);

        var okResp = await client.SendAsync(ReloadRequest());
        Assert.Equal(HttpStatusCode.OK, okResp.StatusCode);
        var okBody = (await okResp.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.True(okBody["loaded"]!.GetValue<bool>());
        Assert.Equal(1, okBody["count"]!.GetValue<int>());
        Assert.NotNull(okBody["loadedAt"]);

        // In-memory catalog and DB snapshot are both updated.
        Assert.Equal("At Duuusk — Draw a card.", catalog.GetPrint("ALT_CORE_B_AX_04_C")?.MainEffect["en_US"]);
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DeckDbContext>();
            var snap = await db.CardCatalogSnapshots.AsNoTracking().SingleAsync();
            Assert.Contains("At Duuusk", snap.Payload);
            Assert.DoesNotContain("At Dusk", snap.Payload);
        }

        // Cached Unique entry was invalidated by generation bump and re-fetched with fresh text.
        var refreshedUnique = await catalog.GetCardsAsync(["ALT_CORE_B_AX_04_U_100"], CancellationToken.None);
        Assert.Equal("At Duuusk — Boost 1.", refreshedUnique["ALT_CORE_B_AX_04_U_100"].MainEffect["en_US"]);
        Assert.True(_factory.Search.ReferenceLookupCount > lookupsBefore);

        // Empty catalog and upstream 500 both return 502 and preserve the previous catalog.
        _factory.Search.SetData([]);
        Assert.Equal(HttpStatusCode.BadGateway, (await client.SendAsync(ReloadRequest())).StatusCode);
        Assert.Equal("At Duuusk — Draw a card.", catalog.GetPrint("ALT_CORE_B_AX_04_C")?.MainEffect["en_US"]);

        _factory.Search.FailWith(StatusCodes.Status500InternalServerError);
        Assert.Equal(HttpStatusCode.BadGateway, (await client.SendAsync(ReloadRequest())).StatusCode);
        Assert.Equal("At Duuusk — Draw a card.", catalog.GetPrint("ALT_CORE_B_AX_04_C")?.MainEffect["en_US"]);
    }
}
