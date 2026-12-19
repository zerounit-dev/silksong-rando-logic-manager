using System.Diagnostics;
using System.Text.Json;
using NetTopologySuite.Algorithm;
using NetTopologySuite.Geometries;
using NetTopologySuite.Operation.RelateNG;
using SilksongRandoLogicManager.Contracts;

namespace Silksong_Rando_Logic_Manager.Services;

internal sealed record MapProjectionPiece(Guid Id, Guid? RoomId, double? Depth, string Outline);

internal sealed class MapProjectionObservation
{
    public int Pieces { get; internal set; }
    public int Vertices { get; internal set; }
    public int CandidatePairs { get; internal set; }
    public int Differences { get; internal set; }
    public int Owners { get; internal set; }
    public int MultiInputBlockerUnions { get; internal set; }

    // Non-overlapping elapsed Stopwatch ticks, accumulated only in an observed projection.
    public long OutlineBuildTicks { get; internal set; }
    public long BroadPhaseTicks { get; internal set; }
    public long DisjointGuardTicks { get; internal set; }
    public long MultiInputBlockerUnionTicks { get; internal set; }
    public long SubtractionTicks { get; internal set; }
    public long OwnerMergeTicks { get; internal set; }
    public long CanvasAdmissionTicks { get; internal set; }
    public long PathOutputTicks { get; internal set; }
}

internal static class MapPieceProjection
{
    public static IReadOnlyList<MapRenderProjectionOwner> Project(IReadOnlyList<MapProjectionPiece> pieces,
        MapSvgBounds canvas, MapProjectionObservation? work = null)
    {
        var ordered = pieces.OrderBy(x => x.RoomId is null ? 0 : 1)
            .ThenBy(x => x.Depth ?? double.PositiveInfinity)
            .ThenBy(x => x.Id.ToString("D"), StringComparer.Ordinal).ToArray();
        if (work is not null) work.Pieces = ordered.Length;
        var measureOutlines = work is not null && ordered.Length != 0;
        var outlineStarted = measureOutlines ? Stopwatch.GetTimestamp() : 0;
        var ranked = ordered.Select(piece =>
        {
            var shape = ReadShape(piece.Outline, work);
            return (Piece: piece, Shape: shape, Bounds: shape.EnvelopeInternal);
        }).ToArray();
        if (measureOutlines) work!.OutlineBuildTicks += Stopwatch.GetTimestamp() - outlineStarted;
        var winning = new Dictionary<(Guid? Room, Guid? Piece), List<Geometry>>();
        var ahead = new List<Geometry>();
        for (var i = 0; i < ranked.Length; i++)
        {
            var (piece, shape, bounds) = ranked[i];
            if (shape.IsEmpty) continue;
            // Broad phase only. Bounds never stand in for a piece or determine a
            // winner. Every earlier piece outranks this one, including its own owner.
            var broadStarted = work is not null ? Stopwatch.GetTimestamp() : 0;
            ahead.Clear();
            for (var j = 0; j < i; j++)
            {
                var (_, higher, higherBounds) = ranked[j];
                if (bounds.Intersects(higherBounds))
                {
                    ahead.Add(higher);
                    if (work is not null) work.CandidatePairs++;
                }
            }
            if (work is not null) work.BroadPhaseTicks += Stopwatch.GetTimestamp() - broadStarted;
            var region = shape;
            if (ahead.Count != 0)
            {
                var guardStarted = work is not null ? Stopwatch.GetTimestamp() : 0;
                var omitClipping = CanOmitClipping(shape, ahead);
                if (work is not null) work.DisjointGuardTicks += Stopwatch.GetTimestamp() - guardStarted;
                if (!omitClipping)
                {
                    // The kernel's single-input Union is a passthrough, not a blocker overlay.
                    var measureUnion = work is not null && ahead.Count > 1;
                    var unionStarted = measureUnion ? Stopwatch.GetTimestamp() : 0;
                    var blockers = MapPolygonKernel.Union(ahead);
                    if (measureUnion)
                    {
                        work!.MultiInputBlockerUnionTicks += Stopwatch.GetTimestamp() - unionStarted;
                        work.MultiInputBlockerUnions++;
                    }

                    var subtractStarted = work is not null ? Stopwatch.GetTimestamp() : 0;
                    region = MapPolygonKernel.Subtract(shape, blockers);
                    if (work is not null)
                    {
                        work.SubtractionTicks += Stopwatch.GetTimestamp() - subtractStarted;
                        work.Differences++;
                    }
                }
            }
            if (region.IsEmpty) continue;
            var key = (piece.RoomId, piece.RoomId is null ? (Guid?)piece.Id : null);
            if (!winning.TryGetValue(key, out var parts)) winning[key] = parts = [];
            parts.Add(region);
        }

        // Union only the winning regions. Unioning all room pieces before ranking
        // would incorrectly give a room one depth for all its disconnected pieces.
        var frame = MapPolygonKernel.Frame(canvas.Width, canvas.Height);
        var frameBounds = frame.EnvelopeInternal;
        var owners = new List<MapRenderProjectionOwner>();
        foreach (var (key, parts) in winning.OrderBy(x => x.Key.Room is null ? 1 : 0)
            .ThenBy(x => x.Key.Room ?? x.Key.Piece))
        {
            var mergeStarted = work is not null ? Stopwatch.GetTimestamp() : 0;
            var region = MergeOwner(parts);
            if (work is not null) work.OwnerMergeTicks += Stopwatch.GetTimestamp() - mergeStarted;
            var admissionStarted = work is not null ? Stopwatch.GetTimestamp() : 0;
            var b = region.EnvelopeInternal;
            var offCanvas = !frameBounds.Intersects(b) ||
                (frameBounds.Contains(b) ? region.Area <= 0 : !MapPolygonKernel.HasPositiveAreaIntersection(region, frame));
            if (work is not null) work.CanvasAdmissionTicks += Stopwatch.GetTimestamp() - admissionStarted;
            if (offCanvas) continue;
            // Intersection decides admission only. Let the SVG clip the original
            // winning contours; serializing the intersection would add edge strokes.
            var pathStarted = work is not null ? Stopwatch.GetTimestamp() : 0;
            owners.Add(new(key.Room, key.Piece, MapPolygonKernel.Path(region), new(b.MinX, b.MinY, b.MaxX, b.MaxY)));
            if (work is not null) work.PathOutputTicks += Stopwatch.GetTimestamp() - pathStarted;
        }
        if (work is not null) work.Owners = owners.Count;
        return owners;
    }

