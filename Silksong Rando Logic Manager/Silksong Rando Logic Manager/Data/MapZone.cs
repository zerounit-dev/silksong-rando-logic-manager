namespace Silksong_Rando_Logic_Manager.Data;

public sealed class MapZone
{
    public Guid Id { get; set; }
    public Guid MapId { get; set; }
    public string InGameId { get; set; } = string.Empty;
    public double? NativeMinX { get; set; }
    public double? NativeMinY { get; set; }
    public double? NativeMaxX { get; set; }
    public double? NativeMaxY { get; set; }
    public double? DisplayMinX { get; set; }
    public double? DisplayMinY { get; set; }
    public double? DisplayMaxX { get; set; }
    public double? DisplayMaxY { get; set; }
    public Map? Map { get; set; }
    public ICollection<MapPiece> Pieces { get; } = new List<MapPiece>();
}
