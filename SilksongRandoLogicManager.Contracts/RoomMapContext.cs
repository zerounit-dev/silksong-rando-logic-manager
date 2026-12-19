using Silksong_Rando_Logic_Manager.Services;

namespace SilksongRandoLogicManager.Contracts;

public enum RoomMapContextState { NoImportedMap, UnusableGeometry, Ready, LoadingGeometry }
public sealed record RoomMapContextView(Guid RoomId, RoomMapContextState State, AreaMapSurfaceView? Surface)
{
    public bool MatchesRoom(Guid room) =>
        RoomId == room && (Surface is null || Surface.Context.CurrentRoomId == room && Surface.Context.IsRoomContext) &&
        (State switch
        {
            RoomMapContextState.NoImportedMap => Surface is null,
            RoomMapContextState.UnusableGeometry => Surface?.Overlay is null,
            RoomMapContextState.LoadingGeometry => Surface is { Overlay: null },
            RoomMapContextState.Ready => Surface?.Overlay is not null,
            _ => false
        });
}
