using SilksongRandoLogicManager.Contracts;

namespace Silksong_Rando_Logic_Manager.Services;

public enum RequirementInputSyntax
{
    PredicateOnly,
    OptionalDifficultyThenPredicate,
    RequiredDifficultyThenPredicate,
    PredicateThenDirection,
    PredicateThenItem,
    PredicateThenCheck,
    PredicateThenQuantity,
    RequiredDifficultyThenPredicateThenSoul,
    PredicateThenQuantityThenCountable,
    PredicateThenCountableThenQuantity,
    PredicateThenOptionalDirection,
    CrestThenPredicateThenDirection,
    RequiredDifficultyThenCrestThenPredicate,
    OptionalCrestThenPredicateThenDirection,
    RequiredDifficultyThenOptionalCrestThenPredicate,
    PredicateThenSoul,
    RequiredDifficultyThenMethodThenPredicate = 16,
    PredicateThenOptionalQuantity = 17,
    PredicateThenDirectionThenOptionalQuantity = 18,
    RequiredDifficultyThenPredicateThenOptionalQuantity = 19,
    RequiredDifficultyThenPredicateThenQuantity = 20,
    RequiredDifficultyThenMethodThenPredicateThenOptionalQuantity = 21,
    PredicateThenOptionalDirectionThenOptionalQuantity = 22,
    PredicateThenMethod = 23,
    RequiredDifficultyThenPredicateThenDirection = 24,
    RequiredDifficultyThenCrestThenPredicateThenOptionalQuantity = 25,
    RequiredDifficultyThenPredicateThenSoulThenOptionalQuantity = 26,
    RequiredDifficultyThenPredicateThenOptionalDirection = 27
}

public sealed record RequirementInputSyntaxOption(RequirementInputSyntax Value, string PersistedValue, string DisplayLabel, string Group);

public sealed record RequirementCataloguePredicateValidation(
    Guid Id,
    string? Name,
    string? Category,
    RequirementInputSyntax InputSyntax,
    string? OutputSyntax,
    string? Notes,
    string? Aliases);

public sealed record RequirementCatalogueItemValidation(
    Guid Id,
    string? Name,
    string? Category,
    string? OutputValue,
    string? Notes,
    string? Aliases);

public sealed record RequirementCatalogueValidationIssue(
    string Field,
    Guid DefinitionId,
    string? DefinitionName,
    Guid? CollidingDefinitionId,
    string? CollidingDefinitionName,
    string Message);

/// <summary>Pure, non-persisted validation for the definition currently being edited.</summary>
public sealed record RequirementDefinitionDraftValidation(
    IReadOnlyList<RequirementCatalogueValidationIssue> Issues)
{
    public bool IsValid => Issues.Count == 0;
}

public sealed record RequirementAtomFormatArguments(
    string? Difficulty = null,
    string? Direction = null,
    string? ItemOutputValue = null,
    int? Quantity = null,
    string? CheckGraphId = null,
    string? SoulOutputValue = null,
    string? CountableOutputValue = null,
    string? CrestOutputValue = null,
    string? MethodOutputValue = null);

public sealed record RequirementPredicateView(
    Guid Id,
    string Name,
    string? Category,
    string InputSyntax,
    string OutputSyntax,
    string Notes,
    int SortOrder,
    string Aliases,
    IReadOnlyList<string> ParsedAliases);

public sealed record RequirementItemView(
    Guid Id,
    string Name,
    string? Category,
    string OutputValue,
    string Notes,
    int SortOrder,
    string Aliases,
    IReadOnlyList<string> ParsedAliases);

public sealed record RequirementCatalogueManagerView(
    IReadOnlyList<RequirementPredicateView> Predicates,
    IReadOnlyList<RequirementCrestView> Crests,
    IReadOnlyList<RequirementMethodView> Methods,
    IReadOnlyList<RequirementItemView> Items,
    IReadOnlyList<RequirementCountableView> Countables,
    IReadOnlyList<RequirementSoulView> Souls);

