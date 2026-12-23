using System.Globalization;
using System.Text;

namespace Silksong_Rando_Logic_Manager.Services;

public static class RequirementCatalogueLanguage
{
    private static readonly IReadOnlyList<RequirementInputSyntaxOption> inputSyntaxOptions = new[]
    {
        new RequirementInputSyntaxOption(RequirementInputSyntax.PredicateOnly, "{predicate}", "Predicate only", "Basic"),
        new RequirementInputSyntaxOption(RequirementInputSyntax.OptionalDifficultyThenPredicate, "{difficulty?} {predicate}", "Optional difficulty", "Basic"),
        new RequirementInputSyntaxOption(RequirementInputSyntax.RequiredDifficultyThenPredicate, "{difficulty} {predicate}", "Required difficulty", "Basic"),
        new RequirementInputSyntaxOption(RequirementInputSyntax.PredicateThenOptionalDirection, "{predicate} [{direction?}]", "Optional direction", "Direction"),
        new RequirementInputSyntaxOption(RequirementInputSyntax.PredicateThenDirection, "{predicate} [{direction}]", "Required direction", "Direction"),
        new RequirementInputSyntaxOption(RequirementInputSyntax.RequiredDifficultyThenPredicateThenOptionalDirection, "{difficulty} {predicate} [{direction?}]", "Difficulty + optional direction", "Direction"),
        new RequirementInputSyntaxOption(RequirementInputSyntax.RequiredDifficultyThenPredicateThenDirection, "{difficulty} {predicate} [{direction}]", "Difficulty + required direction", "Direction"),
        new RequirementInputSyntaxOption(RequirementInputSyntax.PredicateThenOptionalDirectionThenOptionalQuantity, "{predicate} [{direction?}] {quantity?}", "Optional direction + optional quantity", "Direction"),
        new RequirementInputSyntaxOption(RequirementInputSyntax.PredicateThenDirectionThenOptionalQuantity, "{predicate} [{direction}] {quantity?}", "Required direction + optional quantity", "Direction"),
        new RequirementInputSyntaxOption(RequirementInputSyntax.OptionalCrestThenPredicateThenDirection, "[{crest?}] {predicate} {direction}", "Optional crest + direction", "Crest"),
        new RequirementInputSyntaxOption(RequirementInputSyntax.CrestThenPredicateThenDirection, "[{crest}] {predicate} {direction}", "Crest + direction", "Crest"),
        new RequirementInputSyntaxOption(RequirementInputSyntax.RequiredDifficultyThenOptionalCrestThenPredicate, "{difficulty} [{crest?}] {predicate}", "Difficulty + optional crest", "Crest"),
        new RequirementInputSyntaxOption(RequirementInputSyntax.RequiredDifficultyThenCrestThenPredicate, "{difficulty} [{crest}] {predicate}", "Difficulty + crest", "Crest"),
        new RequirementInputSyntaxOption(RequirementInputSyntax.RequiredDifficultyThenCrestThenPredicateThenOptionalQuantity, "{difficulty} [{crest}] {predicate} {quantity?}", "Difficulty + crest + optional quantity", "Crest"),
        new RequirementInputSyntaxOption(RequirementInputSyntax.PredicateThenMethod, "{predicate} [{method}]", "Required method", "Method"),
        new RequirementInputSyntaxOption(RequirementInputSyntax.RequiredDifficultyThenMethodThenPredicate, "{difficulty} [{method}] {predicate}", "Difficulty + method", "Method"),
        new RequirementInputSyntaxOption(RequirementInputSyntax.RequiredDifficultyThenMethodThenPredicateThenOptionalQuantity, "{difficulty} [{method}] {predicate} {quantity?}", "Difficulty + method + optional quantity", "Method"),
        new RequirementInputSyntaxOption(RequirementInputSyntax.PredicateThenItem, "{predicate} {item}", "Item", "Item / Location"),
        new RequirementInputSyntaxOption(RequirementInputSyntax.PredicateThenCheck, "{predicate} {check}", "Check dependency", "Item / Location"),
        new RequirementInputSyntaxOption(RequirementInputSyntax.PredicateThenOptionalQuantity, "{predicate} {quantity?}", "Optional quantity", "Quantity"),
        new RequirementInputSyntaxOption(RequirementInputSyntax.PredicateThenQuantity, "{predicate} {quantity}", "Quantity only", "Quantity"),
        new RequirementInputSyntaxOption(RequirementInputSyntax.RequiredDifficultyThenPredicateThenOptionalQuantity, "{difficulty} {predicate} {quantity?}", "Difficulty + optional quantity", "Quantity"),
        new RequirementInputSyntaxOption(RequirementInputSyntax.RequiredDifficultyThenPredicateThenQuantity, "{difficulty} {predicate} {quantity}", "Difficulty + required quantity", "Quantity"),
        new RequirementInputSyntaxOption(RequirementInputSyntax.PredicateThenQuantityThenCountable, "{predicate} {quantity} {countable}", "Quantity then countable", "Quantity"),
        new RequirementInputSyntaxOption(RequirementInputSyntax.PredicateThenCountableThenQuantity, "{predicate} {countable} {quantity}", "Countable then quantity", "Quantity"),
        new RequirementInputSyntaxOption(RequirementInputSyntax.PredicateThenSoul, "{predicate} [{soul}]", "Soul", "Soul"),
        new RequirementInputSyntaxOption(RequirementInputSyntax.RequiredDifficultyThenPredicateThenSoul, "{difficulty} {predicate} [{soul}]", "Difficulty + soul", "Soul"),
        new RequirementInputSyntaxOption(RequirementInputSyntax.RequiredDifficultyThenPredicateThenSoulThenOptionalQuantity, "{difficulty} {predicate} [{soul}] {quantity?}", "Difficulty + soul + optional quantity", "Soul")
    };

