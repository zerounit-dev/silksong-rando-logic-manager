using System.Diagnostics.CodeAnalysis;
using System.Collections.Immutable;
using System.Text.Json;
using SilksongRandoLogicManager.Contracts;

namespace SilksongRandoLogicManager.Client;

// Invocation-private decoded inputs. Freeze methods alone publish durable leaves.
internal sealed record LocalCatalogueReply(LocalCacheState State, LocalCatalogueInventory[] Inventory,
    LocalCatalogueRoom[] Rooms, LocalCatalogueGroup[] Groups, LocalVocabularySource<LocalCatalogueDefinition> Vocabulary,
    ImmutableArray<FishingGroupName> FishingGroups);

internal sealed record LocalCatalogueInventory(Guid Id, long CacheFlagTicks, int CompletionStatus);
internal sealed record LocalCatalogueObservation(Guid RoomId, DateTime CacheFlagUtc)
{
    internal RoomDocumentObservation Freeze() => new(RoomId, CacheFlagUtc);
}
internal record LocalCatalogueIdentity(Guid EntityId, bool IsArchived)
{
    internal RoomLookupIdentity Freeze() => new(EntityId, IsArchived);
}
internal sealed record LocalCatalogueRoomText(string FriendlyName, string ReferenceId, string? InGameId)
{
    internal RoomLookupText Freeze() => new(FriendlyName, ReferenceId, InGameId);
}
internal sealed record LocalCatalogueImage(bool UseSceneImage, bool UseUploadedSceneImage, bool Stale, double? PixelsPerUnitX, double? PixelsPerUnitY)
{
    internal RoomImageIndicatorFacts Freeze() => new(UseSceneImage, UseUploadedSceneImage, Stale, PixelsPerUnitX, PixelsPerUnitY);
}
internal sealed record LocalCatalogueRoom(LocalCatalogueObservation Observation, LocalCatalogueIdentity Identity,
    LocalCatalogueRoomText Values, Guid? RoomGroupId, int SortOrder, int CompletionStatus, LocalCatalogueImage SceneImage)
{
    internal List<LocalCatalogueTransition> Transitions { get; } = [];
    internal List<LocalCatalogueConnection> Connections { get; } = [];
    internal List<LocalCatalogueCheck> Checks { get; } = [];
}
internal abstract record LocalCatalogueChild(Guid EntityId, bool IsArchived, string? Requirements) : LocalCatalogueIdentity(EntityId, IsArchived);
internal sealed record LocalCatalogueTransition(Guid EntityId, bool IsArchived, string Alias, string? DestinationRoomReferenceText,
    string? DestinationTransitionAliasText, Guid? ResolvedDestinationRoomId, Guid? ResolvedDestinationTransitionId,
    string? Requirements) : LocalCatalogueChild(EntityId, IsArchived, Requirements)
{
    internal TransitionLookupFacts FreezeFacts() => new(Freeze(), new(Alias, DestinationRoomReferenceText, DestinationTransitionAliasText),
        ResolvedDestinationRoomId, ResolvedDestinationTransitionId);
}
internal sealed record LocalCatalogueConnection(Guid EntityId, bool IsArchived, string? Requirements) : LocalCatalogueChild(EntityId, IsArchived, Requirements);
internal sealed record LocalCatalogueCheck(Guid EntityId, bool IsArchived, string FriendlyName, string? Requirements) : LocalCatalogueChild(EntityId, IsArchived, Requirements)
{
    internal CheckLookupFacts FreezeFacts() => new(Freeze(), new(FriendlyName));
}
internal sealed record LocalCatalogueGroup(Guid Id, string FriendlyName, int SortOrder, string? ZoneReferenceText,
    Guid? ResolvedMapZoneId, bool IsVirtual, DateTime UpdatedUtc)
{
    internal CatalogueGroup Freeze() => new(Id, FriendlyName, SortOrder, ZoneReferenceText, ResolvedMapZoneId, IsVirtual, UpdatedUtc);
}
internal readonly record struct LocalCatalogueDefinition(Guid Id, string Name, string? Category, int SortOrder, string Aliases,
    string? InputSyntax, string Output, string Notes, SoulIntendedDifficulty? IntendedDifficulty)
{
    internal VocabularyDefinition Freeze() => new(Id, Name, Category, SortOrder, Aliases, InputSyntax, Output, Notes)
        { IntendedDifficulty = IntendedDifficulty };
}

// Fixed-layout presence and scalar conversion precede Observe. These semantic
// checks still follow the admitted header, as in the typed catalogue receiver.
internal static class LocalCatalogueValidation
{
    internal static void Require([DoesNotReturnIf(false)] bool valid) { if (!valid) throw new JsonException("Invalid named local SQLite result."); }
    internal static RoomStatus Status(int value) => value switch
    {
        0 => RoomStatus.Neutral, 1 => RoomStatus.Success, 2 => RoomStatus.Warning, 3 => RoomStatus.Danger,
        _ => throw new JsonException("Invalid stored completion.")
    };
    private static void Unique(HashSet<Guid> ids, Guid id) => Require(id != Guid.Empty && ids.Add(id));
    private static void Child(HashSet<Guid> ids, LocalCatalogueChild child)
    {
        Unique(ids, child.EntityId);
        Require(child.IsArchived ? child.Requirements is null : child.Requirements is not null);
    }
    internal static void Success(LocalCatalogueReply value)
    {
        var selected = new HashSet<Guid>();
        var transitions = new HashSet<Guid>();
        var connections = new HashSet<Guid>();
        var checks = new HashSet<Guid>();
        foreach (var row in value.Rooms)
        {
            Unique(selected, row.Observation.RoomId);
            Require(row.Identity.EntityId == row.Observation.RoomId);
            _ = Status(row.CompletionStatus);
            foreach (var child in row.Transitions) Child(transitions, child);
            foreach (var child in row.Connections) Child(connections, child);
            foreach (var child in row.Checks) Child(checks, child);
        }
        var ids = new HashSet<Guid>();
        foreach (var row in value.Groups) Unique(ids, row.Id);
        var vocabulary = value.Vocabulary;
        void Definitions(IReadOnlyList<LocalCatalogueDefinition> rows, bool predicate = false)
        {
            ids.Clear();
            foreach (var row in rows)
            {
                Unique(ids, row.Id);
                Require(predicate ? row.InputSyntax is not null : row.InputSyntax is null);
            }
        }
        Definitions(vocabulary.Predicates, true); Definitions(vocabulary.Crests); Definitions(vocabulary.Methods);
        Definitions(vocabulary.Items); Definitions(vocabulary.Countables); Definitions(vocabulary.Souls);
    }
}
