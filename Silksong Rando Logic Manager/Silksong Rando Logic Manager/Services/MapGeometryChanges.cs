using Microsoft.EntityFrameworkCore;
using Silksong_Rando_Logic_Manager.Data;
using SilksongRandoLogicManager.Contracts;

namespace Silksong_Rando_Logic_Manager.Services;

/// <summary>Projection relevance from the frozen transaction, not from the
/// initiating command or from a read of all installed map pieces.</summary>
internal static class MapGeometryChanges
{
    internal static async Task<bool> AffectsAsync(LogicDbContext db,
        IReadOnlyList<LogicChangeCapture.Change> changes, CancellationToken token)
    {
        var roomLifecycle = new Dictionary<Guid, (bool Before, bool After)>();
        foreach (var change in changes)
        {
            if (change.Table == LogicCacheTable.Maps &&
                (change.Before is null || change.After is null ||
                    Different(change, "MapWidth") || Different(change, "MapHeight")))
                return true;
            if (change.Table == LogicCacheTable.MapArtwork &&
                UsableArtworkIdentity(Cell(change, change.Before, "ImageSha256")?.Value) !=
                UsableArtworkIdentity(Cell(change, change.After, "ImageSha256")?.Value))
                return true;
            if (change.Table != LogicCacheTable.Rooms) continue;
            var before = Active(change, change.Before);
            var after = Active(change, change.After);
            if (before != after) roomLifecycle.Add(Guid.Parse(change.Key), (before, after));
        }

        var linkChanges = new List<(Guid Piece, Guid? Before, Guid? After)>();
        foreach (var change in changes)
        {
            // MapZones.MapId is constrained to the sole map. Zone membership and
            // display rectangles affect context only, not these global paths.
            if (change.Table != LogicCacheTable.MapPieces) continue;
            var before = Eligible(change, change.Before);
            var after = Eligible(change, change.After);
            if (before != after) return true;
            if (!before) continue;
            if (Different(change, "DisplayZ") || Different(change, "DisplayOutline")) return true;
            var oldOwner = Link(change, change.Before);
            var newOwner = Link(change, change.After);
            if (oldOwner != newOwner || oldOwner is { } id && roomLifecycle.ContainsKey(id))
                linkChanges.Add((Guid.Parse(change.Key), oldOwner, newOwner));
        }

        // Read only changed raw-link endpoints whose lifecycle was NOT captured;
        // their committed-before state equals their frozen after state. Batch to
        // keep large resolver updates from becoming per-piece database lookups.
        if (linkChanges.Count != 0)
        {
            var ids = linkChanges.SelectMany(x => new[] { x.Before, x.After }).OfType<Guid>()
                .Distinct().Where(id => !roomLifecycle.ContainsKey(id)).ToArray();
            Guid[] active = ids.Length == 0 ? [] : await db.Rooms.AsNoTracking()
                .Where(x => ids.Contains(x.Id) && !x.IsArchived).Select(x => x.Id).ToArrayAsync(token);
            var activeIds = active.ToHashSet();
            Guid? Effective(Guid? link, bool after) => link is { } id &&
                (roomLifecycle.TryGetValue(id, out var pair) ? after ? pair.After : pair.Before : activeIds.Contains(id))
                ? id : null;
            if (linkChanges.Any(x => Effective(x.Before, false) != Effective(x.After, true))) return true;
        }

        // Remaining transitions can affect unchanged pieces. The final FK probe
        // uses IX_MapPieces_ResolvedRoomId; any disappearing/relinked eligible
        // piece whose effective owner changed was covered by the before/after
        // comparisons above. No reads occur for ordinary non-lifecycle Room edits.
        if (roomLifecycle.Count == 0) return false;
        var owners = roomLifecycle.Keys.ToArray();
        var examined = linkChanges.Select(x => x.Piece).ToArray();
        var untouched = db.MapPieces.AsNoTracking().Where(x => x.ResolvedRoomId != null
            && owners.Contains(x.ResolvedRoomId.Value) && x.IsDisplayed && x.DisplayOutline != null);
        if (examined.Length != 0) untouched = untouched.Where(x => !examined.Contains(x.Id));
        return await untouched.AnyAsync(token);
    }

    internal static bool UsableArtworkIdentity(string? hash) =>
        hash is { Length: 64 } && hash.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static bool Active(LogicChangeCapture.Change change, LogicCacheRow? row) =>
        row is not null && Cell(change, row, "IsArchived")?.Value == "0";

    private static bool Eligible(LogicChangeCapture.Change change, LogicCacheRow? row) =>
        Cell(change, row, "IsDisplayed")?.Value == "1" && Cell(change, row, "DisplayOutline")?.Value is not null;

    private static Guid? Link(LogicChangeCapture.Change change, LogicCacheRow? row) =>
        Cell(change, row, "ResolvedRoomId")?.Value is { } value ? Guid.Parse(value) : null;

    private static bool Different(LogicChangeCapture.Change change, string column) =>
        Cell(change, change.Before, column) != Cell(change, change.After, column);

    private static LogicCacheCell? Cell(LogicChangeCapture.Change change, LogicCacheRow? row, string column)
    {
        if (row is null) return null;
        for (var i = 0; i < change.Columns.Count; i++)
            if (change.Columns[i] == column) return row.Values[i];
        throw new InvalidOperationException($"Missing captured geometry-relevance column {column}.");
    }
}
