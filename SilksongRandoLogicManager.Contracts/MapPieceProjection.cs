using System.Text.Json;
using NetTopologySuite.Geometries;
using Silksong_Rando_Logic_Manager.Services;

namespace SilksongRandoLogicManager.Contracts;

public sealed record MapProjectionPiece(Guid Id, Guid? RoomId, double? Depth, string Outline);

public sealed class MapProjectionObservation
{
    public int Pieces { get; internal set; }
    public int Vertices { get; internal set; }
    public int CandidatePairs { get; internal set; }
    public int Differences { get; internal set; }
    public int Owners { get; internal set; }
}

public static class MapPieceProjection
{
    public static IReadOnlyList<MapRenderProjectionOwner> Project(IReadOnlyList<MapProjectionPiece> pieces,
        MapSvgBounds canvas, MapProjectionObservation? work = null)
    {
        var ordered = pieces.OrderBy(x => x.RoomId is null ? 0 : 1)
            .ThenBy(x => x.Depth ?? double.PositiveInfinity)
            .ThenBy(x => x.Id.ToString("D"), StringComparer.Ordinal).ToArray();
        if (work is not null) work.Pieces = ordered.Length;
        var ranked = ordered.Select(piece => (Piece: piece, Shape: ReadShape(piece.Outline, work))).ToArray();
        var winning = new Dictionary<(Guid? Room, Guid? Piece), List<Geometry>>();
        for (var i = 0; i < ranked.Length; i++)
        {
            var (piece, shape) = ranked[i];
            if (shape.IsEmpty) continue;
            // Broad phase only. Bounds never stand in for a piece or determine a
            // winner. Every earlier piece outranks this one, including its own owner.
            var ahead = new List<Geometry>();
            for (var j = 0; j < i; j++)
            {
                var higher = ranked[j].Shape;
                if (!higher.IsEmpty && shape.EnvelopeInternal.Intersects(higher.EnvelopeInternal))
                {
                    ahead.Add(higher);
                    if (work is not null) work.CandidatePairs++;
                }
            }
            var region = shape;
            if (ahead.Count != 0)
            {
                region = MapPolygonKernel.Subtract(shape, MapPolygonKernel.Union(ahead));
                if (work is not null) work.Differences++;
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
            var region = MapPolygonKernel.Union(parts);
            var b = region.EnvelopeInternal;
            if (!frameBounds.Intersects(b) ||
                (frameBounds.Contains(b) ? region.Area <= 0 : !MapPolygonKernel.HasPositiveAreaIntersection(region, frame)))
                continue;
            // Intersection decides admission only. Let the SVG clip the original
            // winning contours; serializing the intersection would add edge strokes.
            owners.Add(new(key.Room, key.Piece, MapPolygonKernel.Path(region), new(b.MinX, b.MinY, b.MaxX, b.MaxY)));
        }
        if (work is not null) work.Owners = owners.Count;
        return owners;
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
        return MapPolygonKernel.EvenOdd(rings);
    }
}