    public static IReadOnlyList<RequirementInputSyntaxOption> InputSyntaxOptions => inputSyntaxOptions;

    public static string ToPersistedValue(RequirementInputSyntax inputSyntax) => FindOption(inputSyntax).PersistedValue;

    public static string GetDisplayLabel(RequirementInputSyntax inputSyntax) => FindOption(inputSyntax).DisplayLabel;

    public static bool TryParsePersistedValue(string? value, out RequirementInputSyntax inputSyntax)
    {
        foreach (var option in inputSyntaxOptions)
        {
            if (string.Equals(option.PersistedValue, value, StringComparison.Ordinal))
            {
                inputSyntax = option.Value;
                return true;
            }
        }

        inputSyntax = default;
        return false;
    }

    public static IReadOnlyList<string> ParseAliases(string? aliasDraft)
    {
        if (string.IsNullOrEmpty(aliasDraft)) return Array.Empty<string>();

        return aliasDraft.Split(',')
            .Select(CollapseAuthoredWhitespace)
            .Where(alias => alias.Length != 0)
            .ToArray();
    }

    public static bool TryCanonicalizeAliases(string? aliasDraft, out string canonicalAliases, out IReadOnlyList<string> aliases, out string? error)
    {
        var parsed = ParseAliases(aliasDraft);
        if (parsed.Count == 0)
        {
            canonicalAliases = string.Empty; aliases = parsed; error = "At least one alias is required."; return false;
        }

        foreach (var alias in parsed)
        {
            if (alias.EnumerateRunes().Any(rune => !Rune.IsLetter(rune) && Rune.GetUnicodeCategory(rune) != UnicodeCategory.DecimalDigitNumber && !Rune.IsWhiteSpace(rune)))
            {
                canonicalAliases = string.Empty; aliases = parsed; error = "Aliases may contain only Unicode letters, decimal digits, and whitespace."; return false;
            }
        }

        var identities = new HashSet<string>();
        if (parsed.Any(alias => !identities.Add(NormalizeIdentification(alias))))
        {
            canonicalAliases = string.Empty; aliases = parsed; error = "An alias is repeated in this definition."; return false;
        }

        aliases = parsed; canonicalAliases = string.Join(", ", parsed); error = null; return true;
    }

