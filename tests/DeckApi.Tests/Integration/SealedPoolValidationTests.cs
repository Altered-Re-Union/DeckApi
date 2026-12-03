using System.Net.Http.Json;
using System.Text.Json.Nodes;
using DeckApi.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;

namespace DeckApi.Tests.Integration;

/// <summary>
/// Sealed legality depends on a live altered-draft call (the player's pool). An outage of that call must never leave
/// a deck stored as illegal for good: BGA refuses illegal sealed decks ("Your decks got lost in the Confluence").
/// </summary>
[Collection(IntegrationCollection.Name)]
public sealed class SealedPoolValidationTests(DeckApiFactory factory)
{
    private static object SealedBody(string name) => new
    {
        name,
        format = "sealed",
        deckCards = TestCards.StandardAxDeck().Select(l => new { cardReference = l.Reference, quantity = l.Quantity }),
    };

    /// <summary>A pool holding exactly the deck's cards.</summary>
    private static Dictionary<string, int> FullPool() =>
        TestCards.StandardAxDeck().GroupBy(l => l.Reference).ToDictionary(g => g.Key, g => g.Sum(l => l.Quantity));

    private static async Task<JsonObject> Json(HttpResponseMessage response) =>
        (JsonObject)(await JsonNode.ParseAsync(await response.Content.ReadAsStreamAsync()))!;

    private async Task<Deck> Stored(Guid id)
    {
        using var scope = factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<DeckDbContext>().Decks.AsNoTracking().FirstAsync(d => d.Id == id);
    }

    /// <summary>The pool lookup caches a failure for 30 s: tests "wait" for it to expire.</summary>
    private void ExpirePoolCache() => ((MemoryCache)factory.Services.GetRequiredService<IMemoryCache>()).Clear();

    [Fact]
    public async Task A_linked_pool_makes_the_deck_legal()
    {
        var client = factory.ClientFor("user-sealed-linked");
        var created = await Json(await client.PostAsJsonAsync("/api/decks", SealedBody("Linked")));
        var id = Guid.Parse(created["id"]!.GetValue<string>());

        // altered-draft's order: create, link, save again.
        factory.AlteredDraft.Pools[id] = FullPool();
        var saved = await Json(await client.PatchAsJsonAsync($"/api/decks/{id}", new { name = "Linked" }));
        Assert.True(saved["legal"]!.GetValue<bool>());
    }

    [Fact]
    public async Task An_altered_draft_outage_keeps_the_deck_pending_and_the_next_read_validates_it()
    {
        var client = factory.ClientFor("user-sealed-outage");
        var created = await Json(await client.PostAsJsonAsync("/api/decks", SealedBody("Outage")));
        var id = Guid.Parse(created["id"]!.GetValue<string>());
        factory.AlteredDraft.Pools[id] = FullPool();

        factory.AlteredDraft.DownStatus = 503;
        try
        {
            var saved = await Json(await client.PatchAsJsonAsync($"/api/decks/{id}", new { name = "Outage" }));
            Assert.False(saved["legal"]!.GetValue<bool>()); // cards changed and could not be checked: fails closed...
        }
        finally
        {
            factory.AlteredDraft.DownStatus = null;
        }
        var stored = await Stored(id);
        Assert.Null(stored.ValidatedAt); // ...but pending, not a verdict
        Assert.Contains(stored.ValidationErrors!, e => e.Code == "sealed.pool.unavailable");

        // BGA loads the deck with the player's bearer once altered-draft answers again.
        ExpirePoolCache();
        var deck = await Json(await client.GetAsync($"/api/decks/{id}"));
        Assert.True(deck["legal"]!.GetValue<bool>());
        Assert.NotNull((await Stored(id)).ValidatedAt);
    }

    [Fact]
    public async Task A_sealed_deck_stored_illegal_by_an_old_outage_is_revalidated_when_its_owner_reads_it()
    {
        var client = factory.ClientFor("user-sealed-poisoned");
        var created = await Json(await client.PostAsJsonAsync("/api/decks", SealedBody("Poisoned")));
        var id = Guid.Parse(created["id"]!.GetValue<string>());
        factory.AlteredDraft.Pools[id] = FullPool();

        // As stored before this fix: illegal, with a verdict date, because the pool could not be read.
        using (var scope = factory.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<DeckDbContext>().Decks.Where(d => d.Id == id)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.Legal, false).SetProperty(d => d.ValidatedAt, DateTimeOffset.UtcNow));
        }

        // altered-bga-api's read: the player's bearer plus the service key.
        var bga = new HttpRequestMessage(HttpMethod.Get, $"/api/decks/{id}");
        bga.Headers.Authorization = client.DefaultRequestHeaders.Authorization;
        bga.Headers.Add("X-Api-Key", DeckApiFactory.BgaKey);
        var deck = await Json(await client.SendAsync(bga));
        Assert.True(deck["legal"]!.GetValue<bool>());
    }

    [Fact]
    public async Task A_deck_with_a_card_outside_its_pool_stays_illegal()
    {
        var client = factory.ClientFor("user-sealed-outside");
        var created = await Json(await client.PostAsJsonAsync("/api/decks", SealedBody("Outside")));
        var id = Guid.Parse(created["id"]!.GetValue<string>());
        var pool = FullPool();
        pool.Remove(pool.Keys.First());
        factory.AlteredDraft.Pools[id] = pool;

        await client.PatchAsJsonAsync($"/api/decks/{id}", new { name = "Outside" });
        var deck = await Json(await client.GetAsync($"/api/decks/{id}"));
        Assert.False(deck["legal"]!.GetValue<bool>());
        var stored = await Stored(id);
        Assert.NotNull(stored.ValidatedAt);
        Assert.Contains(stored.ValidationErrors!, e => e.Code == "sealed.pool.missing");
    }
}
