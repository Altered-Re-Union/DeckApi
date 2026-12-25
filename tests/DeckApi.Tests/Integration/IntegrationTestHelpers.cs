using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using DeckApi.Auth;
using DeckApi.Data;

namespace DeckApi.Tests.Integration;

internal static class IntegrationTestHelpers
{
    public static object DeckBody(string name, IEnumerable<DeckLine> lines, string format = "standard", bool isPublic = false, object? altArtOverrides = null) => new
    {
        name,
        format,
        isPublic,
        deckCards = lines.Select(l => new { cardReference = l.Reference, quantity = l.Quantity }),
        altArtOverrides,
    };

    public static async Task<JsonObject> Json(HttpResponseMessage response) =>
        (JsonObject)(await JsonNode.ParseAsync(await response.Content.ReadAsStreamAsync()))!;

    public static async Task<JsonArray> JsonArr(HttpResponseMessage response) =>
        (JsonArray)(await JsonNode.ParseAsync(await response.Content.ReadAsStreamAsync()))!;

    public static HttpClient WithDevBearer(HttpClient client, string sub, string? pseudo = null, string scope = "openid read-decks write-deck")
    {
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", AuthSetup.CreateDevToken(DeckApiFactory.DevKey, sub, pseudo ?? sub, scope: scope));
        return client;
    }
}
