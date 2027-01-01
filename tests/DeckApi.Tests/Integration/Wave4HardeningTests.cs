using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using DeckApi.Data;
using DeckApi.Decks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static DeckApi.Tests.Integration.IntegrationTestHelpers;

namespace DeckApi.Tests.Integration;

[Collection(IntegrationCollection.Name)]
public sealed class Wave4HardeningTests(DeckApiFactory factory)
{
    [Fact]
    public async Task Concurrent_patch_delete_and_upvote_race_never_returns_500()
    {
        var owner = factory.ClientFor("user-race-owner", "RaceOwner");
        var voter = factory.ClientFor("user-race-voter", "RaceVoter");

        for (var round = 0; round < 5; round++)
        {
            var createRes = await owner.PostAsJsonAsync("/api/decks",
                DeckBody($"Race deck {round}", TestCards.StandardAxDeck(), isPublic: true));
            Assert.Equal(HttpStatusCode.Created, createRes.StatusCode);
            var id = (await Json(createRes))["id"]!.GetValue<string>();

            var patchA = owner.PatchAsJsonAsync($"/api/decks/{id}", new { name = $"Race A {round}" });
            var patchB = owner.PatchAsJsonAsync($"/api/decks/{id}", new { name = $"Race B {round}" });
            var upvoteA = voter.PostAsync($"/api/decks/{id}/upvote", null);
            var upvoteB = voter.PostAsync($"/api/decks/{id}/upvote", null);
            var deleteA = owner.DeleteAsync($"/api/decks/{id}");
            var deleteB = owner.DeleteAsync($"/api/decks/{id}");

            var responses = await Task.WhenAll(patchA, patchB, upvoteA, upvoteB, deleteA, deleteB);

            Assert.All(responses, r => Assert.True((int)r.StatusCode < 500, $"Unexpected status {r.StatusCode}"));
            Assert.Contains(responses[0].StatusCode, new[] { HttpStatusCode.OK, HttpStatusCode.NotFound, HttpStatusCode.Conflict });
            Assert.Contains(responses[1].StatusCode, new[] { HttpStatusCode.OK, HttpStatusCode.NotFound, HttpStatusCode.Conflict });
            Assert.Contains(responses[2].StatusCode, new[] { HttpStatusCode.OK, HttpStatusCode.NotFound });
            Assert.Contains(responses[3].StatusCode, new[] { HttpStatusCode.OK, HttpStatusCode.NotFound });
            Assert.Contains(responses[4].StatusCode, new[] { HttpStatusCode.NoContent, HttpStatusCode.NotFound });
            Assert.Contains(responses[5].StatusCode, new[] { HttpStatusCode.NoContent, HttpStatusCode.NotFound });
            Assert.Equal(1, new[] { responses[4].StatusCode, responses[5].StatusCode }.Count(s => s == HttpStatusCode.NoContent));

            var afterGet = await owner.GetAsync($"/api/decks/{id}");
            Assert.Equal(HttpStatusCode.NotFound, afterGet.StatusCode);
        }
    }

