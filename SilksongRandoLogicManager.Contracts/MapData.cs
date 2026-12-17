namespace SilksongRandoLogicManager.Contracts;

// Persisted/imported facts, not a server-prepared display or room replica.
public sealed record MapDataSnapshot(IReadOnlyList<MapDataMap> Maps, IReadOnlyList<MapDataZone> Zones,
    IReadOnlyList<MapDataPiece> Pieces);
public sealed record MapDataMap(Guid Id, double Width, double Height, double PixelsPerUnit, string? ImageSha256);
public sealed record MapDataZone(Guid Id, Guid MapId, string InGameId, double? MinX, double? MinY, double? MaxX, double? MaxY);
public sealed record MapDataPiece(Guid Id, Guid MapZoneId, string ObjectId, string PieceName,
    double? MinX, double? MinY, double? MaxX, double? MaxY, double? Z, bool IsDisplayed, string? Outline,
    string? RoomReferenceText, Guid? ResolvedRoomId);