    public static string CollapseAuthoredWhitespace(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;

        var result = new StringBuilder(value.Length);
        var pendingSpace = false;
        foreach (var rune in value.EnumerateRunes())
        {
            if (Rune.IsWhiteSpace(rune))
            {
                pendingSpace = result.Length != 0;
                continue;
            }

            if (pendingSpace)
            {
                result.Append(' ');
                pendingSpace = false;
            }

            result.Append(rune);
        }

        return result.ToString();
    }

    public static string NormalizeIdentification(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;

        var result = new StringBuilder(value.Length);
        var pendingSpace = false;
        foreach (var rune in value.EnumerateRunes())
        {
            if (Rune.IsWhiteSpace(rune))
            {
                pendingSpace = result.Length != 0;
                continue;
            }

            var category = Rune.GetUnicodeCategory(rune);
            if (Rune.IsLetter(rune) || category == UnicodeCategory.DecimalDigitNumber)
            {
                if (pendingSpace)
                {
                    result.Append(' ');
                    pendingSpace = false;
                }

                result.Append(Rune.ToLowerInvariant(rune));
            }
        }

        return result.ToString();
    }

    public static IReadOnlySet<RequirementOutputPlaceholder> GetSupportedOutputArguments(RequirementInputSyntax inputSyntax) => inputSyntax switch
    {
        RequirementInputSyntax.PredicateOnly => new HashSet<RequirementOutputPlaceholder>(),
        RequirementInputSyntax.OptionalDifficultyThenPredicate or RequirementInputSyntax.RequiredDifficultyThenPredicate => new HashSet<RequirementOutputPlaceholder> { RequirementOutputPlaceholder.Difficulty },
        RequirementInputSyntax.PredicateThenDirection or RequirementInputSyntax.PredicateThenOptionalDirection => new HashSet<RequirementOutputPlaceholder> { RequirementOutputPlaceholder.Direction },
        RequirementInputSyntax.RequiredDifficultyThenPredicateThenDirection or RequirementInputSyntax.RequiredDifficultyThenPredicateThenOptionalDirection => new HashSet<RequirementOutputPlaceholder> { RequirementOutputPlaceholder.Difficulty, RequirementOutputPlaceholder.Direction },
        RequirementInputSyntax.PredicateThenMethod => new HashSet<RequirementOutputPlaceholder> { RequirementOutputPlaceholder.Method },
        RequirementInputSyntax.PredicateThenItem => new HashSet<RequirementOutputPlaceholder> { RequirementOutputPlaceholder.Item },
        RequirementInputSyntax.PredicateThenCheck => new HashSet<RequirementOutputPlaceholder> { RequirementOutputPlaceholder.Check },
        RequirementInputSyntax.PredicateThenQuantity => new HashSet<RequirementOutputPlaceholder> { RequirementOutputPlaceholder.Quantity },
        RequirementInputSyntax.PredicateThenOptionalQuantity => new HashSet<RequirementOutputPlaceholder> { RequirementOutputPlaceholder.Quantity },
        RequirementInputSyntax.PredicateThenDirectionThenOptionalQuantity or RequirementInputSyntax.PredicateThenOptionalDirectionThenOptionalQuantity => new HashSet<RequirementOutputPlaceholder> { RequirementOutputPlaceholder.Direction, RequirementOutputPlaceholder.Quantity },
        RequirementInputSyntax.RequiredDifficultyThenPredicateThenOptionalQuantity or RequirementInputSyntax.RequiredDifficultyThenPredicateThenQuantity => new HashSet<RequirementOutputPlaceholder> { RequirementOutputPlaceholder.Difficulty, RequirementOutputPlaceholder.Quantity },
        RequirementInputSyntax.RequiredDifficultyThenMethodThenPredicateThenOptionalQuantity => new HashSet<RequirementOutputPlaceholder> { RequirementOutputPlaceholder.Difficulty, RequirementOutputPlaceholder.Method, RequirementOutputPlaceholder.Quantity },
        RequirementInputSyntax.RequiredDifficultyThenCrestThenPredicateThenOptionalQuantity => new HashSet<RequirementOutputPlaceholder> { RequirementOutputPlaceholder.Difficulty, RequirementOutputPlaceholder.Crest, RequirementOutputPlaceholder.Quantity },
        RequirementInputSyntax.RequiredDifficultyThenPredicateThenSoul => new HashSet<RequirementOutputPlaceholder> { RequirementOutputPlaceholder.Difficulty, RequirementOutputPlaceholder.Soul },
        RequirementInputSyntax.RequiredDifficultyThenPredicateThenSoulThenOptionalQuantity => new HashSet<RequirementOutputPlaceholder> { RequirementOutputPlaceholder.Difficulty, RequirementOutputPlaceholder.Soul, RequirementOutputPlaceholder.Quantity },
        RequirementInputSyntax.PredicateThenSoul => new HashSet<RequirementOutputPlaceholder> { RequirementOutputPlaceholder.Soul },
        RequirementInputSyntax.PredicateThenQuantityThenCountable => new HashSet<RequirementOutputPlaceholder> { RequirementOutputPlaceholder.Quantity, RequirementOutputPlaceholder.Countable },
        RequirementInputSyntax.PredicateThenCountableThenQuantity => new HashSet<RequirementOutputPlaceholder> { RequirementOutputPlaceholder.Countable, RequirementOutputPlaceholder.Quantity },
        RequirementInputSyntax.CrestThenPredicateThenDirection or RequirementInputSyntax.OptionalCrestThenPredicateThenDirection => new HashSet<RequirementOutputPlaceholder> { RequirementOutputPlaceholder.Crest, RequirementOutputPlaceholder.Direction },
        RequirementInputSyntax.RequiredDifficultyThenCrestThenPredicate or RequirementInputSyntax.RequiredDifficultyThenOptionalCrestThenPredicate => new HashSet<RequirementOutputPlaceholder> { RequirementOutputPlaceholder.Difficulty, RequirementOutputPlaceholder.Crest },
        RequirementInputSyntax.RequiredDifficultyThenMethodThenPredicate => new HashSet<RequirementOutputPlaceholder> { RequirementOutputPlaceholder.Difficulty, RequirementOutputPlaceholder.Method },
        _ => throw new ArgumentOutOfRangeException(nameof(inputSyntax), inputSyntax, "Unsupported requirement input syntax.")
    };

