using System.Net.Http.Json;
using System.Text.Json.Nodes;
using DeckApi.Admin;
using DeckApi.Data;
using DeckApi.Formats;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DeckApi.Tests.Integration;

/// <summary>
/// Rules CardApi published while DeckApi was not listening (down, restarting): DeckApi loads them at startup without
/// revalidating, then its stale check revalidates the formats whose rules are not the ones their decks were checked against.
/// </summary>
[Collection(StaleRevalidationCollection.Name)]
public sealed class StaleRevalidationTests(DeckApiFactory factory)
{
    private const string DeckFormats = """
        {
          "version": 3,
          "shared": { "banned": [], "suspended": [] },
          "formats": [
            {
              "code": "standard", "label": "Standard",
              "minCards": 39, "maxCards": 59,
              "allowedSets": ["CORE", "COREKS"],
              "maxCopiesPerFamily": 3, "maxUniques": 3, "maxRares": 15, "maxExalted": 3, "uniqueSingleCopy": true,
              "banned": ["AX_05"], "suspended": []
            }
          ]
        }
        """;

    [Fact]
    public async Task Rules_loaded_without_revalidation_are_caught_by_the_stale_check()
    {
        var owner = factory.ClientFor("user-stale-revalidation");
        var lines = TestCards.StandardAxDeck();
        var created = (await (await owner.PostAsJsonAsync("/api/decks", new
        {
            name = "Standard deck", format = "standard", isPublic = false,
            deckCards = lines.Select(l => new { cardReference = l.Reference, quantity = l.Quantity }),
        })).Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.True(created["legal"]!.GetValue<bool>());

        // First startup: the embedded rules are recorded as the reference, nothing is revalidated.
        await WaitUntil(async () => await CountFingerprints() > 0);

        // A startup after CardApi published AX_05's ban: the rules are loaded, no revalidation.
        factory.FormatsBucket.PublishFile("deck-formats.json", DeckFormats);
        var load = await factory.Services.GetRequiredService<FormatConfigRefresher>().RefreshAsync(force: true, revalidate: false, CancellationToken.None);
        Assert.Contains("standard", load.Changed);
        Assert.True((await Deck(owner, created))["legal"]!.GetValue<bool>());

        // What the queue runs once the startup is over.
        var stale = await factory.Services.GetRequiredService<RevalidationQueue>().EnqueueStaleAsync(CancellationToken.None);
        Assert.Contains("standard", stale);

        JsonObject deck = null!;
        await WaitUntil(async () => !(deck = await Deck(owner, created))["legal"]!.GetValue<bool>());
        Assert.Contains(deck["errors"]!.AsArray(), e => e!["code"]!.GetValue<string>() == "card.banned");

        // Once revalidated, the new rules are the reference: nothing is stale any more.
        var queue = factory.Services.GetRequiredService<RevalidationQueue>();
        await WaitUntil(() => Task.FromResult(!queue.IsPending("standard")));
        Assert.DoesNotContain("standard", await queue.EnqueueStaleAsync(CancellationToken.None));
    }

    private async Task<int> CountFingerprints()
    {
        using var scope = factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<DeckDbContext>().FormatRevalidations.CountAsync();
    }

    private static async Task<JsonObject> Deck(HttpClient owner, JsonObject created) =>
        (await (await owner.GetAsync($"/api/decks/{created["id"]}")).Content.ReadFromJsonAsync<JsonObject>())!;

    private static async Task WaitUntil(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Condition not met within 30 s.");
            await Task.Delay(100);
        }
    }
}
