using Microsoft.EntityFrameworkCore;
using Silksong_Rando_Logic_Manager.Data;
using Silksong_Rando_Logic_Manager.Data.Migrations;

namespace Silksong_Rando_Logic_Manager.Services;

internal static class MapCutoverIdentities
{
    internal sealed record Pending(Guid? MapId, IReadOnlyDictionary<string, Guid> Zones, bool Exists);
    private sealed record Row(Guid Id, Guid? MapId, string? ZoneKey);

    private static async Task<bool> ExistsAsync(LogicDbContext db, CancellationToken token) =>
        await db.Database.SqlQueryRaw<string>($"""
            SELECT name AS "Value" FROM sqlite_schema WHERE type = 'table' AND name = '{BakeAreaMap.IdentityTable}'
            """).AnyAsync(token);

    internal static async Task<Pending> ReadAsync(LogicDbContext db, CancellationToken token)
    {
        var exists = await ExistsAsync(db, token);
        var zones = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
        if (!exists) return new(null, zones, false);
        var rows = await db.Database.SqlQueryRaw<Row>($"""
            SELECT "Id","MapId","ZoneKey" FROM "{BakeAreaMap.IdentityTable}"
            """).ToListAsync(token);
        var maps = rows.Where(x => x.MapId is null).Select(x => x.Id).ToArray();
        if (maps.Length > 1)
            throw new MapBundleValidationException("This database had multiple maps. The bundle was not installed and the old identities were preserved. Room editing is still available. Contact the maintainer to choose which legacy map to carry forward before retrying.");
        var mapId = maps.Length == 1 ? (Guid?)maps[0] : null;
        foreach (var candidates in rows.Where(x => x.MapId is not null && x.MapId == mapId && x.ZoneKey is not null)
                     .GroupBy(x => x.ZoneKey!, StringComparer.OrdinalIgnoreCase))
            if (candidates.Count() == 1) zones.Add(candidates.Key, candidates.Single().Id);
        return new(mapId, zones, true);
    }

    internal static async Task<IReadOnlyList<Guid>> ReservedIdsAsync(LogicDbContext db, CancellationToken token)
    {
        if (!await ExistsAsync(db, token)) return [];
        return await db.Database.SqlQueryRaw<Guid>($"""
            SELECT "Id" AS "Value" FROM "{BakeAreaMap.IdentityTable}"
            """).ToListAsync(token);
    }

    internal static async Task ConsumeAsync(LogicDbContext db, CancellationToken token) =>
        await db.Database.ExecuteSqlRawAsync($"DROP TABLE \"{BakeAreaMap.IdentityTable}\"", token);
}
