using System.Text.Json.Nodes;
using DeckApi.Deckfmt;
using DeckApi.Decks;
using DeckApi.Formats;

namespace DeckApi.Tests.Decks;

public sealed class DeckWriteRequestTests
{
    private static readonly IFormatCatalog Formats = FormatCatalog.Load(null, TimeProvider.System);

    [Fact]
    public void Non_string_name_description_format_and_alteredId_are_rejected()
    {
        var body = JsonNode.Parse("""
            {
              "name": { "a": 1 },
              "description": [1, 2],
              "format": 42,
              "alteredId": { "nested": true }
            }
            """)!.AsObject();

        var violations = new List<InputViolation>();
        DeckWriteRequest.Parse(body, isCreate: true, Formats, violations);

        Assert.Contains(violations, v => v.PropertyPath == "name" && v.Message.Contains("string", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(violations, v => v.PropertyPath == "description" && v.Message.Contains("string", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(violations, v => v.PropertyPath == "format" && v.Message.Contains("string", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(violations, v => v.PropertyPath == "alteredId" && v.Message.Contains("string", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void AlteredId_over_255_chars_is_rejected_as_too_long()
    {
        var body = new JsonObject
        {
            ["name"] = "Valid name",
            ["alteredId"] = new string('a', 256),
        };

        var violations = new List<InputViolation>();
        DeckWriteRequest.Parse(body, isCreate: true, Formats, violations);

        var violation = Assert.Single(violations);
        Assert.Equal("alteredId", violation.PropertyPath);
        Assert.Contains("255", violation.Message);
    }

    [Fact]
    public void Non_object_deckCards_elements_are_rejected_not_skipped()
    {
        var body = JsonNode.Parse("""
            {
              "name": "Bad lines",
              "deckCards": [null, 123, "bad"]
            }
            """)!.AsObject();

        var violations = new List<InputViolation>();
        DeckWriteRequest.Parse(body, isCreate: true, Formats, violations);

        Assert.Equal(["deckCards[0]", "deckCards[1]", "deckCards[2]"], violations.Select(v => v.PropertyPath));
    }

    [Fact]
    public void DeckCards_exceeding_line_cap_or_total_quantity_cap_are_rejected()
    {
        var tooManyLines = new JsonArray();
        for (var i = 0; i < DeckWriteRequest.MaxDeckCardLines + 1; i++)
            tooManyLines.Add(new JsonObject { ["cardReference"] = "ALT_CORE_B_AX_04_C", ["quantity"] = 1 });

        var v1 = new List<InputViolation>();
        DeckWriteRequest.Parse(new JsonObject { ["name"] = "Too many lines", ["deckCards"] = tooManyLines }, isCreate: true, Formats, v1);
        Assert.Contains(v1, v => v.PropertyPath == "deckCards" && v.Message.Contains(DeckWriteRequest.MaxDeckCardLines.ToString()));

        var tooManyCopies = new JsonArray();
        for (var i = 0; i < 11; i++)
            tooManyCopies.Add(new JsonObject { ["cardReference"] = "ALT_CORE_B_AX_04_C", ["quantity"] = 100 });

        var v2 = new List<InputViolation>();
        DeckWriteRequest.Parse(new JsonObject { ["name"] = "Too many copies", ["deckCards"] = tooManyCopies }, isCreate: true, Formats, v2);
        Assert.Contains(v2, v => v.PropertyPath == "deckCards" && v.Message.Contains(DeckWriteRequest.MaxDeckCardTotalQuantity.ToString()));
    }

    [Fact]
    public void Compressed_payload_exceeding_total_quantity_cap_is_rejected()
    {
        var cards = Enumerable.Range(4, 20)
            .Select(n => new CardRefQty(60, $"ALT_CORE_B_AX_{n:00}_C"))
            .ToList();
        var compressed = DeckContent.Encode(cards);

        var violations = new List<InputViolation>();
        DeckWriteRequest.Parse(new JsonObject { ["name"] = "Huge compressed", ["compressed"] = compressed }, isCreate: true, Formats, violations);

        Assert.Contains(violations, v => v.PropertyPath == "compressed" && v.Message.Contains(DeckWriteRequest.MaxDeckCardTotalQuantity.ToString()));
    }
}
