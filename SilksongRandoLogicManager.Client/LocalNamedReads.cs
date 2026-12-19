using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using SilksongRandoLogicManager.Contracts;

namespace SilksongRandoLogicManager.Client;

// Small JSON controls only. Blazor revives Payload through its byte-array
// converter, not as base64 or an array of JSON numbers.
internal sealed record LocalNamedResult([property: JsonRequired] LocalNamedState? State,
    [property: JsonRequired] bool Conflict, [property: JsonRequired] byte[]? Payload);
internal sealed record LocalNamedState([property: JsonRequired] string StateId,
    [property: JsonRequired] LocalNamedCheckpoint Checkpoint)
{
    internal LocalCacheState Freeze() => StateId is not null && Checkpoint?.Schema is not null
        ? new(StateId, new(Checkpoint.Format, Checkpoint.RunId, Checkpoint.StartedUtc, Checkpoint.ThroughUtc, Checkpoint.Schema,
            Checkpoint.MapGeometryStartedUtc))
        : throw new JsonException("Invalid named local SQLite control.");
}
internal sealed record LocalNamedCheckpoint([property: JsonRequired] int Format, [property: JsonRequired] Guid RunId,
    [property: JsonRequired] DateTime StartedUtc, [property: JsonRequired] DateTime ThroughUtc, [property: JsonRequired] string Schema,
    DateTime? MapGeometryStartedUtc = null);

// Named SQL sources only. Image existence, aliases, scene preparation and map
// assets are deliberately absent: those remain the consuming managed owners'.
internal sealed record LocalVocabularySource<T>(IReadOnlyList<T> Predicates, IReadOnlyList<T> Crests, IReadOnlyList<T> Methods,
    IReadOnlyList<T> Items, IReadOnlyList<T> Countables, IReadOnlyList<T> Souls);
internal sealed record LocalArtworkSource(Guid Id, string ImageSha256);
internal sealed record LocalMapsSource(ImmutableArray<MapDataMap> Maps, ImmutableArray<MapDataZone> Zones,
    ImmutableArray<MapDataPiece> Pieces, ImmutableArray<LocalArtworkSource> Artwork);
internal sealed record LocalRoomHeaderSource(RoomDocumentObservation Observation, RoomRowObservation Row,
    RoomHeaderValues Values, Guid? RoomGroupId, int SortOrder, RoomStatus CompletionStatus,
    RoomSceneImageBaseline SceneImage);
internal sealed record LocalSubroomSource(Guid RoomId, RoomSubroomSnapshot Snapshot);
internal sealed record LocalExplanationSource(Guid RoomId, RoomExplanationSnapshot Snapshot);
internal sealed record LocalTransitionSource(Guid RoomId, RoomTransitionSnapshot Snapshot);
internal sealed record LocalConnectionSource(Guid RoomId, RoomConnectionSnapshot Snapshot);
internal sealed record LocalCheckSource(Guid RoomId, RoomCheckSnapshot Snapshot);
internal sealed record LocalRoomSource(ImmutableArray<LocalRoomHeaderSource> Rooms,
    ImmutableArray<LocalSubroomSource> Subrooms, ImmutableArray<LocalTransitionSource> Transitions,
    ImmutableArray<LocalConnectionSource> Connections, ImmutableArray<LocalCheckSource> Checks,
    ImmutableArray<CatalogueGroup> Groups, ImmutableArray<Guid> RoomOrder, ImmutableArray<Guid> GroupOrder,
    ImmutableArray<LocalExplanationSource> Explanations);
