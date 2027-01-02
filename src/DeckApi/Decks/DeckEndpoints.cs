using System.Text.Json.Nodes;
using DeckApi.Auth;
using DeckApi.Cards;
using DeckApi.Data;
using DeckApi.Formats;
using DeckApi.Legacy;
using DeckApi.Validation;
using Microsoft.EntityFrameworkCore;

namespace DeckApi.Decks;

/// <summary>
/// <c>/api/decks*</c>, same contract as the old API (paths, status codes, JSON shapes) with additive
/// query parameters and fields only.
/// </summary>
public static class DeckEndpoints
{
    public static void MapDeckEndpoints(this IEndpointRouteBuilder app)
    {
        var decks = app.MapGroup("/api/decks");

        decks.MapGet("", ListMine).RequireAuthorization(AuthPolicies.ReadDecks);
        decks.MapPost("", Create).RequireAuthorization(AuthPolicies.WriteDecksOrSealed);
        decks.MapGet("/{id:guid}", Get); // public decks stay anonymous; private ones need read-decks (checked inside)
        decks.MapGet("/{id:guid}/game", GetForGame); // same access as above
        decks.MapPatch("/{id:guid}", Update).RequireAuthorization(AuthPolicies.WriteDecksOrSealed);
        decks.MapPut("/{id:guid}", Update).RequireAuthorization(AuthPolicies.WriteDecks);
        decks.MapDelete("/{id:guid}", Delete).RequireAuthorization(AuthPolicies.WriteDecks);
        decks.MapPost("/{id:guid}/upvote", ToggleUpvote).RequireAuthorization(AuthPolicies.User);
    }

    internal static CallerIdentity Caller(HttpContext http, User user) => new(user.KeycloakId, http.BearerToken());

