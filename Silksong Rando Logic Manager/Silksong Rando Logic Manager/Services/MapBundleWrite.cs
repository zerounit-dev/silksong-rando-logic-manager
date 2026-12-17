using Microsoft.EntityFrameworkCore;
using Silksong_Rando_Logic_Manager.Data;

namespace Silksong_Rando_Logic_Manager.Services;

/// <summary>Updates the tracked map facts inside the caller's captured write
/// transaction. File activation and the reliable commit receipt are caller-owned.</summary>
internal static class MapBundleWrite
{
    internal static async Task ReconcileAsync(LogicDbContext db, MapBundle source, Guid? predecessorMap,
        IReadOnlyDictionary<string, Guid> predecessorZones, CancellationToken token)
    {
        using var metadata = db.SuppressAuditMetadata();
        var map = await db.Maps.SingleOrDefaultAsync(token);
        if (map is null)
        {
            map = new Map { Id = predecessorMap ?? Guid.NewGuid() };
            db.Maps.Add(map);
        }
        map.MapWidth = source.Width;
        map.MapHeight = source.Height;
        map.PixelsPerUnit = source.PixelsPerUnit;
        var artwork = await db.MapArtwork.SingleOrDefaultAsync(token);
        if (artwork is null) db.MapArtwork.Add(artwork = new() { Id = map.Id });
        artwork.ImageSha256 = source.ImageHash;

        var zones = (await db.MapZones.ToListAsync(token)).ToDictionary(x => x.InGameId, StringComparer.OrdinalIgnoreCase);
        var pieces = (await db.MapPieces.ToListAsync(token)).ToDictionary(x => x.InGameId, StringComparer.Ordinal);
        var added = new List<MapPiece>();
        foreach (var fromZone in source.Zones)
        {
            if (!zones.Remove(fromZone.Key, out var zone))
            {
                zone = new MapZone { Id = predecessorZones.TryGetValue(fromZone.Key, out var id) ? id : Guid.NewGuid(), MapId = map.Id };
                db.MapZones.Add(zone);
            }
            // Utility spelling is authoritative; the matched GUID remains stable.
            zone.InGameId = fromZone.Key;
            (zone.NativeMinX, zone.NativeMinY, zone.NativeMaxX, zone.NativeMaxY) = Bounds(fromZone.Native);
            (zone.DisplayMinX, zone.DisplayMinY, zone.DisplayMaxX, zone.DisplayMaxY) = Bounds(fromZone.Display);
            foreach (var fromPiece in fromZone.Pieces)
            {
                if (!pieces.Remove(fromPiece.ObjectId, out var piece))
                {
                    piece = new MapPiece { Id = Guid.NewGuid(), InGameId = fromPiece.ObjectId };
                    db.MapPieces.Add(piece);
                    added.Add(piece);
                }
                piece.MapZoneId = zone.Id;
                piece.PieceName = fromPiece.Name;
                (piece.NativeMinX, piece.NativeMinY, piece.NativeMaxX, piece.NativeMaxY) = Bounds(fromPiece.Native);
                (piece.DisplayMinX, piece.DisplayMinY, piece.DisplayMaxX, piece.DisplayMaxY) = Bounds(fromPiece.Display);
                piece.DisplayOutline = fromPiece.Outline;
                piece.IsDisplayed = fromPiece.IsDisplayed;
                piece.DisplayZ = fromPiece.Depth;
                // An existing blank link is authored state too: only truly new
                // object identities participate in exact initialization below.
            }
        }
        db.MapPieces.RemoveRange(pieces.Values);
        await MapLinkService.InitializeExactLinksAsync(db, added, token);
        await db.SaveChangesAsync(token);

        if (zones.Count != 0)
        {
            var removedZones = zones.Values.Select(x => x.Id).ToArray();
            await db.RoomGroups.Where(x => x.ResolvedMapZoneId != null && removedZones.Contains(x.ResolvedMapZoneId.Value))
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.ResolvedMapZoneId, (Guid?)null), token);
            db.MapZones.RemoveRange(zones.Values);
            await db.SaveChangesAsync(token);
        }
        await new LogicReferenceResolver(db).ResolveAsync(token);
    }

    private static (double?, double?, double?, double?) Bounds(MapBundleBounds? rectangle) =>
        rectangle is { } r ? (r.MinX, r.MinY, r.MaxX, r.MaxY) : (null, null, null, null);
}
