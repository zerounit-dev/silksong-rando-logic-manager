using System.Globalization;
using System.Text;
using NetTopologySuite.Algorithm;
using NetTopologySuite.Geometries;
using NetTopologySuite.Operation.Overlay;
using NetTopologySuite.Operation.OverlayNG;
using NetTopologySuite.Operation.Polygonize;

namespace Silksong_Rando_Logic_Manager.Services;

internal readonly record struct MapOutlinePoint(double X, double Y);

/// <summary>Shared polygon operations in original image-relative map units.
/// No grid conversion or coordinate rounding during import or serialization.</summary>
internal static class MapPolygonKernel
{
    private static readonly GeometryFactory Factory = new();

    public static Geometry Frame(double width, double height) =>
        Factory.ToGeometry(new Envelope(0, width, 0, height));

    public static bool HasPositiveAreaIntersection(Geometry shape, Geometry frame) =>
        OverlayNGRobust.Overlay(shape, frame, SpatialFunction.Intersection).Area > 0;

    public static Geometry EvenOdd(IReadOnlyList<IReadOnlyList<MapOutlinePoint>> rings)
    {
        var contours = new Coordinate[rings.Count][];
        var lines = new Geometry[rings.Count];
        for (var i = 0; i < rings.Count; i++)
        {
            var ring = rings[i];
            if (ring.Count < 3 || ring.Any(p => !double.IsFinite(p.X) || !double.IsFinite(p.Y))
                || ring.Distinct().Take(3).Count() != 3)
                throw new ArgumentException("An outline ring needs three distinct finite points.", nameof(rings));

            var closed = ring.Select(p => new Coordinate(p.X, p.Y)).Append(new(ring[0].X, ring[0].Y)).ToArray();
            contours[i] = closed;
            lines[i] = Factory.CreateLineString(closed);
        }

        // Node the complete linework. In particular, a source ring may revisit a
        // vertex without being a simple LinearRing, yet enclose valid odd faces.
        // Test original contours, not noded edge multiplicities, for even–odd fill.
        var polygonizer = new Polygonizer();
        polygonizer.Add(OverlayNGRobust.Union(lines, Factory));
        var odd = new List<Geometry>();
        foreach (var face in polygonizer.GetPolygons())
        {
            var point = face.InteriorPoint.Coordinate;
            var fill = false;
            foreach (var ring in contours)
                if (RayCrossingCounter.LocatePointInRing(point, ring) == NetTopologySuite.Geometries.Location.Interior) fill = !fill;
            if (fill) odd.Add(face);
        }
        return Union(odd);
    }

    public static Geometry Union(IReadOnlyList<Geometry> regions) => regions.Count switch
    {
        0 => Factory.CreatePolygon(),
        1 => regions[0],
        _ => OverlayNGRobust.Union(regions, Factory)
    };

    public static Geometry Subtract(Geometry region, Geometry obscured)
    {
        if (obscured.IsEmpty) return region;
        var difference = OverlayNGRobust.Overlay(region, obscured, SpatialFunction.Difference);
        // Only two-dimensional winning regions contribute to fill/stroke/hits.
        return difference is IPolygonal ? difference : Union(Polygons(difference).Cast<Geometry>().ToArray());
    }

    public static string Path(Geometry input)
    {
        var normalized = input.Normalized();
        var path = new StringBuilder();
        foreach (var polygon in Polygons(normalized))
        {
            Append(polygon.ExteriorRing.Coordinates);
            for (var i = 0; i < polygon.NumInteriorRings; i++) Append(polygon.GetInteriorRingN(i).Coordinates);
        }
        return path.ToString();

        void Append(Coordinate[] closed)
        {
            for (var i = 0; i < closed.Length - 1; i++)
            {
                path.Append(i == 0 ? 'M' : 'L');
                path.Append(closed[i].X.ToString("G17", CultureInfo.InvariantCulture));
                path.Append(' ');
                path.Append(closed[i].Y.ToString("G17", CultureInfo.InvariantCulture));
            }
            path.Append('Z');
        }
    }

    private static IEnumerable<Polygon> Polygons(Geometry g)
    {
        if (g is Polygon p)
        {
            if (!p.IsEmpty) yield return p;
        }
        else if (g is GeometryCollection collection)
        {
            for (var i = 0; i < collection.NumGeometries; i++)
            foreach (var child in Polygons(collection.GetGeometryN(i)))
                yield return child;
        }
    }
}