    /// <summary>
    /// GET /api/decks — the caller's decks as a plain array, most recently updated first (never-updated first,
    /// like Postgres' DESC NULLS FIRST in the old API). Pulls changes from the old API first.
    /// Filters: <c>faction</c>, <c>hero</c> (old API); added: <c>format</c> (repeatable or comma-separated,
    /// aliases accepted), <c>legal</c>, <c>isDraft</c>, <c>cardReference</c>, <c>family</c>.
    /// </summary>
    private static async Task<IResult> ListMine(
        HttpContext http, DeckDbContext db, LegacySyncService sync, DeckService service, DeckPresenter presenter, IFormatCatalog formats, ICardCatalog catalog, CancellationToken ct)
    {
        var user = http.CurrentUser()!;
        if (http.BearerToken() is { } token)
        {
            await sync.SyncUserAsync(user, token, Caller(http, user), ct);
            await service.RevalidatePendingAsync(user, Caller(http, user), ct);
        }

        var q = http.Request.Query;
        // Tournament copies are independent of the player's own decks: never listed here (nor in BGA).
        var query = db.Decks.AsNoTracking().Where(d => d.UserId == user.Id && d.Source == DeckSource.User);

        if (Single(q["faction"]) is { } faction) query = query.Where(d => d.HeroFaction == faction);
        if (Single(q["hero"]) is { } hero && HeroFamily(hero) is { } heroFamily)
            query = query.Where(d => d.HeroReference != null && d.CardFamilies.Contains(heroFamily));
        var formatCodes = q["format"].SelectMany(v => (v ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Select(f => formats.Find(f)?.Code ?? f).Distinct().ToList();
        if (formatCodes.Count > 0) query = query.Where(d => d.Format != null && formatCodes.Contains(d.Format));
        if (bool.TryParse(Single(q["legal"]), out var legal)) query = query.Where(d => d.Legal == legal);
        if (bool.TryParse(Single(q["isDraft"]), out var isDraft)) query = query.Where(d => d.IsDraft == isDraft);
        if (Single(q["cardReference"]) is { } rawRef) 
        {
            // Stored lists are canonical: any print of the card (alt art, promo, reprint) finds the decks.
            var cardRef = catalog.CanonicalReference(rawRef) ?? rawRef;
            query = query.Where(d => d.CardReferences.Contains(cardRef));
        }
        if (Single(q["family"]) is { } family) query = query.Where(d => d.CardFamilies.Contains(family.ToUpperInvariant()));

        var list = await query
            .OrderByDescending(d => d.UpdatedAt == null)
            .ThenByDescending(d => d.UpdatedAt)
            .ToListAsync(ct);

        var locale = Single(q["locale"]);
        return Results.Json(new JsonArray(list.Select(d => (JsonNode)presenter.Render(d, locale)).ToArray()));
    }

    /// <summary>
    /// GET /api/decks/{id} — public deck to anyone (counts a view), private deck to its owner only. Also accepts an old-API id.
    /// An id unknown here, read with a bearer, may be a deck the caller just wrote on the old API (altered-draft still writes
    /// sealed decks there, BGA then loads them by id from here): the caller's decks are pulled once before answering 404.
    /// </summary>
    private static async Task<IResult> Get(Guid id, HttpContext http, DeckDbContext db, DeckService service, LegacySyncService sync, DeckPresenter presenter, IConfiguration config, CancellationToken ct)
    {
        var (deck, isService, refused) = await ReadAsync(id, http, db, service, sync, config, "ApiKeys:Bga", includeDetails: true, ct);
        if (deck is null) return refused!;

        // No view counted for a service or when the caller explicitly opts out (e.g. SSR OG fetches via ?trackView=false).
        var skipViewCount = Single(http.Request.Query["trackView"]) is { } tv
            && (tv.Equals("false", StringComparison.OrdinalIgnoreCase) || tv == "0");
        if (deck.IsPublic && !isService && !skipViewCount)
        {
            await db.Decks.Where(d => d.Id == deck.Id).ExecuteUpdateAsync(s => s.SetProperty(d => d.ViewCount, d => d.ViewCount + 1), ct);
            deck.ViewCount++;
        }

        var json = await presenter.RenderDetailAsync(deck, Single(http.Request.Query["locale"]), includeOwner: deck.IsPublic, ct);
        return Results.Json(json);
    }

    /// <summary>
    /// GET /api/decks/{id}/game — the deck as Altered Arena's game engines read it (<see cref="GameDeckPresenter"/>), to whoever
    /// may read the deck: public decks anonymously, private decks only to their owner with <c>read-decks</c> scope (never via a
    /// shared lobby service key, preventing confused-deputy exfiltration). Playing a deck is not viewing its page: no view counted.
    /// 503 when the card catalog is not loaded or the contents of its Uniques cannot be read: a deck without them cannot be played,
    /// and the app would keep it.
    /// </summary>
    private static async Task<IResult> GetForGame(Guid id, HttpContext http, DeckDbContext db, DeckService service, LegacySyncService sync, GameDeckPresenter presenter, IConfiguration config, CancellationToken ct)
    {
        var (deck, _, refused) = await ReadAsync(id, http, db, service, sync, config, serviceKeyConfigName: null, includeDetails: false, ct);
        if (deck is null) return refused!;
        return await presenter.RenderAsync(deck, Single(http.Request.Query["locale"]), ct) is { } json
            ? Results.Json(json)
            : Problems.Unavailable("The card data of this deck cannot be read right now.");
    }

    /// <summary>A deck the caller may read (public, their own, or any for a service with its key when allowed), or why not.</summary>
    private static async Task<(Deck? Deck, bool IsService, IResult? Refused)> ReadAsync(
        Guid id, HttpContext http, DeckDbContext db, DeckService service, LegacySyncService sync, IConfiguration config,
        string? serviceKeyConfigName, bool includeDetails, CancellationToken ct)
    {
        // altered-bga-api (GET /api/decks/{id}) reads any deck by id like the old public GET /api/bga/decks/{id} (BGA only
        // knows the id). User-initiated game reads (GET /api/decks/{id}/game) pass serviceKeyConfigName: null so private
        // decks always enforce caller owner authorization.
        var key = http.Request.Headers[ApiKeyAuthenticationHandler.HeaderName];
        var isService = serviceKeyConfigName is not null && ApiKeyAuthenticationHandler.Matches(key, config[serviceKeyConfigName]);

        var caller = http.CurrentUser();
        var token = http.BearerToken();
        var canReadWithToken = caller is not null && token is not null && (isService || DeckClaims.CanRead(http.User, config));

        // The owner's own deck still pending validation (sealed deck imported from the old API): validated now, with their bearer.
        if (canReadWithToken)
            await service.RevalidatePendingAsync(caller!, Caller(http, caller!), ct, deckId: id);

        var deck = await FindAsync(db, id, includeDetails, ct);
        if (deck is null && canReadWithToken && sync.Enabled)
        {
            // Only the caller's own old-API listing is pulled: someone else's deck can never be imported this way.
            await sync.SyncUserAsync(caller!, token!, Caller(http, caller!), ct);
            deck = await FindAsync(db, id, includeDetails, ct);
        }
        if (deck is null) return (null, false, Problems.NotFound());

        if (isService) return (deck, true, null);
        if (!deck.IsPublic)
        {
            if (caller is null) return (null, false, Problems.Unauthorized());
            if (caller.Id != deck.UserId || !DeckClaims.CanRead(http.User, config)) return (null, false, Problems.Forbidden());
        }
        return (deck, false, null);
    }

    private static Task<Deck?> FindAsync(DeckDbContext db, Guid id, bool includeDetails, CancellationToken ct)
    {
        IQueryable<Deck> query = db.Decks;
        if (includeDetails)
            query = query.Include(d => d.User).Include(d => d.TournamentResults);
        return query.AsNoTracking().FirstOrDefaultAsync(d => d.Id == id || d.LegacyId == id, ct);
    }

    private static async Task<IResult> Create(HttpContext http, DeckService service, DeckPresenter presenter, IFormatCatalog formats, IConfiguration config, CancellationToken ct)
    {
        var user = http.CurrentUser()!;
        if (await ReadBody(http, ct) is not { } body) return Problems.BadRequest("Syntax error: the request body must be a JSON object.");

        var violations = new List<InputViolation>();
        var request = DeckWriteRequest.Parse(body, isCreate: true, formats, violations);
        if (!DeckClaims.CanWriteFormat(http.User, config, request.Format.HasValue ? request.Format.Value?.Code : null)) return Problems.Forbidden();
        if (violations.Count > 0) return Problems.Validation(violations);

        var result = await service.CreateAsync(user, request, Caller(http, user), ct);
        if (result.Deck is null) return WriteError(result);
        return Results.Json(presenter.Render(result.Deck, Single(http.Request.Query["locale"])), statusCode: 201);
    }

    private static async Task<IResult> Update(Guid id, HttpContext http, DeckDbContext db, DeckService service, DeckPresenter presenter, IFormatCatalog formats, IConfiguration config, CancellationToken ct)
    {
        var user = http.CurrentUser()!;
        var deck = await db.Decks.FirstOrDefaultAsync(d => d.Id == id || d.LegacyId == id, ct);
        if (deck is null) return Problems.NotFound();
        if (deck.UserId != user.Id || deck.Source == DeckSource.Tournament) return Problems.Forbidden();
        if (!DeckClaims.CanWriteFormat(http.User, config, deck.Format)) return Problems.Forbidden();
        if (await ReadBody(http, ct) is not { } body) return Problems.BadRequest("Syntax error: the request body must be a JSON object.");

        var violations = new List<InputViolation>();
        var request = DeckWriteRequest.Parse(body, isCreate: false, formats, violations);
        if (violations.Count > 0) return Problems.Validation(violations);

        var result = await service.UpdateAsync(deck, request, Caller(http, user), ct);
        if (result.Deck is null) return WriteError(result);
        return Results.Json(presenter.Render(result.Deck, Single(http.Request.Query["locale"])));
    }

    private static IResult WriteError(WriteResult result) => result.Status switch
    {
        StatusCodes.Status404NotFound => Problems.NotFound(),
        StatusCodes.Status409Conflict => Problems.Error(StatusCodes.Status409Conflict, "The deck was modified concurrently. Please retry."),
        _ => Problems.Validation(result.Violations),
    };

    private static async Task<IResult> Delete(Guid id, HttpContext http, DeckDbContext db, DeckService service, CancellationToken ct)
    {
        var user = http.CurrentUser()!;
        var deck = await db.Decks.FirstOrDefaultAsync(d => d.Id == id || d.LegacyId == id, ct);
        if (deck is null) return Problems.NotFound();
        if (deck.UserId != user.Id || deck.Source == DeckSource.Tournament) return Problems.Forbidden();
        var deleted = await service.DeleteAsync(deck, Caller(http, user), ct);
        return deleted ? Results.NoContent() : Problems.NotFound();
    }

    /// <summary>POST /api/decks/{id}/upvote — toggles the caller's upvote on a public deck.</summary>
    private static async Task<IResult> ToggleUpvote(Guid id, HttpContext http, DeckDbContext db, TimeProvider clock, CancellationToken ct)
    {
        var user = http.CurrentUser()!;
        var strategy = db.Database.CreateExecutionStrategy();
        var outcome = await strategy.ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(ct);

            // Row-lock the public deck so concurrent toggles (same or different users) and concurrent
            // DELETE / isPublic=false updates serialize cleanly with consistent (hasUpvoted, upvoteCount).
            var locked = await db.Decks
                .FromSqlInterpolated($"SELECT * FROM decks WHERE (id = {id} OR legacy_id = {id}) AND is_public = true FOR UPDATE")
                .FirstOrDefaultAsync(ct);
            if (locked is null)
                return ((bool HasUpvoted, int UpvoteCount)?)null;

            var removed = await db.DeckUpvotes
                .Where(u => u.DeckId == locked.Id && u.UserId == user.Id)
                .ExecuteDeleteAsync(ct);

            bool hasUpvoted;
            if (removed > 0)
            {
                locked.UpvoteCount = Math.Max(0, locked.UpvoteCount - 1);
                hasUpvoted = false;
            }
            else
            {
                db.DeckUpvotes.Add(new DeckUpvote { DeckId = locked.Id, UserId = user.Id, CreatedAt = clock.GetUtcNow() });
                locked.UpvoteCount++;
                hasUpvoted = true;
            }

            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return (hasUpvoted, locked.UpvoteCount);
        });

        if (outcome is not { } toggled) return Problems.NotFound();
        return Results.Json(new { hasUpvoted = toggled.HasUpvoted, upvoteCount = toggled.UpvoteCount });
    }

    /// <summary>A key given twice is refused at parsing: <see cref="JsonObject"/> would throw on the first read of any key.</summary>
    private static readonly System.Text.Json.JsonDocumentOptions BodyOptions = new() { AllowDuplicateProperties = false };

    internal static async Task<JsonObject?> ReadBody(HttpContext http, CancellationToken ct)
    {
        try
        {
            return await JsonNode.ParseAsync(http.Request.Body, documentOptions: BodyOptions, cancellationToken: ct) as JsonObject;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    internal static string? Single(Microsoft.Extensions.Primitives.StringValues values) =>
        values.Count == 1 && !string.IsNullOrEmpty(values[0]) ? values[0] : null;

    /// <summary>Old API hero filter: any reference/fragment whose 4th and 5th segments are faction and number (e.g. <c>ALT_CORE_B_AX_01_C</c>) → family.</summary>
    internal static string? HeroFamily(string hero)
    {
        if (CardReference.TryParse(hero, out var parsed)) return parsed.Family;
        var parts = hero.Split('_');
        return parts.Length >= 5 && int.TryParse(parts[4], out var n) ? $"{parts[3]}_{n:00}" : null;
    }
}