    private static RequirementInputSyntaxOption FindOption(RequirementInputSyntax inputSyntax) =>
        inputSyntaxOptions.FirstOrDefault(option => option.Value == inputSyntax)
        ?? throw new ArgumentOutOfRangeException(nameof(inputSyntax), inputSyntax, "Unsupported requirement input syntax.");
}

public enum RequirementOutputPlaceholder
{
    Difficulty,
    Direction,
    Item,
    Quantity,
    Check,
    Soul,
    Countable,
    Crest,
    Method
}

public abstract record RequirementOutputToken;
public sealed record RequirementOutputLiteralToken(string Value) : RequirementOutputToken;
public sealed record RequirementOutputPlaceholderToken(RequirementOutputPlaceholder Value) : RequirementOutputToken;

public static class RequirementOutputTemplate
{
    // ONS1, RM1, PMD1, CQ1, SQ1 and DOD1 input list markers never become output placeholder markers.
    // Keep literal-output handling of the other choices unchanged.
    internal static bool HasBracketedOns1Placeholder(RequirementInputSyntax syntax, string template) =>
        syntax == RequirementInputSyntax.RequiredDifficultyThenOptionalCrestThenPredicate &&
        (template.Contains("[{difficulty}]", StringComparison.Ordinal) || template.Contains("[{crest}]", StringComparison.Ordinal)) ||
        syntax == RequirementInputSyntax.RequiredDifficultyThenMethodThenPredicate &&
        (template.Contains("[{difficulty}]", StringComparison.Ordinal) || template.Contains("[{method}]", StringComparison.Ordinal)) ||
        syntax == RequirementInputSyntax.PredicateThenMethod && template.Contains("[{method}]", StringComparison.Ordinal) ||
        (syntax is RequirementInputSyntax.RequiredDifficultyThenPredicateThenDirection or RequirementInputSyntax.RequiredDifficultyThenPredicateThenOptionalDirection) &&
        (template.Contains("[{difficulty}]", StringComparison.Ordinal) || template.Contains("[{direction}]", StringComparison.Ordinal)) ||
        syntax == RequirementInputSyntax.RequiredDifficultyThenCrestThenPredicateThenOptionalQuantity && template.Contains("[{crest}]", StringComparison.Ordinal) ||
        syntax == RequirementInputSyntax.RequiredDifficultyThenPredicateThenSoulThenOptionalQuantity && template.Contains("[{soul}]", StringComparison.Ordinal) ||
        RequirementOperandSyntax.HasComposedQuantity(syntax) &&
        new[] { "quantity", "difficulty", "direction", "method" }.Any(role => template.Contains("[{" + role + "}]", StringComparison.Ordinal));

