using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace DeckApi.Tests.Integration;

/// <summary>
/// In-memory stand-in for altered-draft's <c>/api/tournament-pool-by-deck</c>: the pool linked to a deck id, 404 for an
/// unlinked one (what every deck got before this fake existed), or <see cref="DownStatus"/> to simulate an outage.
/// </summary>
public sealed class FakeAlteredDraft : IAsyncDisposable
{
    private readonly WebApplication _app;
    public ConcurrentDictionary<Guid, Dictionary<string, int>> Pools { get; } = new();
    public int? DownStatus { get; set; }
    public string BaseUrl { get; private set; } = "";

    public FakeAlteredDraft()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        _app = builder.Build();
        _app.MapGet("/api/tournament-pool-by-deck", (Guid deckId) =>
        {
            if (DownStatus is { } status) return Results.StatusCode(status);
            return Pools.TryGetValue(deckId, out var cards)
                ? Results.Json(new JsonObject { ["cards"] = JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(cards)) })
                : Results.NotFound();
        });
    }

    public async Task StartAsync()
    {
        await _app.StartAsync();
        BaseUrl = _app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
    }

    public async ValueTask DisposeAsync() => await _app.DisposeAsync();
}
