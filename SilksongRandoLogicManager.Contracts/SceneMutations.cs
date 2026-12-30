namespace Silksong_Rando_Logic_Manager.Services;

// Proposed persisted values only. No scene objects or classification evidence cross Apply.
public sealed record SceneMetadata(string? InGameId, double? X, double? Y, double? Z,
    double? LocalX, double? LocalY, double? LocalZ);
public sealed record SceneInitialAnnotation(double? X, double? Y, bool Enabled);
public sealed record SceneDestinationText(string? RoomReference, bool NewTargetRoom, string? TransitionAlias);
public sealed record SceneTransitionCreate(string FriendlyName, SceneMetadata Metadata,
    SceneInitialAnnotation Annotation, string Requirements, SceneDestinationText Destination);
public sealed record SceneTransitionUpdate(Guid Id, SceneMetadata Metadata);
public sealed record SceneCheckCreate(string FriendlyName, SceneMetadata Metadata,
    SceneInitialAnnotation Annotation, string Requirements, string Notes, string? LocationType)
{
    public string? Soul { get; init; }
}
public sealed record SceneCheckUpdate(Guid Id, SceneMetadata Metadata);
public sealed record SceneEnemySoulChange(string? Original, string? Submitted);
public sealed record SceneEnemyUpdate(Guid Id, SceneMetadata Metadata, string Requirements, string Notes)
{
    public SceneEnemySoulChange? SoulChange { get; init; }
}
public enum SceneMutationFamily { Transition, Check, Enemy, Fishing }
public sealed record SceneArchiveMutation(Guid Id, SceneMutationFamily Family);
public enum SceneBoundsMutationKind { Initialize, Replace }
public sealed record SceneBoundsObservation(double MinX, double MinY, double? MaxX, double? MaxY);
public sealed record SceneBoundsMutation(SceneBoundsMutationKind Kind, SceneBoundsObservation Original, double MaxX, double MaxY);
public sealed record SceneRoomIntent(Guid? ExistingId, string? NewFriendlyName, string? NewInGameId);
public sealed record SceneDestinationRoom(Guid Id, string? InGameId, string ReferenceId);
public sealed record SceneDestinationTransition(Guid Id, Guid RoomId, string? InGameId, string Alias);
public sealed record SceneDestinationObservation(IReadOnlyList<string> Keys, IReadOnlyList<SceneDestinationRoom> Rooms,
    IReadOnlyList<SceneDestinationTransition> Transitions, string Fingerprint);
public sealed record SceneFishingFrame(double X, double Y, double Width, double Height)
{
    public const double MinimumHeight = 6;
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsUsable => double.IsFinite(X) && double.IsFinite(Y) && double.IsFinite(Width) && double.IsFinite(Height) &&
        Width > 0 && Height >= MinimumHeight && double.IsFinite(X + Width) && X + Width > X &&
        double.IsFinite(Y + Height) && Y + Height > Y;
}
public sealed record SceneFishingNewSubroom(string FriendlyName, string ReferenceId, SceneFishingFrame Frame);
public sealed record SceneFishingGroupCreate(string SourceKey, string FriendlyName, string Requirements, string? FishingGroup);
public sealed record SceneFishingGroupLabelChange(string? Original, string? Submitted);
public sealed record SceneFishingGroupMatch(Guid CheckId, string SourceKey, SceneFishingGroupLabelChange? LabelChange);
public sealed record SceneFishingPoolMutation(Guid? ExistingSubroomId, SceneFishingNewSubroom? NewSubroom,
    IReadOnlyList<SceneFishingGroupCreate> Creates, IReadOnlyList<SceneFishingGroupMatch> Matches)
{
    // Creates attached to an existing subroom use the verified pool frame,
    // not that subroom's geometry. A New subroom already carries this frame.
    public SceneFishingFrame? ExistingAttachmentPoolFrame { get; init; }
}
public sealed record SceneApplyRequest(string SceneName, string Fingerprint, SceneRoomIntent Target,
    IReadOnlyList<string> DestinationKeys, string DestinationFingerprint,
    IReadOnlyList<SceneTransitionCreate> TransitionCreates, IReadOnlyList<SceneTransitionUpdate> TransitionUpdates,
    IReadOnlyList<SceneCheckCreate> CheckCreates, IReadOnlyList<SceneCheckUpdate> CheckUpdates,
    IReadOnlyList<SceneEnemyUpdate> EnemyUpdates, IReadOnlyList<SceneArchiveMutation> Archives, SceneBoundsMutation? Bounds)
{
    public IReadOnlyList<SceneFishingPoolMutation> FishingPools { get; init; } = [];
    public string? FishingFingerprint { get; init; }
}
