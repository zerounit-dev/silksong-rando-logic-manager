using Microsoft.Data.Sqlite;
using SilksongRandoLogicManager.Contracts;

namespace Silksong_Rando_Logic_Manager.Services;

/// <summary>Process-lifetime identity log, accessed ONLY under publication admission.
/// No row bodies, timers, durable history, counter or synthetic clock.</summary>
internal sealed class LogicCacheHistory
{
    private sealed record Entry(DateTime ChangedUtc, bool Deleted);
    private readonly Dictionary<(LogicCacheTable Table, string Key), Entry> latest = [];
    private readonly MapGeometryPreparation? geometry;
    private LogicCacheCheckpoint checkpoint;
    internal LogicCacheSql.SchemaManifest Schema { get; }
    internal AppliedCompletionIndex Completion { get; }
    internal LogicCacheCheckpoint Checkpoint => geometry?.Current is { } current
        ? checkpoint with { MapGeometryStartedUtc = current.Version.StartedUtc } : checkpoint;

    internal LogicCacheHistory(LogicCacheSql.SchemaManifest schema, AppliedCompletionIndex completion,
        MapGeometryPreparation? geometry = null)
    {
        Schema = schema;
        Completion = completion;
        var started = DateTime.UtcNow;
        checkpoint = new(1, Guid.NewGuid(), started, started, LogicCacheSql.Fingerprint(schema));
        this.geometry = geometry;
        if (geometry is not null) geometry.Register(geometry.Reserve(checkpoint.RunId));
    }

    internal async Task<bool> GeometryAffectedAsync(Data.LogicDbContext db,
        IReadOnlyList<LogicChangeCapture.Change> final, CancellationToken token) =>
        geometry is { CoverageLost: false } && await MapGeometryChanges.AffectsAsync(db, final, token);

    internal MapGeometryPreparation.Registration? ReserveGeometry() =>
        geometry is { CoverageLost: false } owner ? owner.Reserve(checkpoint.RunId) : null;
    internal void InvalidateUncertainGeometry() => geometry?.LoseCoverage();

    internal void PublishCommitted(IReadOnlyList<LogicChangeCapture.Change> changes,
        AppliedCompletionIndex.Pending completion, MapGeometryPreparation.Registration? preparedGeometry)
    {
        try
        {
            completion.PublishCommitted();
            if (changes.Count == 0) return;
            var now = DateTime.UtcNow;
            foreach (var change in changes)
                latest[(change.Table, change.Key)] = new(now, change.After is null);
            checkpoint = checkpoint with { ThroughUtc = now };
        }
        catch
        {
            // A committed write with failed cache publication must neither
            // certify the old contour nor expose a new stamp with incomplete
            // patch coverage. The original reliable receipt still stands.
            if (preparedGeometry is not null) InvalidateUncertainGeometry();
            throw;
        }
        if (preparedGeometry is not null) geometry!.Register(preparedGeometry);
    }

    internal async Task<LogicCacheChanges> ReadAsync(SqliteConnection connection,
        SqliteTransaction transaction, LogicCacheCheckpoint? known, CancellationToken token)
    {
        var through = Checkpoint;
        if (known is null || known.Format != through.Format || known.RunId != through.RunId
            || known.Schema != through.Schema || known.StartedUtc != through.StartedUtc
            || known.ThroughUtc < through.StartedUtc || known.ThroughUtc > through.ThroughUtc)
            return new(known, through, true, []);
        var patches = new List<LogicCacheTablePatch>();
        // Inclusive UTC boundary deliberately repeats same-time identities. Read
        // actual current complete rows under the same admission as the log snapshot.
        foreach (var group in latest.Where(x => x.Value.ChangedUtc >= known.ThroughUtc)
            .GroupBy(x => x.Key.Table).OrderBy(x => x.Key))
        {
            var columns = Schema.Tables.Single(x => x.Name == LogicCacheSql.Name(group.Key)).Columns;
            patches.Add(await LogicCacheSql.ReadPatchAsync(connection, transaction, group.Key, columns,
                group.Select(x => x.Key.Key).Order(StringComparer.Ordinal).ToArray(), token));
        }
        return new(known, through, false, patches.AsReadOnly());
    }
}
