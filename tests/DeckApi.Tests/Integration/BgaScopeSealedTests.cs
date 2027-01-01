using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using DeckApi.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DeckApi.Tests.Integration;

/// <summary>
/// altered-draft writes a player's random sealed deck with the token BGA holds for that player: no <c>write-deck</c>,
/// but <c>board-game-arena-specific</c>, which opens sealed decks only.
/// </summary>
[Collection(IntegrationCollection.Name)]
public sealed class BgaScopeSealedTests(DeckApiFactory factory)
{
    private const string ReadOnlyScopes = "openid profile email read-decks read-collection";
    private const string BgaScopes = ReadOnlyScopes + " board-game-arena-specific";

    private static object Body(string name, string? format = "sealed") => new
    {
        name,
        format,
        deckCards = TestCards.StandardAxDeck().Select(l => new { cardReference = l.Reference, quantity = l.Quantity }),
    };

    private static async Task<JsonObject> Json(HttpResponseMessage response) =>
        (JsonObject)(await JsonNode.ParseAsync(await response.Content.ReadAsStreamAsync()))!;

    private static async Task<Guid> CreatedId(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return Guid.Parse((await Json(response))["id"]!.GetValue<string>());
    }

    [Fact]
    public async Task Bga_creates_then_validates_a_sealed_deck_owned_by_the_player()
    {
        var bga = factory.ClientFor("user-bga-sealed", scope: BgaScopes);
        var id = await CreatedId(await bga.PostAsJsonAsync("/api/decks", Body("Random Cup")));

        // altered-draft's order: create, link the pool, save again.
        factory.AlteredDraft.Pools[id] = TestCards.StandardAxDeck().GroupBy(l => l.Reference).ToDictionary(g => g.Key, g => g.Sum(l => l.Quantity));
        var saved = await bga.PatchAsJsonAsync($"/api/decks/{id}", new { name = "Random Cup" });
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        Assert.True((await Json(saved))["legal"]!.GetValue<bool>());

        using var scope = factory.Services.CreateScope();
        var deck = await scope.ServiceProvider.GetRequiredService<DeckDbContext>().Decks.Include(d => d.User).AsNoTracking().FirstAsync(d => d.Id == id);
        Assert.Equal("user-bga-sealed", deck.User!.KeycloakId);
    }

    [Theory]
    [InlineData("standard")]
    [InlineData("")]
    [InlineData(null)]
    public async Task Bga_cannot_turn_a_sealed_deck_into_another_format(string? format)
    {
        var bga = factory.ClientFor("user-bga-reformat", scope: BgaScopes);
        var id = await CreatedId(await bga.PostAsJsonAsync("/api/decks", Body("Mine")));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await bga.PatchAsJsonAsync($"/api/decks/{id}", new { format })).StatusCode);
    }

    [Theory]
    [InlineData("standard")]
    [InlineData("sandbox")]
    [InlineData(null)]
    public async Task Bga_does_not_write_any_other_format(string? format)
    {
        var owner = factory.ClientFor("user-bga-format");
        var id = await CreatedId(await owner.PostAsJsonAsync("/api/decks", Body("Mine", format)));

        var bga = factory.ClientFor("user-bga-format", scope: BgaScopes);
        Assert.Equal(HttpStatusCode.Forbidden, (await bga.PostAsJsonAsync("/api/decks", Body("x", format))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await bga.PatchAsJsonAsync($"/api/decks/{id}", new { name = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await bga.PatchAsJsonAsync($"/api/decks/{id}", new { format = "sealed" })).StatusCode);
        Assert.Equal("Mine", (await Json(await owner.GetAsync($"/api/decks/{id}")))["name"]!.GetValue<string>());
    }

    [Fact]
    public async Task Bga_does_not_delete_nor_replace_nor_reach_someone_elses_deck()
    {
        var owner = factory.ClientFor("user-bga-owner");
        var id = await CreatedId(await owner.PostAsJsonAsync("/api/decks", Body("Mine")));

        var self = factory.ClientFor("user-bga-owner", scope: BgaScopes);
        Assert.Equal(HttpStatusCode.Forbidden, (await self.DeleteAsync($"/api/decks/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await self.PutAsJsonAsync($"/api/decks/{id}", Body("x"))).StatusCode);

        var other = factory.ClientFor("user-bga-other", scope: BgaScopes);
        Assert.Equal(HttpStatusCode.Forbidden, (await other.PatchAsJsonAsync($"/api/decks/{id}", new { name = "x" })).StatusCode);
    }

    [Fact]
    public async Task A_read_only_token_without_the_bga_scope_still_cannot_write()
    {
        var owner = factory.ClientFor("user-bga-none");
        var id = await CreatedId(await owner.PostAsJsonAsync("/api/decks", Body("Mine")));

        var reader = factory.ClientFor("user-bga-none", scope: ReadOnlyScopes);
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.PostAsJsonAsync("/api/decks", Body("x"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.PatchAsJsonAsync($"/api/decks/{id}", new { name = "x" })).StatusCode);
    }
}
