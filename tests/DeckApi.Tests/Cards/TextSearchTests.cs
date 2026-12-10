using DeckApi.Cards;

namespace DeckApi.Tests.Cards;

public class TextSearchTests
{
    [Theory]
    [InlineData("Martengale", "mar", true)]
    [InlineData("Amarok", "MAR", true)]
    [InlineData("Élémentaire de Kélon", "elementaire", true)]
    [InlineData("Élémentaire de Kélon", "elementaire kelon", true)]
    [InlineData("Vaike, l’Énergéticienne", "l'energeticienne", true)]
    [InlineData("Cœur de la Forêt", "coeur foret", true)]
    [InlineData("Großer Bwa", "grosser", true)]
    [InlineData("GROẞER BWA", "grosser", true)]
    [InlineData("Élémentaire de Kélon", "elementaire bravos", false)]
    [InlineData(null, "mar", false)]
    [InlineData(null, "   ", true)]
    public void Matches_folds_case_accents_ligatures_and_multi_word_queries(string? haystack, string query, bool expected)
    {
        Assert.Equal(expected, TextSearch.Matches(haystack, query));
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

        Assert.Equal(["AX_04"], catalog.FamiliesMatchingName("elementaire kelon"));
        Assert.Equal(["AX_04"], catalog.FamiliesMatchingName("ELEMENTAIRE"));
        Assert.Equal(["LY_04"], catalog.FamiliesMatchingName("mar"));
    }
}
