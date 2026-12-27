using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using DeckApi.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DeckApi.Tests.Integration;

/// <summary>
/// altered-draft writes a player's random sealed deck when BGA asks for it, with the token BGA holds for that player:
/// <c>read-decks</c> only. <c>ApiKeys:AlteredDraft</c> stands in for <c>write-deck</c>, on sealed decks only.
/// </summary>
[Collection(IntegrationCollection.Name)]
public sealed class SealedServiceKeyTests(DeckApiFactory factory)
{
    private const string BgaScopes = "openid profile email read-decks read-collection";

    private static object Body(string name, string? format = "sealed") => new
    {
        name,
        format,
        deckCards = TestCards.StandardAxDeck().Select(l => new { cardReference = l.Reference, quantity = l.Quantity }),
    };

    /// <summary>The player as BGA sees them, optionally relayed by a service presenting <paramref name="key"/>.</summary>
    private HttpClient BgaPlayer(string sub, string? key = DeckApiFactory.AlteredDraftKey)
    {
        var client = factory.ClientFor(sub, scope: BgaScopes);
        if (key is not null) client.DefaultRequestHeaders.Add("X-Api-Key", key);
        return client;
    }

    private static async Task<JsonObject> Json(HttpResponseMessage response) =>
        (JsonObject)(await JsonNode.ParseAsync(await response.Content.ReadAsStreamAsync()))!;

    private static async Task<Guid> CreatedId(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return Guid.Parse((await Json(response))["id"]!.GetValue<string>());
    }

    [Fact]
    public async Task The_key_creates_then_validates_a_sealed_deck_owned_by_the_player_of_the_token()
    {
        var player = BgaPlayer("user-key-sealed");
        var id = await CreatedId(await player.PostAsJsonAsync("/api/decks", Body("Random Cup")));

        // altered-draft's order: create, link the pool, save again.
        factory.AlteredDraft.Pools[id] = TestCards.StandardAxDeck().GroupBy(l => l.Reference).ToDictionary(g => g.Key, g => g.Sum(l => l.Quantity));
        var saved = await player.PatchAsJsonAsync($"/api/decks/{id}", new { name = "Random Cup" });
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        Assert.True((await Json(saved))["legal"]!.GetValue<bool>());

        using var scope = factory.Services.CreateScope();
        var deck = await scope.ServiceProvider.GetRequiredService<DeckDbContext>().Decks.Include(d => d.User).AsNoTracking().FirstAsync(d => d.Id == id);
        Assert.Equal("user-key-sealed", deck.User!.KeycloakId);
    }

    [Theory]
    [InlineData("standard")]
    [InlineData("")]
    [InlineData(null)]
    public async Task The_key_cannot_turn_a_sealed_deck_into_another_format(string? format)
    {
        var player = BgaPlayer("user-key-reformat");
        var id = await CreatedId(await player.PostAsJsonAsync("/api/decks", Body("Mine")));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await player.PatchAsJsonAsync($"/api/decks/{id}", new { format })).StatusCode);

        using var scope = factory.Services.CreateScope();
        Assert.Equal("sealed", (await scope.ServiceProvider.GetRequiredService<DeckDbContext>().Decks.AsNoTracking().FirstAsync(d => d.Id == id)).Format);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-the-key")]
    [InlineData(DeckApiFactory.BgaKey)]
    [InlineData(DeckApiFactory.MaintenanceKey)]
    public async Task Without_the_right_key_a_read_only_token_cannot_write(string? key)
    {
        var owner = factory.ClientFor("user-key-wrong");
        var id = await CreatedId(await owner.PostAsJsonAsync("/api/decks", Body("Mine")));

        var player = BgaPlayer("user-key-wrong", key);
        Assert.Equal(HttpStatusCode.Forbidden, (await player.PostAsJsonAsync("/api/decks", Body("x"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await player.PatchAsJsonAsync($"/api/decks/{id}", new { name = "x" })).StatusCode);
    }

    [Theory]
    [InlineData("standard")]
    [InlineData("sandbox")]
    [InlineData(null)]
    public async Task The_key_does_not_write_any_other_format(string? format)
    {
        var owner = factory.ClientFor("user-key-format");
        var id = await CreatedId(await owner.PostAsJsonAsync("/api/decks", Body("Mine", format)));

        var player = BgaPlayer("user-key-format");
        Assert.Equal(HttpStatusCode.Forbidden, (await player.PostAsJsonAsync("/api/decks", Body("x", format))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await player.PatchAsJsonAsync($"/api/decks/{id}", new { name = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await player.PatchAsJsonAsync($"/api/decks/{id}", new { format = "sealed" })).StatusCode);
        Assert.Equal("Mine", (await Json(await owner.GetAsync($"/api/decks/{id}")))["name"]!.GetValue<string>());
    }

    [Fact]
    public async Task The_key_does_not_delete_nor_replace_nor_reach_someone_elses_deck()
    {
        var owner = factory.ClientFor("user-key-owner");
        var id = await CreatedId(await owner.PostAsJsonAsync("/api/decks", Body("Mine")));

        var self = BgaPlayer("user-key-owner");
        Assert.Equal(HttpStatusCode.Forbidden, (await self.DeleteAsync($"/api/decks/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await self.PutAsJsonAsync($"/api/decks/{id}", Body("x"))).StatusCode);

        var other = BgaPlayer("user-key-other");
        Assert.Equal(HttpStatusCode.Forbidden, (await other.PatchAsJsonAsync($"/api/decks/{id}", new { name = "x" })).StatusCode);
    }

    [Fact]
    public async Task The_key_alone_is_not_an_identity()
    {
        var service = factory.CreateClient();
        service.DefaultRequestHeaders.Add("X-Api-Key", DeckApiFactory.AlteredDraftKey);
        Assert.Equal(HttpStatusCode.Unauthorized, (await service.PostAsJsonAsync("/api/decks", Body("x"))).StatusCode);
    }

    [Fact]
    public async Task A_player_with_write_deck_is_not_limited_by_the_key()
    {
        var player = factory.ClientFor("user-key-full");
        player.DefaultRequestHeaders.Add("X-Api-Key", DeckApiFactory.AlteredDraftKey);
        await CreatedId(await player.PostAsJsonAsync("/api/decks", Body("Standard", "standard")));
    }

    [Fact]
    public async Task An_unset_key_leaves_the_door_closed()
    {
        using var app = factory.WithWebHostBuilder(b => b.UseSetting("ApiKeys:AlteredDraft", ""));
        var player = app.CreateClient();
        player.DefaultRequestHeaders.Authorization = factory.ClientFor("user-key-unset", scope: BgaScopes).DefaultRequestHeaders.Authorization;
        player.DefaultRequestHeaders.Add("X-Api-Key", DeckApiFactory.AlteredDraftKey);
        Assert.Equal(HttpStatusCode.Forbidden, (await player.PostAsJsonAsync("/api/decks", Body("x"))).StatusCode);
    }
}
