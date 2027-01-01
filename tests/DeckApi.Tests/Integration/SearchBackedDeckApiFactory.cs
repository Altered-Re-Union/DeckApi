using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Testcontainers.PostgreSql;

namespace DeckApi.Tests.Integration;

/// <summary>Real Postgres + <see cref="FakeUniquesSearch"/> base factory for tests driving live search / catalog loading.</summary>
public abstract class SearchBackedDeckApiFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    public PostgreSqlContainer Postgres { get; } = new PostgreSqlBuilder("postgres:17-alpine").Build();
    public FakeUniquesSearch Search { get; } = new();

    protected abstract void ConfigureSearch(FakeUniquesSearch search);

    public async Task InitializeAsync()
    {
        await Postgres.StartAsync();
        ConfigureSearch(Search);
        await Search.StartAsync();
        _ = Services;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("ConnectionStrings:decks", Postgres.GetConnectionString());
        builder.UseSetting("Database:MigrateOnStartup", "true");
        builder.UseSetting("Keycloak:BaseUrl", "");
        builder.UseSetting("Auth:DevSigningKey", DeckApiFactory.DevKey);
        builder.UseSetting("UniquesSearch:BaseUrl", Search.BaseUrl);
        builder.UseSetting("UniquesSearch:TimeoutSeconds", "5");
        builder.UseSetting("Cards:RefreshMinutes", "60");
        builder.UseSetting("Deckfmt:ManifestUrl", "");
        builder.UseSetting("Legacy:BaseUrl", "");
        builder.UseSetting("GameApi:BaseUrl", "");
        builder.UseSetting("Formats:ManifestUrl", "");
        builder.UseSetting("Formats:ConfigUrl", "");
        builder.UseSetting("ApiKeys:Maintenance", DeckApiFactory.MaintenanceKey);
        builder.UseSetting("ApiKeys:Bga", DeckApiFactory.BgaKey);
        builder.UseSetting("ApiKeys:Lobby", DeckApiFactory.LobbyKey);
    }

    public HttpClient ClientFor(string sub, string? pseudo = null, string scope = "openid read-decks write-deck") =>
        IntegrationTestHelpers.WithDevBearer(CreateClient(), sub, pseudo, scope);

    async Task IAsyncLifetime.DisposeAsync()
    {
        await base.DisposeAsync();
        await Search.DisposeAsync();
        await Postgres.DisposeAsync();
    }
}