public sealed record RequirementCountableView(
    Guid Id, string Name, string? Category, string OutputValue, string Notes,
    int SortOrder, string Aliases, IReadOnlyList<string> ParsedAliases);

public sealed record RequirementCrestView(
    Guid Id, string Name, string? Category, string OutputValue, string Notes,
    int SortOrder, string Aliases, IReadOnlyList<string> ParsedAliases);

public sealed record RequirementSoulView(
    Guid Id, string Name, string? Category, string OutputValue, string Notes,
    int SortOrder, string Aliases, IReadOnlyList<string> ParsedAliases, SoulIntendedDifficulty IntendedDifficulty);

public sealed record RequirementMethodView(
    Guid Id, string Name, string? Category, string OutputValue, string Notes,
    int SortOrder, string Aliases, IReadOnlyList<string> ParsedAliases);

public sealed record ApplyRequirementPredicate(
    Guid? Id,
    string? Name,
    string? Category,
    string? InputSyntax,
    string? AliasDraft,
    string? OutputSyntax,
    string? Notes);

public sealed record ApplyRequirementItem(
    Guid? Id,
    string? Name,
    string? Category,
    string? AliasDraft,
    string? OutputValue,
    string? Notes);

public sealed record DeleteRequirementPredicate(Guid Id);

public sealed record DeleteRequirementItem(Guid Id);

public sealed record ReorderRequirementPredicate(Guid Id, int TargetIndex);

public sealed record ReorderRequirementItem(Guid Id, int TargetIndex);

public sealed record ApplyRequirementCountable(
    Guid? Id, string? Name, string? Category, string? AliasDraft, string? OutputValue, string? Notes);

public sealed record ApplyRequirementCrest(
    Guid? Id, string? Name, string? Category, string? AliasDraft, string? OutputValue, string? Notes);

public sealed record ApplyRequirementMethod(
    Guid? Id, string? Name, string? Category, string? AliasDraft, string? OutputValue, string? Notes);

public sealed record DeleteRequirementMethod(Guid Id);
public sealed record ReorderRequirementMethod(Guid Id, int TargetIndex);

public sealed record ApplyRequirementSoul(
    Guid? Id, string? Name, string? Category, string? AliasDraft, string? OutputValue, string? Notes,
    SoulIntendedDifficulty IntendedDifficulty);

public sealed record DeleteRequirementCountable(Guid Id);
public sealed record DeleteRequirementCrest(Guid Id);
public sealed record ReorderRequirementCrest(Guid Id, int TargetIndex);
public sealed record DeleteRequirementSoul(Guid Id);
public sealed record ReorderRequirementCountable(Guid Id, int TargetIndex);
public sealed record ReorderRequirementSoul(Guid Id, int TargetIndex);

public enum RequirementCatalogueCommandStatus
{
    Committed,
    ValidationRejected,
    Missing,
    Failed
}

public sealed record RequirementCatalogueCommandOutcome(
    RequirementCatalogueCommandStatus Status,
    IReadOnlyList<RequirementCatalogueValidationIssue> ValidationIssues,
    string? Message = null)
{
    public SilksongRandoLogicManager.Contracts.VocabularyMutationPatch? Shared { get; init; }
    public string? HistoryWarning { get; init; }
    public static RequirementCatalogueCommandOutcome Committed() => new(RequirementCatalogueCommandStatus.Committed, []);
    public static RequirementCatalogueCommandOutcome ValidationRejected(IReadOnlyList<RequirementCatalogueValidationIssue> issues) => new(RequirementCatalogueCommandStatus.ValidationRejected, issues);
    public static RequirementCatalogueCommandOutcome Missing(string message) => new(RequirementCatalogueCommandStatus.Missing, [], message);
    public static RequirementCatalogueCommandOutcome Failed(string message) => new(RequirementCatalogueCommandStatus.Failed, [], message);
}
