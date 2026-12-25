using DeckApi.Cards;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;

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
