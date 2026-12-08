using System.Text.Json.Nodes;
using DeckApi.Deckfmt;
using Xunit;

namespace DeckApi.Tests.Deckfmt;

/// <summary>Fan content's sets: the table names their prefix (FAN), the wire format stays the same.</summary>
public class DeckfmtSetPrefixTests
{
    [Fact]
    public void A_fan_card_round_trips_with_its_prefix()
    {
        EnsureFanSet();
        var list = "1 FAN_ZZFAN_A_AX_04_R2\n2 ALT_CORE_B_AX_04_C";

        var decoded = DeckfmtCodec.DecodeList(DeckfmtCodec.EncodeList(list));

        Assert.Equal(["1 FAN_ZZFAN_A_AX_04_R2", "2 ALT_CORE_B_AX_04_C"], decoded.Split('\n').Order(StringComparer.Ordinal));
    }

    [Fact]
    public void A_card_id_must_use_its_sets_prefix()
    {
        EnsureFanSet();
        Assert.Throws<ArgumentException>(() => new CardRefElements("ALT_ZZFAN_A_AX_04_R2"));
        Assert.Throws<ArgumentException>(() => new CardRefElements("FAN_CORE_B_AX_04_C"));
    }

    [Fact]
    public void A_table_without_prefixes_is_all_alt()
    {
        Assert.Equal("ALT", DeckfmtConfig.For(1).SetByCode("CORE").Prefix);
    }

    /// <summary>Adds a later revision of the latest table with a fan set to the shared tables (once).</summary>
    private static void EnsureFanSet()
    {
        var shared = DeckfmtTables.Shared;
        var latest = shared.Versions[shared.Latest];
        if (latest.HasSetId(250)) return;
        var assembly = typeof(DeckfmtConfig).Assembly;
        var name = assembly.GetManifestResourceNames().Single(n => n.EndsWith($".Deckfmt.Config.v{latest.Version}.json", StringComparison.Ordinal));
        using var stream = assembly.GetManifestResourceStream(name)!;
        var table = JsonNode.Parse(stream)!.AsObject();
        table["revision"] = latest.Revision + 1;
        table["sets"]!.AsArray().Add(new JsonObject
        {
            ["id"] = 250, ["code"] = "ZZFAN", ["numberInFactionBits"] = 7, ["legacyRarityBits"] = false, ["prefix"] = "FAN",
        });
        var why = shared.TryAdd(DeckfmtConfig.Parse(System.Text.Encoding.UTF8.GetBytes(table.ToJsonString())));
        Assert.True(why is null || shared.Versions[shared.Latest].HasSetId(250), why);
    }
}
