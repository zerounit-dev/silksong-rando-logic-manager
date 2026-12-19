using SilksongRandoLogicManager.Contracts;
using System.Text.Json.Serialization;

namespace Silksong_Rando_Logic_Manager.Services;

// Pure presentation contracts shared by the retained server renderer and V3.
public enum AppliedRoomStatus { Neutral, Success, Warning, Danger }
public sealed record MapSvgBounds(double X, double Y, double Width, double Height);
public sealed record MapRenderProjectionBounds(double MinX, double MinY, double MaxX, double MaxY);
public sealed record MapRenderProjectionOwner(Guid? ActiveResolvedRoomId, Guid? UnlinkedPieceId, string SvgPathData, MapRenderProjectionBounds Bounds)
{
    [JsonIgnore] public bool IsLinked => ActiveResolvedRoomId is not null;
}
public sealed record GlobalAreaMapGeometryView(Guid MapId, MapSvgBounds MapBounds, IReadOnlyList<MapRenderProjectionOwner> Owners);
public sealed record PreparedMapGeometry(MapGeometryVersion Version, GlobalAreaMapGeometryView Geometry);
public sealed record AreaMapOwnerDecoration(Guid? RoomId, Guid? MapPieceId, string Label, AppliedRoomStatus Status);
public sealed record AreaMapDecorationView(IReadOnlyDictionary<Guid, AreaMapOwnerDecoration> Linked,
    IReadOnlyDictionary<Guid, AreaMapOwnerDecoration> Unlinked);
public sealed record AreaMapHostContextView(string SvgId, string ViewportKey, MapSvgBounds InitialBounds, Guid? CurrentRoomId, bool IsRoomContext);
public sealed record AreaMapOverlayView(GlobalAreaMapGeometryView Geometry, AreaMapDecorationView Decoration);
public sealed record AreaMapSurfaceView(MapSvgBounds MapBounds, string ImageSha256, AreaMapHostContextView Context, AreaMapOverlayView? Overlay);
public sealed record AppliedRoomStatusInputs(
    IReadOnlyList<AppliedRoomStatusCalculation.StatusRoom> Rooms,
    IReadOnlyList<AppliedRoomStatusCalculation.StatusSubroom> Subrooms,
    IReadOnlyList<AppliedRoomStatusCalculation.StatusTransition> Transitions,
    IReadOnlyList<AppliedRoomStatusCalculation.StatusConnection> Connections,
    IReadOnlyList<AppliedRoomStatusCalculation.StatusCheck> Checks);
public enum LandingAreaMapState { NoImportedMap, UnusableGeometry, Ready, LoadingGeometry }
public sealed record LandingAreaMapView(LandingAreaMapState State, AreaMapSurfaceView? Surface);
public sealed record LandingLinkRow(Guid MapPieceId, string ZoneInGameId, string PieceName, string ObjectId, string? RoomReferenceText, string? ResolutionStatus, string? LinkedRoomFriendlyName);
public sealed record LandingLinks(IReadOnlyList<LandingLinkRow> Rows, IReadOnlyList<string> RoomReferences);
public sealed record LandingLinkDraft(Guid MapPieceId, string? RoomReferenceText);
public sealed record ApplyLandingLinks(IReadOnlyList<LandingLinkDraft> Drafts);
public sealed record LandingCommit(bool Committed, int? MergedCount = null, SharedMutationSegment? Shared = null)
{
    public string? HistoryWarning { get; init; }
}
