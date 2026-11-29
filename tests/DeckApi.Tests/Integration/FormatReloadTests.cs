using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace DeckApi.Tests.Integration;

/// <summary>CardApi publishes the format rules (deck-formats.json): DeckApi reloads them and revalidates what changed.</summary>
[Collection(FormatReloadCollection.Name)]
public sealed class FormatReloadTests(DeckApiFactory factory)
{
    private static string DeckFormats(int version, string standardBanned, string extraFormat = "") => $$"""
        {
          "version": {{version}},
          "publishedAt": "2026-11-29T12:00:00+00:00",
          "publishedBy": "carol",
          "shared": { "banned": [], "suspended": [] },
          "formats": [
            {
              "code": "standard", "label": "Standard",
              "minCards": 39, "maxCards": 59,
              "allowedSets": ["CORE", "COREKS"],
              "maxCopiesPerFamily": 3, "maxUniques": 3, "maxRares": 15, "maxExalted": 3, "uniqueSingleCopy": true,
              "banned": [{{standardBanned}}], "suspended": []
            }{{extraFormat}}
          ]
        }
        """;

    private HttpRequestMessage Reload()
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/admin/formats/reload");
        request.Headers.Add("X-Api-Key", DeckApiFactory.MaintenanceKey);
        return request;
    }

    [Fact]
    public async Task Published_rules_are_reloaded_and_the_changed_formats_revalidated()
    {
        var owner = factory.ClientFor("user-format-reload");
        var lines = TestCards.StandardAxDeck();
        var created = (await (await owner.PostAsJsonAsync("/api/decks", new
        {
            name = "Standard deck", format = "standard", isPublic = false,
            deckCards = lines.Select(l => new { cardReference = l.Reference, quantity = l.Quantity }),
        })).Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.True(created["legal"]!.GetValue<bool>());

        var anonymous = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsync("/api/admin/formats/reload", null)).StatusCode);

        factory.FormatsBucket.PublishFile("deck-formats.json", DeckFormats(7, "\"AX_05\""));
        var response = await anonymous.SendAsync(Reload());
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var reload = (await response.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.Equal(7, reload["version"]!.GetValue<int>());
        Assert.Contains("standard", reload["changed"]!.AsArray().Select(c => c!.GetValue<string>()));

        // The deck holds AX_05: the background revalidation makes it illegal.
        JsonObject deck;
        var deadline = DateTime.UtcNow.AddSeconds(30);
        do
        {
            await Task.Delay(100);
            deck = (await (await owner.GetAsync($"/api/decks/{created["id"]}")).Content.ReadFromJsonAsync<JsonObject>())!;
        } while (deck["legal"]!.GetValue<bool>() && DateTime.UtcNow < deadline);
        Assert.False(deck["legal"]!.GetValue<bool>());
        Assert.Contains(deck["errors"]!.AsArray(), e => e!["code"]!.GetValue<string>() == "card.banned");

        var formats = (await (await anonymous.GetAsync("/api/formats")).Content.ReadFromJsonAsync<JsonArray>())!;
        var standard = formats.Single(f => f!["code"]!.GetValue<string>() == "standard")!;
        Assert.Contains("AX_05", standard["bannedCards"]!.AsArray().Select(c => c!.GetValue<string>()));

        // Same rules again: nothing to revalidate.
        reload = (await (await anonymous.SendAsync(Reload())).Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.Empty(reload["changed"]!.AsArray());

        // A file whose pool is missing is refused: the current rules stay.
        factory.FormatsBucket.PublishFile("deck-formats.json", DeckFormats(8, "", """
            ,
            { "code": "frontier", "label": "Frontier", "minCards": 39, "maxCards": 59,
              "seasons": [{ "code": "S9", "label": "Saison 9", "uniqueAllowlist": "missing.json" }] }
            """));
        Assert.Equal(HttpStatusCode.BadGateway, (await anonymous.SendAsync(Reload())).StatusCode);
        formats = (await (await anonymous.GetAsync("/api/formats")).Content.ReadFromJsonAsync<JsonArray>())!;
        standard = formats.Single(f => f!["code"]!.GetValue<string>() == "standard")!;
        Assert.Contains("AX_05", standard["bannedCards"]!.AsArray().Select(c => c!.GetValue<string>()));
    }
}
