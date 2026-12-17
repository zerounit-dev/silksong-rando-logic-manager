namespace Silksong_Rando_Logic_Manager.Data;

public sealed class Map
{
    public Guid Id { get; set; }
    public double MapWidth { get; set; }
    public double MapHeight { get; set; }
    public double PixelsPerUnit { get; set; }
    public ICollection<MapZone> Zones { get; } = new List<MapZone>();
}
