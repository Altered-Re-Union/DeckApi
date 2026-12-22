using DeckApi.Cards;
using DeckApi.Search;

namespace DeckApi.Tests.Search;

public class TextFilterTests
{
    [Theory]
    [InlineData("Martengale", "mar", true)]
    [InlineData("Amarok", "MAR", true)]
    [InlineData("Élémentaire de Kélon", "elementaire", true)]
    [InlineData("Élémentaire de Kélon", "elementaire kelon", true)]
    [InlineData("E\u0301le\u0301mentaire de Ke\u0301lon", "elementaire kelon", true)]
    [InlineData("Vaike, l’Énergéticienne", "l'energeticienne", true)]
    [InlineData("Cœur de la Forêt", "coeur foret", true)]
    [InlineData("Großer Bwa", "grosser", true)]
    [InlineData("GROẞER BWA", "grosser", true)]
    [InlineData("Søren Łódź Đorđe Ștefan", "soren lodz dorde stefan", true)]
    [InlineData("Élémentaire de Kélon", "elementaire bravos", false)]
    [InlineData(null, "mar", false)]
    [InlineData(null, "   ", true)]
    [InlineData(null, "\u0301", true)]
    public void Matches_folds_case_accents_ligatures_and_multi_word_queries(string? haystack, string query, bool expected)
    {
        var filter = TextFilter.Parse(query);
        Assert.Equal(expected, filter.Matches(haystack));
    }

    [Fact]
    public void Parse_deduplicates_and_caps_terms_and_escapes_sql_like_patterns()
    {
        var deduped = TextFilter.Parse("Élémentaire ELEMENTAIRE elementaire \u0301");
        Assert.Equal(["Élémentaire"], deduped.Terms);
        Assert.Equal(["%Élémentaire%"], deduped.SqlLikePatterns);

        var capped = TextFilter.Parse("t1 t2 t3 t4 t5 t6 t7 t8 t9 t10 t11 t12");
        Assert.Equal(TextFilter.MaxTerms, capped.Terms.Count);
        Assert.Equal(TextFilter.MaxTerms, capped.SqlLikePatterns.Count);

        var escaped = TextFilter.Parse(@"100%_a\b d’or");
        Assert.Equal([@"%100\%\_a\\b%", "%d'or%"], escaped.SqlLikePatterns);

        Assert.True(TextFilter.Parse("   ").IsEmpty);
        Assert.True(TextFilter.Parse("\u0301").IsEmpty);
    }

    [Fact]
    public void FamiliesMatchingName_is_case_and_accent_insensitive()
    {
        var catalog = TestCards.LoadedCatalog();
        catalog.Replace(
            [
                new CatalogCard
                {
                    Reference = "ALT_CORE_B_AX_04_C",
                    Name = new() { ["en_US"] = "Kelon Elemental", ["fr_FR"] = "Élémentaire de Kélon" },
                    Faction = new CatalogCard.CodeName("AX", "Axiom"),
                    CardType = new CatalogCard.RefName("CHARACTER", new() { ["en_US"] = "Character" }),
                },
                new CatalogCard
                {
                    Reference = "ALT_CORE_B_LY_04_C",
                    Name = new() { ["en_US"] = "Martengale", ["fr_FR"] = "Martengale" },
                    Faction = new CatalogCard.CodeName("LY", "Lyra"),
                    CardType = new CatalogCard.RefName("CHARACTER", new() { ["en_US"] = "Character" }),
                },
            ],
            DateTimeOffset.UtcNow);

        Assert.Equal(["AX_04"], catalog.FamiliesMatchingName(TextFilter.Parse("elementaire kelon")));
        Assert.Equal(["AX_04"], catalog.FamiliesMatchingName(TextFilter.Parse("ELEMENTAIRE")));
        Assert.Equal(["LY_04"], catalog.FamiliesMatchingName(TextFilter.Parse("mar")));
        Assert.Empty(catalog.FamiliesMatchingName(TextFilter.Parse("   ")));
    }
}
