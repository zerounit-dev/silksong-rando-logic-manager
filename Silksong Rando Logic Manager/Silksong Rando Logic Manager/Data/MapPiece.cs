namespace Silksong_Rando_Logic_Manager.Data;

public sealed class MapPiece
{
    public Guid Id { get; set; }
    public Guid MapZoneId { get; set; }
    public string InGameId { get; set; } = string.Empty;
    public string PieceName { get; set; } = string.Empty;
    public double? NativeMinX { get; set; }
    public double? NativeMinY { get; set; }
    public double? NativeMaxX { get; set; }
    public double? NativeMaxY { get; set; }
    public double? DisplayMinX { get; set; }
    public double? DisplayMinY { get; set; }
    public double? DisplayMaxX { get; set; }
    public double? DisplayMaxY { get; set; }
    public string? DisplayOutline { get; set; }
    public bool IsDisplayed { get; set; }
    public double? DisplayZ { get; set; }
    public string? RoomReferenceText { get; set; }
    public Guid? ResolvedRoomId { get; set; }
    public MapZone? MapZone { get; set; }
    public Room? ResolvedRoom { get; set; }
}
