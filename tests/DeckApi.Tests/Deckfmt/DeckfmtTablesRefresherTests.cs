using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using DeckApi.Deckfmt;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeckApi.Tests.Deckfmt;

/// <summary>The tables CardApi publishes (deckfmt/manifest.json), loaded at runtime next to the embedded ones.</summary>
public class DeckfmtTablesRefresherTests
{
    private const string ManifestUrl = "https://formats.test/deckfmt/manifest.json";

    [Fact]
    public async Task Loads_a_newer_revision_and_a_new_version()
    {
        var tables = new DeckfmtTables(DeckfmtConfig.LoadEmbedded());
        var bucket = new FakeBucket()
            .Table(Embedded(2), "v2.r1.json")
            .Table(WithSet(Embedded(2), revision: 2, id: 22, code: "ZZTEST", bits: 8), "v2.r2.json")
            .Table(WithVersion(Embedded(2), 3), "v3.r1.json");

        var result = await Refresher(tables, bucket).RefreshAsync(CancellationToken.None);

        Assert.Null(result.Error);
        Assert.Equal(["v2.r2.json", "v3.r1.json"], result.Loaded);
        Assert.Empty(result.Refused);
        Assert.Equal(22, tables.Versions[2].SetByCode("ZZTEST").Id);
        Assert.Equal(2, tables.Versions[2].Revision);
        Assert.Equal(3, tables.Latest);
        Assert.DoesNotContain("v2.r1.json", bucket.Fetched); // the revision in use is not fetched again
    }

    [Fact]
    public async Task Refuses_a_revision_that_changes_a_code_already_in_use()
    {
        var tables = new DeckfmtTables(DeckfmtConfig.LoadEmbedded());
        var changed = Embedded(2);
        changed["revision"] = 2;
        changed["sets"]!.AsArray().OfType<JsonObject>().Single(s => s["code"]!.GetValue<string>() == "MUSUBI")["numberInFactionBits"] = 5;
        var bucket = new FakeBucket().Table(changed, "v2.r2.json");

        var result = await Refresher(tables, bucket).RefreshAsync(CancellationToken.None);

        Assert.Equal(["v2.r2.json: set 17 (MUSUBI) changed or removed"], result.Refused);
        Assert.Equal(1, tables.Versions[2].Revision);
        Assert.Equal(7, tables.Versions[2].SetByCode("MUSUBI").NumberInFactionBits);
    }

    [Fact]
    public async Task Refuses_a_file_that_does_not_match_its_sha256()
    {
        var tables = new DeckfmtTables(DeckfmtConfig.LoadEmbedded());
        var bucket = new FakeBucket().Table(WithSet(Embedded(2), revision: 2, id: 22, code: "ZZTEST", bits: 8), "v2.r2.json", sha256: new string('0', 64));

        var result = await Refresher(tables, bucket).RefreshAsync(CancellationToken.None);

        Assert.Equal(["v2.r2.json: sha256 does not match the manifest"], result.Refused);
        Assert.Throws<ArgumentException>(() => tables.Versions[2].SetByCode("ZZTEST"));
    }

    [Fact]
    public async Task Keeps_the_tables_in_use_when_the_manifest_cannot_be_read()
    {
        var tables = new DeckfmtTables(DeckfmtConfig.LoadEmbedded());

        var result = await Refresher(tables, new FakeBucket { ManifestStatus = HttpStatusCode.InternalServerError }).RefreshAsync(CancellationToken.None);

        Assert.NotNull(result.Error);
        Assert.Equal(2, tables.Latest);
        Assert.Equal(1, tables.Versions[2].Revision);
    }

    [Fact]
    public void A_table_without_codes_is_not_a_table()
    {
        Assert.Throws<System.Text.Json.JsonException>(() => DeckfmtConfig.Parse("""{"version": 3, "revision": 1}"""u8));
    }

    private static DeckfmtTablesRefresher Refresher(DeckfmtTables tables, FakeBucket bucket) => new(
        tables,
        new FakeHttpClientFactory(bucket),
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Deckfmt:ManifestUrl"] = ManifestUrl }).Build(),
        TimeProvider.System,
        NullLogger<DeckfmtTablesRefresher>.Instance);

    private static JsonObject Embedded(int version)
    {
        var assembly = typeof(DeckfmtConfig).Assembly;
        var name = assembly.GetManifestResourceNames().Single(n => n.EndsWith($".Deckfmt.Config.v{version}.json", StringComparison.Ordinal));
        using var stream = assembly.GetManifestResourceStream(name)!;
        return JsonNode.Parse(stream)!.AsObject();
    }

    private static JsonObject WithSet(JsonObject table, int revision, int id, string code, int bits)
    {
        table["revision"] = revision;
        table["sets"]!.AsArray().Add(new JsonObject { ["id"] = id, ["code"] = code, ["numberInFactionBits"] = bits, ["legacyRarityBits"] = false });
        return table;
    }

    private static JsonObject WithVersion(JsonObject table, int version)
    {
        table["version"] = version;
        table["revision"] = 1;
        return table;
    }

    /// <summary>The formats bucket: the manifest lists every table added.</summary>
    private sealed class FakeBucket : HttpMessageHandler
    {
        private readonly Dictionary<string, byte[]> _files = new(StringComparer.Ordinal);
        private readonly JsonArray _versions = [];

        public HttpStatusCode ManifestStatus { get; init; } = HttpStatusCode.OK;
        public List<string> Fetched { get; } = [];

        public FakeBucket Table(JsonObject table, string path, string? sha256 = null)
        {
            var bytes = Encoding.UTF8.GetBytes(table.ToJsonString());
            _files[path] = bytes;
            _versions.Add(new JsonObject
            {
                ["version"] = table["version"]!.GetValue<int>(),
                ["revision"] = table["revision"]?.GetValue<int>() ?? 1,
                ["path"] = path,
                ["sha256"] = sha256 ?? Convert.ToHexStringLower(SHA256.HashData(bytes)),
            });
            return this;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/deckfmt/manifest.json")
            {
                var manifest = new JsonObject { ["latest"] = 2, ["versions"] = _versions.DeepClone() };
                return Task.FromResult(new HttpResponseMessage(ManifestStatus) { Content = new StringContent(manifest.ToJsonString()) });
            }
            var name = path["/deckfmt/".Length..];
            Fetched.Add(name);
            return Task.FromResult(_files.TryGetValue(name, out var bytes)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private sealed class FakeHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
