using Silksong_Rando_Logic_Manager.Services;

namespace SilksongRandoLogicManager.Contracts;

public static class MapContextSelection
{
    public static MapSvgBounds? Bounds(double? minX, double? minY, double? maxX, double? maxY) =>
        minX is { } x && minY is { } y && maxX is { } right && maxY is { } top
        && double.IsFinite(x) && double.IsFinite(y) && double.IsFinite(right) && double.IsFinite(top)
        && right > x && top > y && double.IsFinite(right - x) && double.IsFinite(top - y)
        ? new(x, y, right - x, top - y) : null;

    public static MapSvgBounds? MapBounds(MapDataMap map) => Bounds(0, 0, map.Width, map.Height);
    public static MapSvgBounds? ZoneBounds(MapDataZone zone) => Bounds(zone.MinX, zone.MinY, zone.MaxX, zone.MaxY);
    public static MapSvgBounds ProjectZone(MapSvgBounds zone, MapSvgBounds map) =>
        new(zone.X, map.Y + map.Y + map.Height - (zone.Y + zone.Height), zone.Width, zone.Height);
}
