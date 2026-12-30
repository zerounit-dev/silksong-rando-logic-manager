using System.Text.Json.Serialization;
using SilksongRandoLogicManager.Contracts;

namespace Silksong_Rando_Logic_Manager.Services;

public sealed record RequirementCatalogueExportResult(string FileName, byte[] JsonUtf8);

public sealed record RequirementCatalogueImportParseResult(
    RequirementCatalogueSnapshot? Snapshot,
    IReadOnlyList<string> Errors)
{
    public bool IsAccepted => Snapshot is not null && Errors.Count == 0;
    public static RequirementCatalogueImportParseResult Accepted(RequirementCatalogueSnapshot snapshot) => new(snapshot, []);
    public static RequirementCatalogueImportParseResult Rejected(params string[] errors) => new(null, errors);
}

public sealed record RequirementCatalogueSnapshot(
    IReadOnlyList<RequirementCatalogueExchangePredicate> Predicates,
    IReadOnlyList<RequirementCatalogueExchangeItem> Crests,
    IReadOnlyList<RequirementCatalogueExchangeItem> Methods,
    IReadOnlyList<RequirementCatalogueExchangeItem> Items,
    IReadOnlyList<RequirementCatalogueExchangeItem> Countables,
    IReadOnlyList<RequirementCatalogueExchangeSoul> Souls);

public sealed record RequirementCatalogueExchangeDocument(
    [property: JsonPropertyName("requirementCatalogueVersion")] int RequirementCatalogueVersion,
    [property: JsonPropertyName("predicates")] IReadOnlyList<RequirementCatalogueExchangePredicate> Predicates,
    [property: JsonPropertyName("crests")] IReadOnlyList<RequirementCatalogueExchangeItem> Crests,
    [property: JsonPropertyName("methods")] IReadOnlyList<RequirementCatalogueExchangeItem> Methods,
    [property: JsonPropertyName("items")] IReadOnlyList<RequirementCatalogueExchangeItem> Items,
    [property: JsonPropertyName("countables")] IReadOnlyList<RequirementCatalogueExchangeItem> Countables,
    [property: JsonPropertyName("souls")] IReadOnlyList<RequirementCatalogueExchangeSoul> Souls)
{
    public const int Version = 6;
}

public sealed record RequirementCatalogueExchangePredicate(
    [property: JsonPropertyName("id")] Guid Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("category")] string? Category,
    [property: JsonPropertyName("inputSyntax")] string InputSyntax,
    [property: JsonPropertyName("outputSyntax")] string OutputSyntax,
    [property: JsonPropertyName("notes")] string Notes,
    [property: JsonPropertyName("sortOrder")] int SortOrder,
    [property: JsonPropertyName("aliases")] string Aliases);

public record RequirementCatalogueExchangeItem(
    [property: JsonPropertyName("id")] Guid Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("category")] string? Category,
    [property: JsonPropertyName("outputValue")] string OutputValue,
    [property: JsonPropertyName("notes")] string Notes,
    [property: JsonPropertyName("sortOrder")] int SortOrder,
    [property: JsonPropertyName("aliases")] string Aliases);

public sealed record RequirementCatalogueExchangeSoul(
    Guid Id, string Name, string? Category, string OutputValue, string Notes, int SortOrder, string Aliases,
    [property: JsonIgnore] SoulIntendedDifficulty IntendedDifficulty)
    : RequirementCatalogueExchangeItem(Id, Name, Category, OutputValue, Notes, SortOrder, Aliases)
{
    [JsonPropertyName("intendedDifficulty"), JsonPropertyOrder(1)]
    public string IntendedDifficultyValue => IntendedDifficulty switch
    {
        SoulIntendedDifficulty.NotAllowed => "notAllowed",
        SoulIntendedDifficulty.Optional => "optional",
        SoulIntendedDifficulty.Required => "required",
        _ => throw new InvalidOperationException("A saved Soul has an unsupported intended difficulty.")
    };
}

public enum RequirementCatalogueImportStatus
{
    Committed,
    ValidationRejected,
    Failed
}

public sealed record RequirementCatalogueImportOutcome(
    RequirementCatalogueImportStatus Status,
    IReadOnlyList<RequirementCatalogueValidationIssue> ValidationIssues,
    string? Message = null)
{
    public SilksongRandoLogicManager.Contracts.VocabularyMutationPatch? Shared { get; init; }
    public string? HistoryWarning { get; init; }
    public static RequirementCatalogueImportOutcome Committed() => new(RequirementCatalogueImportStatus.Committed, []);
    public static RequirementCatalogueImportOutcome ValidationRejected(IReadOnlyList<RequirementCatalogueValidationIssue> issues) => new(RequirementCatalogueImportStatus.ValidationRejected, issues);
    public static RequirementCatalogueImportOutcome Failed(string message) => new(RequirementCatalogueImportStatus.Failed, [], message);
}