    private static bool CanOmitClipping(Geometry shape, List<Geometry> ahead)
    {
        // Don't filter a mixed union by target intersections. A disjoint higher
        // piece can still node another higher edge and change its later cut.
        // Skip the whole no-op only when even the higher union has no
        // interacting inputs. Contacts, including corner contacts, stay in.
        if (shape is not Polygon) return false;
        for (var i = 0; i < ahead.Count; i++)
        {
            if (ahead[i] is not Polygon higher) return false;
            var bounds = higher.EnvelopeInternal;
            for (var j = 0; j < i; j++)
                if (bounds.Intersects(ahead[j].EnvelopeInternal))
                    return false;
            if (!RelateNG.Relate(shape, higher, RelatePredicate.Disjoint())) return false;
        }
        return true;
    }

    private static Geometry MergeOwner(List<Geometry> parts)
    {
        if (parts.Count < 2 || parts.Any(p => p is not Polygon))
            return MapPolygonKernel.Union(parts);

        if (parts.Count == 2)
            return parts[0].EnvelopeInternal.Intersects(parts[1].EnvelopeInternal)
                ? MapPolygonKernel.Union(parts)
                : parts[0].Factory.CreateMultiPolygon([(Polygon)parts[0], (Polygon)parts[1]]);

        var polygons = parts.Select((part, order) => new OwnerFragment((Polygon)part, part.EnvelopeInternal, order)).ToArray();
        return TryMergeSeparated(polygons, xAxis: true)
            ?? TryMergeSeparated(polygons, xAxis: false)
            ?? MapPolygonKernel.Union(parts);
    }