    public static bool TryTokenize(string? template, out IReadOnlyList<RequirementOutputToken> tokens, out string? error)
    {
        var result = new List<RequirementOutputToken>();
        if (template is null)
        {
            tokens = result;
            error = "Output syntax is required.";
            return false;
        }

        var literal = new StringBuilder();
        for (var index = 0; index < template.Length; index++)
        {
            var character = template[index];
            if (character == '}')
            {
                tokens = result;
                error = "Output syntax has an unmatched closing brace.";
                return false;
            }

            if (character != '{')
            {
                literal.Append(character);
                continue;
            }

            if (literal.Length != 0)
            {
                result.Add(new RequirementOutputLiteralToken(literal.ToString()));
                literal.Clear();
            }

            var closingBrace = template.IndexOf('}', index + 1);
            if (closingBrace < 0)
            {
                tokens = result;
                error = "Output syntax has an unmatched opening brace.";
                return false;
            }

            var placeholderText = template[(index + 1)..closingBrace];
            if (placeholderText.Contains('{'))
            {
                tokens = result;
                error = "Output syntax has malformed braces.";
                return false;
            }

            if (!TryParsePlaceholder(placeholderText, out var placeholder))
            {
                tokens = result;
                error = $"Output syntax placeholder '{{{placeholderText}}}' is not supported.";
                return false;
            }

            result.Add(new RequirementOutputPlaceholderToken(placeholder));
            index = closingBrace;
        }

        if (literal.Length != 0) result.Add(new RequirementOutputLiteralToken(literal.ToString()));
        tokens = result;
        error = null;
        return true;
    }

    private static bool TryParsePlaceholder(string value, out RequirementOutputPlaceholder placeholder)
    {
        placeholder = value switch
        {
            "difficulty" => RequirementOutputPlaceholder.Difficulty,
            "direction" => RequirementOutputPlaceholder.Direction,
            "item" => RequirementOutputPlaceholder.Item,
            "quantity" => RequirementOutputPlaceholder.Quantity,
            "check" => RequirementOutputPlaceholder.Check,
            "soul" => RequirementOutputPlaceholder.Soul,
            "countable" => RequirementOutputPlaceholder.Countable,
            "crest" => RequirementOutputPlaceholder.Crest,
            "method" => RequirementOutputPlaceholder.Method,
            _ => default
        };
        return value is "difficulty" or "direction" or "item" or "quantity" or "check" or "soul" or "countable" or "crest" or "method";
    }
}
