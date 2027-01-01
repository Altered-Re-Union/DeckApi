using DeckApi.Cards;
using DeckApi.Data;

namespace DeckApi.Decks;

/// <summary>
/// Checks for the optional <c>altArtOverrides</c> field. Overrides are purely cosmetic: they never change
/// what the deck "is" for validation, so a replacement must be an existing print of the same family and rarity,
/// and the replaced quantities cannot exceed what the deck holds.
/// </summary>
public static class AltArtOverridesRules
{
    public const int MaxOverrideQuantity = 100;

    public static List<InputViolation> Validate(AltArtOverrides overrides, IReadOnlyList<DeckLine> lines, ICardCatalog catalog)
    {
        var violations = new List<InputViolation>();
        var quantities = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var line in lines.Where(l => l.Quantity > 0))
        {
            var canonical = catalog.CanonicalReference(line.Reference) ?? line.Reference;
            quantities[canonical] = checked(quantities.GetValueOrDefault(canonical) + line.Quantity);
        }

        var totalsByCanonical = new Dictionary<string, (string FirstPath, long Total)>(StringComparer.Ordinal);

        foreach (var (baseRef, rawReplacements) in overrides.Cards ?? [])
        {
            var path = $"altArtOverrides.cards[{baseRef}]";
            var canonicalBase = catalog.CanonicalReference(baseRef) ?? baseRef;
            if (!quantities.ContainsKey(canonicalBase))
            {
                violations.Add(new(path, $"Card \"{baseRef}\" is not in the deck."));
                continue;
            }
            if (!CardReference.TryParse(baseRef, out var parsedBase)) continue;

            long entryTotal = 0;
            foreach (var replacement in rawReplacements ?? [])
            {
                if (replacement is null)
                {
                    violations.Add(new(path, "Override entry cannot be null."));
                    continue;
                }
                if (string.IsNullOrWhiteSpace(replacement.Reference) || !CardReference.TryParse(replacement.Reference, out var parsed))
                    violations.Add(new(path, $"Invalid card reference \"{replacement.Reference}\"."));
                else if (parsed.Family != parsedBase.Family || parsed.Rarity != parsedBase.Rarity)
                    violations.Add(new(path, $"\"{replacement.Reference}\" is not a print of \"{baseRef}\" (same family and rarity required)."));
                else if (parsed.IsUnique && (parsed.Set != parsedBase.Set || parsed.Serial != parsedBase.Serial))
                    violations.Add(new(path, $"\"{replacement.Reference}\" is not a print of \"{baseRef}\" (same unique required)."));
                else if (catalog.IsLoaded && !PrintExists(catalog, parsed))
                    violations.Add(new(path, $"Card print \"{replacement.Reference}\" does not exist."));

                if (replacement.Quantity < 1)
                    violations.Add(new(path, "Quantity must be at least 1."));
                else if (replacement.Quantity > MaxOverrideQuantity)
                    violations.Add(new(path, $"Quantity must be at most {MaxOverrideQuantity}."));
                else
                    entryTotal = checked(entryTotal + replacement.Quantity);
            }

            totalsByCanonical[canonicalBase] = totalsByCanonical.TryGetValue(canonicalBase, out var prev)
                ? (prev.FirstPath, checked(prev.Total + entryTotal))
                : (path, entryTotal);
        }

        foreach (var (canonicalBase, (path, total)) in totalsByCanonical)
        {
            var quantity = quantities[canonicalBase];
            if (total > quantity)
                violations.Add(new(path, $"Overrides cover {total} copies but the deck has {quantity}."));
        }

        foreach (var token in overrides.Tokens ?? [])
        {
            if (token is null)
            {
                violations.Add(new("altArtOverrides.tokens", "Token override entry cannot be null."));
                continue;
            }
            if (string.IsNullOrWhiteSpace(token.Reference) || !CardReference.TryParse(token.Reference, out var parsedToken))
                violations.Add(new("altArtOverrides.tokens", $"Invalid card reference \"{token.Reference}\"."));
            else if (catalog.IsLoaded)
            {
                if (parsedToken.IsUnique)
                {
                    violations.Add(new("altArtOverrides.tokens", catalog.IsKnownUnique(parsedToken)
                        ? $"Card \"{token.Reference}\" is not a token."
                        : $"Card print \"{token.Reference}\" does not exist."));
                }
                else if (catalog.GetPrint(parsedToken.Value) is not { } print)
                {
                    violations.Add(new("altArtOverrides.tokens", $"Card print \"{token.Reference}\" does not exist."));
                }
                else if (!print.IsToken)
                {
                    violations.Add(new("altArtOverrides.tokens", $"Card \"{token.Reference}\" is not a token."));
                }
            }
            if (token.Quantity < 1)
                violations.Add(new("altArtOverrides.tokens", "Quantity must be at least 1."));
            else if (token.Quantity > MaxOverrideQuantity)
                violations.Add(new("altArtOverrides.tokens", $"Quantity must be at most {MaxOverrideQuantity}."));
        }
        return violations;
    }

    private static bool PrintExists(ICardCatalog catalog, CardReference parsed) =>
        parsed.IsUnique ? catalog.IsKnownUnique(parsed) : catalog.GetPrint(parsed.Value) is not null;
}

public sealed record InputViolation(string PropertyPath, string Message);
