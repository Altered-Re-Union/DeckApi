using System.Text.Json;
using DeckApi.Formats;

namespace DeckApi.Tests.Formats;

public class FormatFingerprintTests
{
    private static Dictionary<string, string> Fingerprints(string sharedBanned = "", string standardBanned = "", string s2Banned = "")
    {
        var config = $$"""
        {
          "shared": { "banned": [{{sharedBanned}}], "suspended": [] },
          "formats": [
            { "code": "standard", "label": "Standard", "minCards": 39, "maxCards": 59, "banned": [{{standardBanned}}] },
            { "code": "sandbox", "label": "Sandbox", "minCards": 0, "allowBanned": true, "allowSuspended": true },
            { "code": "frontier", "label": "Frontier", "minCards": 39, "maxCards": 59,
              "seasons": [
                { "code": "S1", "label": "Season 1", "start": "2026-01-01T00:00:00Z", "end": "2026-06-01T00:00:00Z" },
                { "code": "S2", "label": "Season 2", "start": "2026-06-01T00:00:00Z", "banned": [{{s2Banned}}] }
              ] }
          ]
        }
        """;
        return FormatFingerprint.Of(new FormatCatalog(JsonSerializer.Deserialize<FormatConfigFile>(config, FormatCatalog.JsonOptions)!, _ => null));
    }

    [Fact]
    public void Same_rules_give_the_same_fingerprints() => Assert.Equal(Fingerprints(), Fingerprints());

    [Fact]
    public void A_shared_ban_changes_every_format_that_applies_the_shared_lists()
    {
        var before = Fingerprints();
        var after = Fingerprints(sharedBanned: "\"AX_05\"");
        Assert.NotEqual(before["standard"], after["standard"]);
        Assert.NotEqual(before["frontier"], after["frontier"]);
        Assert.Equal(before["sandbox"], after["sandbox"]); // allows banned cards: its decks do not change
    }

    [Fact]
    public void A_format_or_season_ban_changes_only_that_format()
    {
        var before = Fingerprints();
        var standard = Fingerprints(standardBanned: "\"AX_05\"");
        Assert.NotEqual(before["standard"], standard["standard"]);
        Assert.Equal(before["frontier"], standard["frontier"]);

        var season = Fingerprints(s2Banned: "\"AX_05\"");
        Assert.NotEqual(before["frontier"], season["frontier"]);
        Assert.Equal(before["standard"], season["standard"]);
    }
}