    private readonly record struct OwnerFragment(Polygon Shape, Envelope Bounds, int Order);

    private static Geometry? TryMergeSeparated(OwnerFragment[] parts, bool xAxis)
    {
        double Min(OwnerFragment p) => xAxis ? p.Bounds.MinX : p.Bounds.MinY;
        double Max(OwnerFragment p) => xAxis ? p.Bounds.MaxX : p.Bounds.MaxY;
        Array.Sort(parts, (a, b) => Min(a).CompareTo(Min(b)));

        // Split only at a strict gap. Do not regroup an intersecting cascade:
        // changing its binary overlay order can change rounded cut vertices.
        // The mixed case below only accepts pairs with no interior intersection,
        // so their shared nodes, if any, are already source vertices.
        for (var i = 0; i < parts.Length;)
        {
            var a = parts[i++];
            if (i == parts.Length || Max(a) < Min(parts[i])) continue;
            var b = parts[i++];
            if ((i < parts.Length && Math.Max(Max(a), Max(b)) >= Min(parts[i])) ||
                (a.Bounds.Intersects(b.Bounds) && !RelateNG.Relate(a.Shape, b.Shape, "F********")))
                return null;
        }

        var result = new List<Polygon>(parts.Length);
        for (var i = 0; i < parts.Length;)
        {
            var a = parts[i++];
            if (i < parts.Length && Max(a) >= Min(parts[i]))
            {
                var b = parts[i++];
                if (a.Bounds.Intersects(b.Bounds))
                {
                    var merged = MapPolygonKernel.Union(a.Order < b.Order ? [a.Shape, b.Shape] : [b.Shape, a.Shape]);
                    for (var j = 0; j < merged.NumGeometries; j++)
                        result.Add((Polygon)merged.GetGeometryN(j));
                    continue;
                }
                result.Add(b.Shape);
            }
            result.Add(a.Shape);
        }
        // Path() normalizes this polygon collection just as it did the kernel's
        // MultiPolygon; subpath order does not depend on the sweep direction.
        return parts[0].Shape.Factory.CreateMultiPolygon(result.ToArray());
    }

    private static Geometry ReadShape(string value, MapProjectionObservation? work)
    {
        using var document = JsonDocument.Parse(value);
        var rings = new List<IReadOnlyList<MapOutlinePoint>>();
        foreach (var ring in document.RootElement.EnumerateArray())
        {
            var points = new List<MapOutlinePoint>();
            foreach (var point in ring.EnumerateArray())
            {
                if (point.GetArrayLength() != 2) throw new JsonException("Invalid map outline vertex.");
                points.Add(new(point[0].GetDouble(), point[1].GetDouble()));
                if (work is not null) work.Vertices++;
            }
            rings.Add(points);
        }
        return (rings.Count == 1 ? TryReadSimpleRing(rings[0]) : null) ?? MapPolygonKernel.EvenOdd(rings);
    }

    private static Polygon? TryReadSimpleRing(IReadOnlyList<MapOutlinePoint> ring)
    {
        if (ring.Count < 3) return null;
        var seen = new HashSet<MapOutlinePoint>();
        var closed = new Coordinate[ring.Count + 1];
        for (var i = 0; i < ring.Count; i++)
        {
            var point = ring[i];
            if (!double.IsFinite(point.X) || !double.IsFinite(point.Y) || !seen.Add(point)) return null;
            closed[i] = new(point.X, point.Y);
        }
        closed[^1] = closed[0].Copy();
        // Match the polygonizer's shell direction, keeping the source start.
        if (Orientation.IsCCW(closed)) Array.Reverse(closed);
        var polygon = GeometryFactory.Default.CreatePolygon(closed);
        if (!polygon.IsValid || !(polygon.Area > 0 && double.IsFinite(polygon.Area))) return null;

        // The general fill selects faces using an interior witness. In particular,
        // a very thin ring needn't have a representable interior scan-line point.
        return polygon.InteriorPoint.Coordinate is { } pointInside &&
            RayCrossingCounter.LocatePointInRing(pointInside, closed) == NetTopologySuite.Geometries.Location.Interior
                ? polygon : null;
    }
}
