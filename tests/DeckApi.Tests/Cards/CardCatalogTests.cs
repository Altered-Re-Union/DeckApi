using System.Net;
using System.Text;
using DeckApi.Cards;
using DeckApi.Data;
using DeckApi.Decks;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace DeckApi.Tests.Cards;

public sealed class CardCatalogTests
{
    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return respond(request, cancellationToken);
        }
    }

    private static CardCatalog CreateCatalog(StubHandler handler)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ =>
        {
            var http = new HttpClient(handler, disposeHandler: false) { BaseAddress = new Uri("http://search.test") };
            return new UniquesSearchClient(http, NullLogger<UniquesSearchClient>.Instance);
        });
        var provider = services.BuildServiceProvider();
        var catalog = new CardCatalog(
            UniqueFactionRanges.LoadEmbedded(),
            provider.GetRequiredService<IServiceScopeFactory>(),
            new MemoryCache(new MemoryCacheOptions()),
            NullLogger<CardCatalog>.Instance);
        catalog.Replace(TestCards.Catalog(), DateTimeOffset.UtcNow);
        return catalog;
    }

    [Fact]
    public async Task LookupCardsAsync_propagates_caller_cancellation()
    {
        var handler = new StubHandler(async (_, ct) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var catalog = CreateCatalog(handler);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => catalog.LookupCardsAsync(["ALT_CORE_B_AX_04_U_1"], cts.Token));
    }

    [Fact]
    public async Task LookupCardsAsync_reports_upstream_failure_on_timeout_and_http_error()
    {
        var timeoutHandler = new StubHandler((_, _) => throw new TaskCanceledException("Simulated HttpClient timeout"));
        var timeoutResult = await CreateCatalog(timeoutHandler).LookupCardsAsync(["ALT_CORE_B_AX_04_U_1"], CancellationToken.None);
        Assert.True(timeoutResult.UpstreamFailed);
        Assert.Empty(timeoutResult.Cards);

        var errorHandler = new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        var errorResult = await CreateCatalog(errorHandler).LookupCardsAsync(["ALT_CORE_B_AX_04_U_1"], CancellationToken.None);
        Assert.True(errorResult.UpstreamFailed);
        Assert.Empty(errorResult.Cards);

        var okHandler = new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"iter":{"total":0},"cards":[]}""", Encoding.UTF8, "application/json"),
        }));
        var okResult = await CreateCatalog(okHandler).LookupCardsAsync(["ALT_CORE_B_AX_04_U_9999999"], CancellationToken.None);
        Assert.False(okResult.UpstreamFailed);
        Assert.Empty(okResult.Cards);
    }

    [Fact]
    public async Task GameDeckPresenter_with_real_catalog_returns_null_on_fugue_unique_outage_in_a_single_search_call()
    {
        var handler = new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        var catalog = CreateCatalog(handler);
        var deck = new Deck { Id = Guid.NewGuid(), Name = "Fugue", Format = "frontier", Compressed = "" };
        DeckContent.Apply(deck, [new(TestCards.AxHero, 1), new("ALT_FUGUE_B_AX_04_U_1", 1)], null);

        var rendered = await new GameDeckPresenter(catalog).RenderAsync(deck, "en", CancellationToken.None);

        Assert.Null(rendered);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task ResolveAsync_resolves_non_booster_unique_outside_faction_ranges_via_booster_reference()
    {
        string? capturedForm = null;
        var handler = new StubHandler(async (req, ct) =>
        {
            capturedForm = await req.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    {
                      "iter": { "total": 1 },
                      "cards": [{
                        "reference": "ALT_FUGUE_B_AX_04_U_1",
                        "name": { "en_US": "Fugue Unique" },
                        "faction": { "code": "YZ" },
                        "cardType": { "reference": "CHARACTER" },
                        "rarity": { "reference": "UNIQUE" }
                      }]
                    }
                    """, Encoding.UTF8, "application/json"),
            };
        });
        var catalog = CreateCatalog(handler);

        var resolved = await catalog.ResolveAsync(["ALT_FUGUE_A_AX_04_U_1"], CancellationToken.None);

        Assert.Equal(1, handler.Calls);
        Assert.Contains("ALT_FUGUE_B_AX_04_U_1", capturedForm);
        var entry = resolved["ALT_FUGUE_A_AX_04_U_1"];
        Assert.True(entry.Known);
        Assert.Equal("YZ", entry.Faction);
        Assert.Equal("Fugue Unique", entry.EnglishName);
    }
}