    [Fact]
    public async Task Concurrent_upvote_toggles_always_return_consistent_state_and_count()
    {
        var owner = factory.ClientFor("user-upvote-race-owner", "UpvoteOwner");
        var voter = factory.ClientFor("user-upvote-race-voter", "UpvoteVoter");

        var createRes = await owner.PostAsJsonAsync("/api/decks",
            DeckBody("Upvote race deck", TestCards.StandardAxDeck(), isPublic: true));
        Assert.Equal(HttpStatusCode.Created, createRes.StatusCode);
        var id = Guid.Parse((await Json(createRes))["id"]!.GetValue<string>());

        // 5 rounds of 6 parallel toggles by the same voter: every single response must have
        // consistent (hasUpvoted, upvoteCount), and even count (6) must always settle at 0.
        for (var round = 0; round < 5; round++)
        {
            var tasks = Enumerable.Range(0, 6)
                .Select(_ => voter.PostAsync($"/api/decks/{id}/upvote", null))
                .ToArray();
            var responses = await Task.WhenAll(tasks);

            Assert.All(responses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
            var bodies = await Task.WhenAll(responses.Select(Json));
            foreach (var body in bodies)
            {
                var hasUpvoted = body["hasUpvoted"]!.GetValue<bool>();
                var upvoteCount = body["upvoteCount"]!.GetValue<int>();
                if (hasUpvoted)
                    Assert.True(upvoteCount >= 1, "hasUpvoted=true must never return upvoteCount=0.");
                else
                    Assert.Equal(0, upvoteCount);
            }

            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<DeckDbContext>();
            var stored = await db.Decks.AsNoTracking().SingleAsync(d => d.Id == id);
            var rows = await db.DeckUpvotes.CountAsync(u => u.DeckId == id);
            Assert.Equal(0, stored.UpvoteCount);
            Assert.Equal(0, rows);
        }

        // Odd count (5 parallel toggles) must settle at 1 with 1 DeckUpvote row.
        var oddResponses = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => voter.PostAsync($"/api/decks/{id}/upvote", null)));
        Assert.All(oddResponses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DeckDbContext>();
            var stored = await db.Decks.AsNoTracking().SingleAsync(d => d.Id == id);
            var rows = await db.DeckUpvotes.CountAsync(u => u.DeckId == id);
            Assert.Equal(1, stored.UpvoteCount);
            Assert.Equal(1, rows);
        }
    }

    [Fact]
    public async Task Unbounded_deckCards_array_and_total_quantity_return_422()
    {
        var client = factory.ClientFor("user-bounds", "BoundsPlayer");

        var tooManyLines = Enumerable.Range(0, DeckWriteRequest.MaxDeckCardLines + 1)
            .Select(_ => new { cardReference = "ALT_CORE_B_AX_04_C", quantity = 1 })
            .ToArray();
        var linesRes = await client.PostAsJsonAsync("/api/decks", new { name = "Too many lines", deckCards = tooManyLines });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, linesRes.StatusCode);

        var tooManyCopies = Enumerable.Range(0, 11)
            .Select(_ => new { cardReference = "ALT_CORE_B_AX_04_C", quantity = 100 })
            .ToArray();
        var copiesRes = await client.PostAsJsonAsync("/api/decks", new { name = "Too many copies", deckCards = tooManyCopies });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, copiesRes.StatusCode);
    }

    [Fact]
    public async Task Public_pagination_int32_overflow_returns_empty_200_page()
    {
        var anonymous = factory.CreateClient();

        foreach (var url in new[]
        {
            "/api/decks/public?page=2147483647&itemsPerPage=30",
            "/api/decks/public?page=100000000&itemsPerPage=1000",
        })
        {
            var response = await anonymous.GetAsync(url);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var page = await Json(response);
            Assert.Empty(page["member"]!.AsArray());
            Assert.Null(page["nextPage"]);
        }
    }

    [Fact]
    public async Task Null_bytes_in_query_and_json_body_return_400()
    {
        var anonymous = factory.CreateClient();
        var owner = factory.ClientFor("user-nullbyte", "NullBytePlayer");

        foreach (var url in new[]
        {
            "/api/decks/public?faction=%00",
            "/api/decks/public?cardReference=%00",
            "/api/decks/public?family=%00",
            "/api/decks/public?format=%00",
            "/api/decks/public?season=%00",
            "/api/decks/public?name=abc%00def",
        })
        {
            var res = await anonymous.GetAsync(url);
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        }

        foreach (var url in new[]
        {
            "/api/decks?faction=%00",
            "/api/decks?cardReference=%00",
        })
        {
            var res = await owner.GetAsync(url);
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        }

        // JSON \u0000 escape in string value.
        using (var content = new StringContent("{\"name\":\"bad\\u0000name\",\"deckCards\":[]}", Encoding.UTF8, "application/json"))
        {
            var res = await owner.PostAsync("/api/decks", content);
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        }

        // Raw 0x00 byte in body.
        using (var content = new ByteArrayContent(Encoding.UTF8.GetBytes("{\"name\":\"bad\0name\",\"deckCards\":[]}")))
        {
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
            var res = await owner.PostAsync("/api/decks", content);
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        }

        // Half of a surrogate pair, broken UTF-8 and a key given twice made the JSON reader throw: 400, not 500.
        foreach (var bytes in new[]
        {
            Encoding.UTF8.GetBytes("{\"name\":\"a\\ud800b\",\"deckCards\":[]}"),
            Encoding.UTF8.GetBytes("{\"\\ud800\":1}"),
            [.. "{\"name\":\""u8, 0xFF, 0xFE, .. "\"}"u8],
            Encoding.UTF8.GetBytes("{\"name\":\"a\",\"name\":\"b\",\"deckCards\":[]}"),
            Encoding.UTF8.GetBytes("{\"name\":\"a\",\"deckCards\":[{\"cardReference\":\"x\",\"cardReference\":\"y\"}]}"),
        })
        {
            using var content = new ByteArrayContent(bytes);
            content.Headers.ContentType = new("application/json");
            Assert.Equal(HttpStatusCode.BadRequest, (await owner.PostAsync("/api/decks", content)).StatusCode);
        }

        // Escaped literal backslash + u0000 ("\\u0000") is NOT a null byte and remains allowed.
        using (var content = new StringContent("{\"name\":\"literal \\\\u0000 ok\",\"deckCards\":[]}", Encoding.UTF8, "application/json"))
        {
            var res = await owner.PostAsync("/api/decks", content);
            Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        }
    }

    [Fact]
    public async Task Validation_quirks_reject_overlong_alteredId_object_name_and_non_object_deckCards()
    {
        var client = factory.ClientFor("user-quirks", "QuirksPlayer");

        // alteredId > 255 must report length error (not duplicate).
        var longAlteredIdRes = await client.PostAsJsonAsync("/api/decks", new
        {
            name = "Long alteredId",
            alteredId = new string('x', 300),
        });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, longAlteredIdRes.StatusCode);
        var longBody = await Json(longAlteredIdRes);
        var longViolation = Assert.Single(longBody["violations"]!.AsArray());
        Assert.Equal("alteredId", longViolation!["propertyPath"]!.GetValue<string>());
        Assert.Contains("255", longViolation["message"]!.GetValue<string>());
        Assert.DoesNotContain("already exists", longViolation["message"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);

        // Object name rejected with 422.
        using (var objName = new StringContent("{\"name\":{\"a\":1}}", Encoding.UTF8, "application/json"))
        {
            var res = await client.PostAsync("/api/decks", objName);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, res.StatusCode);
            var body = await Json(res);
            Assert.Contains(body["violations"]!.AsArray(), v => v!["propertyPath"]!.GetValue<string>() == "name");
        }

        // Non-object deckCards elements rejected with 422 (not silently skipped into an empty 201 deck).
        using (var badCards = new StringContent("{\"name\":\"Bad cards\",\"deckCards\":[null,123,\"bad\"]}", Encoding.UTF8, "application/json"))
        {
            var res = await client.PostAsync("/api/decks", badCards);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, res.StatusCode);
            var body = await Json(res);
            Assert.Equal(
                ["deckCards[0]", "deckCards[1]", "deckCards[2]"],
                body["violations"]!.AsArray().Select(v => v!["propertyPath"]!.GetValue<string>()));
        }

        // Genuine duplicate alteredId (<= 255) still reports duplicate 422.
        var uniqueAlteredId = $"dup-check-{Guid.NewGuid():N}";
        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync("/api/decks", new { name = "First", alteredId = uniqueAlteredId })).StatusCode);
        var dupRes = await client.PostAsJsonAsync("/api/decks", new { name = "Second", alteredId = uniqueAlteredId });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, dupRes.StatusCode);
        var dupBody = await Json(dupRes);
        Assert.Contains("already exists", dupBody["violations"]!.AsArray()[0]!["message"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TrackView_false_skips_viewCount_increment_while_default_still_increments()
    {
        var owner = factory.ClientFor("user-trackview", "TrackViewPlayer");
        var anonymous = factory.CreateClient();

        var created = await Json(await owner.PostAsJsonAsync("/api/decks",
            DeckBody("SSR View Count Deck", TestCards.StandardAxDeck(), isPublic: true)));
        var id = created["id"]!.GetValue<string>();
        Assert.Equal(0, created["viewCount"]!.GetValue<int>());

        // SSR OG fetch with ?trackView=false (or =0) does NOT increment viewCount.
        var ssr1 = await Json(await anonymous.GetAsync($"/api/decks/{id}?trackView=false"));
        Assert.Equal(0, ssr1["viewCount"]!.GetValue<int>());

        var ssr2 = await Json(await anonymous.GetAsync($"/api/decks/{id}?trackView=0"));
        Assert.Equal(0, ssr2["viewCount"]!.GetValue<int>());

        // Default GET (omitted) still increments viewCount.
        var visit1 = await Json(await anonymous.GetAsync($"/api/decks/{id}"));
        Assert.Equal(1, visit1["viewCount"]!.GetValue<int>());

        // Explicit ?trackView=true increments viewCount.
        var visit2 = await Json(await anonymous.GetAsync($"/api/decks/{id}?trackView=true"));
        Assert.Equal(2, visit2["viewCount"]!.GetValue<int>());

        // Subsequent ?trackView=false preserves viewCount = 2.
        var ssr3 = await Json(await anonymous.GetAsync($"/api/decks/{id}?trackView=false"));
        Assert.Equal(2, ssr3["viewCount"]!.GetValue<int>());
    }
}
