using System.Text.Json;
using SilksongRandoLogicManager.Contracts;

namespace Silksong_Rando_Logic_Manager.Services;

/// <summary>Pure strict reader for the standalone requirement-catalogue v6 document.</summary>
public sealed class RequirementCatalogueImportParser
{
    public const int MaximumImportBytes = 4 * 1024 * 1024;

    public RequirementCatalogueImportParseResult Parse(ReadOnlyMemory<byte> jsonUtf8)
    {
        if (jsonUtf8.Length > MaximumImportBytes)
            return RequirementCatalogueImportParseResult.Rejected("The catalogue document exceeds the 4 MiB limit.");

        try
        {
            using var document = JsonDocument.Parse(jsonUtf8);
            var root = document.RootElement;
            // Reject unsupported discriminators before inspecting the version's shape.
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("requirementCatalogueVersion", out var oldVersion) &&
                oldVersion.ValueKind == JsonValueKind.Number && oldVersion.TryGetInt32(out var oldNumber) &&
                oldNumber != RequirementCatalogueExchangeDocument.Version)
                throw Invalid($"Catalogue version {oldNumber} is not supported. Export a new version-6 catalogue from the updated application.");
            RequireObject(root, "$", ["requirementCatalogueVersion", "predicates", "crests", "methods", "items", "countables", "souls"]);
            var version = RequiredInt(root, "requirementCatalogueVersion", "$");
            if (version != RequirementCatalogueExchangeDocument.Version)
                throw Invalid("$.requirementCatalogueVersion must equal 6. Export a version-6 catalogue from the updated application.");
            var predicates = ParsePredicates(RequiredArray(root, "predicates", "$"));
            var crests = ParseItems(RequiredArray(root, "crests", "$"), "$.crests");
            var methods = ParseItems(RequiredArray(root, "methods", "$"), "$.methods");
            var items = ParseItems(RequiredArray(root, "items", "$"), "$.items");
            var countables = ParseItems(RequiredArray(root, "countables", "$"), "$.countables");
            var souls = ParseSouls(RequiredArray(root, "souls", "$"));
            ValidateSnapshot(predicates, crests, methods, items, countables, souls);
            return RequirementCatalogueImportParseResult.Accepted(new(predicates, crests, methods, items, countables, souls));
        }
        catch (JsonException exception)
        {
            return RequirementCatalogueImportParseResult.Rejected($"Malformed JSON: {exception.Message}");
        }
        catch (RequirementCatalogueParseException exception)
        {
            return RequirementCatalogueImportParseResult.Rejected(exception.Message);
        }
    }

    private static IReadOnlyList<RequirementCatalogueExchangePredicate> ParsePredicates(JsonElement array)
    {
        var values = new List<RequirementCatalogueExchangePredicate>();
        var index = 0;
        foreach (var value in array.EnumerateArray())
        {
            var path = $"$.predicates[{index++}]";
            RequireObject(value, path, ["id", "name", "category", "inputSyntax", "outputSyntax", "notes", "sortOrder", "aliases"]);
            values.Add(new(RequiredGuid(value, "id", path), RequiredString(value, "name", path), RequiredNullableString(value, "category", path),
                RequiredString(value, "inputSyntax", path), RequiredString(value, "outputSyntax", path), RequiredString(value, "notes", path),
                RequiredInt(value, "sortOrder", path), RequiredString(value, "aliases", path)));
        }
        return values;
    }

    private static IReadOnlyList<RequirementCatalogueExchangeItem> ParseItems(JsonElement array, string collectionPath)
    {
        var values = new List<RequirementCatalogueExchangeItem>();
        var index = 0;
        foreach (var value in array.EnumerateArray())
        {
            var path = $"{collectionPath}[{index++}]";
            RequireObject(value, path, ["id", "name", "category", "outputValue", "notes", "sortOrder", "aliases"]);
            values.Add(new(RequiredGuid(value, "id", path), RequiredString(value, "name", path), RequiredNullableString(value, "category", path),
                RequiredString(value, "outputValue", path), RequiredString(value, "notes", path), RequiredInt(value, "sortOrder", path),
                RequiredString(value, "aliases", path)));
        }
        return values;
    }

    private static void ValidateSnapshot(IReadOnlyList<RequirementCatalogueExchangePredicate> predicates, IReadOnlyList<RequirementCatalogueExchangeItem> crests,
        IReadOnlyList<RequirementCatalogueExchangeItem> methods,
        IReadOnlyList<RequirementCatalogueExchangeItem> items,
        IReadOnlyList<RequirementCatalogueExchangeItem> countables, IReadOnlyList<RequirementCatalogueExchangeItem> souls)
    {
        ValidateOrder(predicates.Select(x => x.SortOrder), "$.predicates");
        ValidateOrder(crests.Select(x => x.SortOrder), "$.crests");
        ValidateOrder(methods.Select(x => x.SortOrder), "$.methods");
        ValidateOrder(items.Select(x => x.SortOrder), "$.items");
        ValidateOrder(countables.Select(x => x.SortOrder), "$.countables");
        ValidateOrder(souls.Select(x => x.SortOrder), "$.souls");
        var identities = new HashSet<Guid>();
        foreach (var id in predicates.Select(x => x.Id).Concat(crests.Concat(methods).Concat(items).Concat(countables).Concat(souls).Select(x => x.Id)))
            if (id == Guid.Empty || !identities.Add(id)) throw Invalid("Every catalogue GUID must be nonempty and unique across the document.");

        var issues = RequirementCatalogueValidator.Validate(
            predicates.Select(x => new RequirementCataloguePredicateValidation(x.Id, x.Name, x.Category,
                RequirementCatalogueLanguage.TryParsePersistedValue(x.InputSyntax, out var syntax) ? syntax : (RequirementInputSyntax)(-1), x.OutputSyntax, x.Notes,
                x.Aliases)),
            items.Select(x => new RequirementCatalogueItemValidation(x.Id, x.Name, x.Category, x.OutputValue, x.Notes,
                 x.Aliases)));
        if (issues.Count != 0) throw Invalid($"Catalogue validation failed: {issues[0].Message}");
        foreach (var (values, path) in new[] { (crests, "$.crests"), (methods, "$.methods"), (countables, "$.countables"), (souls, "$.souls") })
        {
            var referenceIssues = RequirementCatalogueValidator.ValidateReferenceValues(values.Select(x =>
                new RequirementCatalogueItemValidation(x.Id, x.Name, x.Category, x.OutputValue, x.Notes, x.Aliases)));
            if (referenceIssues.Count != 0)
            {
                var issue = referenceIssues[0];
                var index = values.Select((value, ordinal) => (value, ordinal)).First(x => x.value.Id == issue.DefinitionId).ordinal;
                throw Invalid($"{path}[{index}].{char.ToLowerInvariant(issue.Field[0])}{issue.Field[1..]}: {issue.Message}");
            }
        }

        // Exchange is a strict snapshot contract, unlike an Apply draft.  A
        // replacement must never quietly rewrite a sender's flat alias value.
        foreach (var aliases in predicates.Select(x => x.Aliases).Concat(crests.Concat(methods).Concat(items).Concat(countables).Concat(souls).Select(x => x.Aliases)))
        {
            if (!RequirementCatalogueLanguage.TryCanonicalizeAliases(aliases, out var canonical, out _, out _) ||
                !string.Equals(aliases, canonical, StringComparison.Ordinal))
            {
                throw Invalid("Catalogue aliases must use the canonical comma-and-space form.");
            }
        }
    }

    private static IReadOnlyList<RequirementCatalogueExchangeSoul> ParseSouls(JsonElement array)
    {
        var values = new List<RequirementCatalogueExchangeSoul>();
        foreach (var value in array.EnumerateArray())
        {
            var path = $"$.souls[{values.Count}]";
            RequireObject(value, path, ["id", "name", "category", "outputValue", "notes", "sortOrder", "aliases", "intendedDifficulty"]);
            var difficulty = RequiredString(value, "intendedDifficulty", path) switch
            {
                "notAllowed" => SoulIntendedDifficulty.NotAllowed,
                "optional" => SoulIntendedDifficulty.Optional,
                "required" => SoulIntendedDifficulty.Required,
                _ => throw Invalid($"{path}.intendedDifficulty must be notAllowed, optional, or required.")
            };
            values.Add(new(RequiredGuid(value, "id", path), RequiredString(value, "name", path), RequiredNullableString(value, "category", path),
                RequiredString(value, "outputValue", path), RequiredString(value, "notes", path), RequiredInt(value, "sortOrder", path),
                RequiredString(value, "aliases", path), difficulty));
        }
        return values;
    }

    private static void ValidateOrder(IEnumerable<int> values, string path)
    {
        var index = 0;
        foreach (var value in values)
        {
            if (value != index) throw Invalid($"{path}[{index}].sortOrder must equal {index}.");
            index++;
        }
    }

    private static void RequireObject(JsonElement value, string path, IReadOnlyCollection<string> members)
    {
        if (value.ValueKind != JsonValueKind.Object) throw Invalid($"{path} must be an object.");
        var found = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
        {
            if (!found.Add(property.Name)) throw Invalid($"{path} contains duplicate member '{property.Name}'.");
            if (!members.Contains(property.Name)) throw Invalid($"{path} contains unknown member '{property.Name}'.");
        }
        foreach (var member in members)
            if (!found.Contains(member)) throw Invalid($"{path} is missing required member '{member}'.");
    }

    private static JsonElement Required(JsonElement value, string member, string path) => value.GetProperty(member);
    private static JsonElement RequiredArray(JsonElement value, string member, string path)
    {
        var child = Required(value, member, path);
        if (child.ValueKind != JsonValueKind.Array) throw Invalid($"{path}.{member} must be an array.");
        return child;
    }
    private static string RequiredString(JsonElement value, string member, string path)
    {
        var child = Required(value, member, path);
        if (child.ValueKind != JsonValueKind.String || child.GetString() is not { } text) throw Invalid($"{path}.{member} must be a string.");
        return text;
    }
    private static string? RequiredNullableString(JsonElement value, string member, string path)
    {
        var child = Required(value, member, path);
        if (child.ValueKind == JsonValueKind.Null) return null;
        if (child.ValueKind != JsonValueKind.String || child.GetString() is not { } text) throw Invalid($"{path}.{member} must be a string or null.");
        return text;
    }
    private static int RequiredInt(JsonElement value, string member, string path)
    {
        var child = Required(value, member, path);
        if (child.ValueKind != JsonValueKind.Number || !child.TryGetInt32(out var number)) throw Invalid($"{path}.{member} must be an integer.");
        return number;
    }
    private static Guid RequiredGuid(JsonElement value, string member, string path)
    {
        var text = RequiredString(value, member, path);
        if (!Guid.TryParseExact(text, "D", out var id) || id == Guid.Empty) throw Invalid($"{path}.{member} must be a nonempty GUID in D format.");
        return id;
    }
    private static RequirementCatalogueParseException Invalid(string message) => new(message);
    private sealed class RequirementCatalogueParseException(string message) : Exception(message);
}
