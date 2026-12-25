using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DeckApi.Cards;
using DeckApi.Data;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.PostgreSql;

namespace DeckApi.Tests.Integration;

/// <summary>Fake uniques-search-api serving <c>POST /api/v2/search</c> (non-unique catalog + reference batch lookup).</summary>
public sealed class FakeUniquesSearch : IAsyncDisposable
{
    private readonly WebApplication _app;
    private volatile int _statusCode = StatusCodes.Status200OK;
    private volatile List<CatalogCard> _nonUniques = [];
    private volatile Dictionary<string, CatalogCard> _byRef = new(StringComparer.Ordinal);
    public string BaseUrl { get; private set; } = "";
    public int ReferenceLookupCount => Volatile.Read(ref _refLookups);
    private int _refLookups;

    public FakeUniquesSearch()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        _app = builder.Build();
        _app.MapPost("/api/v2/search", async (HttpRequest req) =>
        {
            var form = await req.ReadFormAsync();
            var refs = form["ref[]"].Where(r => !string.IsNullOrWhiteSpace(r)).Select(r => r!).ToList();
            if (refs.Count > 0) Interlocked.Increment(ref _refLookups);

            if (_statusCode != StatusCodes.Status200OK)
                return Results.StatusCode(_statusCode);

            if (refs.Count > 0)
            {
                var found = refs.Select(r => _byRef.GetValueOrDefault(r)).OfType<CatalogCard>().ToList();
                return Results.Json(new { iter = new { total = found.Count }, cards = found });
            }

            var cards = _nonUniques;
            return Results.Json(new { iter = new { total = cards.Count }, cards });
        });
    }

    public void SetData(IEnumerable<CatalogCard> nonUniques, IEnumerable<CatalogCard>? uniques = null)
    {
        _statusCode = StatusCodes.Status200OK;
        var nuList = nonUniques.ToList();
        _nonUniques = nuList;
        var map = new Dictionary<string, CatalogCard>(StringComparer.Ordinal);
        foreach (var c in nuList) map[c.Reference] = c;
        if (uniques is not null)
            foreach (var u in uniques) map[u.Reference] = u;
        _byRef = map;
    }

    public void FailWith(int statusCode) => _statusCode = statusCode;

    public async Task StartAsync()
    {
        await _app.StartAsync();
        BaseUrl = _app.Urls.First();
    }

    public ValueTask DisposeAsync() => _app.DisposeAsync();
}

public sealed class CardCatalogReloadFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    public const string MaintenanceKey = "integration-maintenance-key";
    public PostgreSqlContainer Postgres { get; } = new PostgreSqlBuilder("postgres:17-alpine").Build();
    public FakeUniquesSearch Search { get; } = new();

    public async Task InitializeAsync()
    {
        await Postgres.StartAsync();
        Search.SetData([MakeNonUnique("At Dusk — Draw a card.")], [MakeUnique("At Dusk — Boost 1.")]);
        await Search.StartAsync();
        _ = Services;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("ConnectionStrings:decks", Postgres.GetConnectionString());
        builder.UseSetting("Database:MigrateOnStartup", "true");
        builder.UseSetting("Keycloak:BaseUrl", "");
        builder.UseSetting("Auth:DevSigningKey", DeckApiFactory.DevKey);
        builder.UseSetting("UniquesSearch:BaseUrl", Search.BaseUrl);
        builder.UseSetting("UniquesSearch:TimeoutSeconds", "5");
        builder.UseSetting("Cards:RefreshMinutes", "60");
        builder.UseSetting("Deckfmt:ManifestUrl", "");
        builder.UseSetting("Legacy:BaseUrl", "");
        builder.UseSetting("GameApi:BaseUrl", "");
        builder.UseSetting("Formats:ManifestUrl", "");
        builder.UseSetting("Formats:ConfigUrl", "");
        builder.UseSetting("ApiKeys:Maintenance", MaintenanceKey);
        builder.UseSetting("ApiKeys:Bga", DeckApiFactory.BgaKey);
    }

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

    async Task IAsyncLifetime.DisposeAsync()
    {
        await base.DisposeAsync();
        await Search.DisposeAsync();
        await Postgres.DisposeAsync();
    }
}

/// <summary>CardApi triggers <c>POST /api/admin/cards/reload</c> after publishing a search index.</summary>
public sealed class CardCatalogReloadTests : IClassFixture<CardCatalogReloadFactory>
{
    private readonly CardCatalogReloadFactory _factory;

    public CardCatalogReloadTests(CardCatalogReloadFactory factory) => _factory = factory;

    private static HttpRequestMessage ReloadRequest()
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/admin/cards/reload");
        req.Headers.Add("X-Api-Key", CardCatalogReloadFactory.MaintenanceKey);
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
