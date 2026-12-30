using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using SilksongRandoLogicManager.Contracts;

namespace Silksong_Rando_Logic_Manager.Services;

internal sealed partial class RecordHistoryStore
{
    private const string ExplanationTable = nameof(LogicCacheTable.RequirementExplanations);
    private const string PieceTable = nameof(LogicCacheTable.MapPieces);
    private const string SoulTable = nameof(LogicCacheTable.RequirementSouls);
    private const string SoulDifficultyColumn = "IntendedDifficulty";
    private const string SoulDifficultyDdl = "\"" + SoulDifficultyColumn + "\" INTEGER";
    private const string CheckTable = nameof(LogicCacheTable.CheckLocations);
    private const string CheckSoulDdl = "\"Soul\" TEXT";
    private const string CheckReelbugGroupDdl = "\"ReelbugGroup\" TEXT";
    private const string ReelbugGroupsTable = nameof(LogicCacheTable.ReelbugGroups);
    private const string PriorFishingGroupsTable = "FishingGroups";
    private const string FishingOutputDdl = "\"OutputValue\" TEXT";
    private const string FishingCommentDdl = "\"Comment\" TEXT";
    private bool preservePriorMapMirrors;

    private enum PriorFishing { None, Name, Output, Comment }
    private sealed record MirrorUpgrade(IReadOnlyDictionary<string, string> Predecessor,
        bool AllColumn = false, bool AddPieces = false, bool AddExplanations = false, bool AddSoulDifficulty = true,
        bool AddCheckSoul = true, PriorFishing Fishing = PriorFishing.None);
    // Exact predecessor mirror columns, in their original SQLite order. In
    // particular ScaleXPercent followed ScaleYPercent in the live table ALTER
    // history and is LAST in the projection. Retired mirrors are never appended.
    private static readonly IReadOnlyList<LogicCacheSql.TableSchema> PriorMapMirrors = Array.AsReadOnly(new[]
    {
        HistoricalTable("Maps", "Id:T InGameId:T FriendlyName:T SortOrder:I MapUnitMinX:R MapUnitMinY:R MapUnitMaxX:R MapUnitMaxY:R"),
        HistoricalTable("MapZones", "Id:T MapId:T InGameId:T FriendlyName:T MapUnitMinX:R MapUnitMinY:R MapUnitMaxX:R MapUnitMaxY:R"),
        HistoricalTable("MapScenes", "Id:T MapZoneId:T InGameId:T FriendlyName:T RoomReferenceText:T"),
        HistoricalTable("MapChunks", "Id:T MapSceneId:T CacheIndex:I InitialState:T MapUnitMinX:R MapUnitMinY:R MapUnitMaxX:R MapUnitMaxY:R MapUnitZ:R"),
        HistoricalTable("MapOverlays", "Id:T MapId:T FriendlyName:T ImageAssetKey:T ScaleYPercent:R LeftOffsetPercent:R BottomOffsetPercent:R SortOrder:I ScaleXPercent:R")
    });

    private static LogicCacheSql.TableSchema HistoricalTable(string name, string fields) =>
        new(name, fields.Split(' ').Select((field, i) =>
            new LogicCacheSql.Column(i, field[..^2], field[^1] switch { 'T' => "TEXT", 'I' => "INTEGER", _ => "REAL" },
                false, null, 0)).ToArray(), []);
    // These DDL statements are recognition-only evidence of the one replaced store.
    // No legacy data is converted or read by normal history consumers.
    private static readonly IReadOnlyDictionary<string, string> LegacyDdl = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["HistoryFormat"] = "CREATE TABLE HistoryFormat(Id INTEGER PRIMARY KEY CHECK(Id=1),Format INTEGER NOT NULL CHECK(Format=1))",
        ["Epochs"] = "CREATE TABLE Epochs(EpochId TEXT COLLATE BINARY PRIMARY KEY,StartedUtc TEXT NOT NULL,SchemaJson TEXT NOT NULL)",
        ["Operations"] = "CREATE TABLE Operations(EpochId TEXT COLLATE BINARY NOT NULL,Ordinal INTEGER NOT NULL CHECK(Ordinal>=0),RecordedUtc TEXT NOT NULL,ActorId TEXT NOT NULL,Kind TEXT NOT NULL CHECK(Kind IN ('Baseline','Change')),PRIMARY KEY(EpochId,Ordinal),FOREIGN KEY(EpochId) REFERENCES Epochs(EpochId))",
        ["Revisions"] = "CREATE TABLE Revisions(EpochId TEXT COLLATE BINARY NOT NULL,Ordinal INTEGER NOT NULL,TableName TEXT COLLATE BINARY NOT NULL,RecordKey TEXT COLLATE BINARY NOT NULL,IsDeleted INTEGER NOT NULL CHECK(IsDeleted IN (0,1)),BeforeJson TEXT,AfterJson TEXT,PRIMARY KEY(EpochId,Ordinal,TableName,RecordKey),FOREIGN KEY(EpochId,Ordinal) REFERENCES Operations(EpochId,Ordinal),CHECK(BeforeJson IS NOT NULL OR AfterJson IS NOT NULL))",
        ["RecordLookup"] = "CREATE INDEX RecordLookup ON Revisions(EpochId,TableName,RecordKey,Ordinal)"
    };

    internal async Task InitializeAsync(LogicCacheSql.SchemaManifest manifest)
    {
        if (Initialized) throw new InvalidOperationException("Record history was already initialized.");
        // Even classification failure is history unavailability, not failed live-save
        // admission. Append reports it through the existing nonfatal warning seam.
        initialized = true;
        try
        {
            // Metadata only: no domain-row read, baseline, seed, or live-file copy.
            InitializeProjection(manifest);
            var legacy = false;
            MirrorUpgrade? upgrade = null;
            if (File.Exists(path))
            {
                // Probe read-only and dispose ALL SQLite handles before filesystem cutover.
                await using var probe = Connection(true);
                await probe.OpenAsync(CancellationToken.None);
                await using var snapshot = probe.BeginTransaction(deferred: true);
                var objects = await ObjectsAsync(probe, snapshot);
                legacy = SameDdl(objects, LegacyDdl);
                if (legacy)
                {
                    // A matching schema is not evidence that the remaining file
                    // pages are sound. Never retire a corrupt recognized store.
                    await using (var integrity = Command(probe, snapshot, "PRAGMA integrity_check"))
                    await using (var checkedRows = await integrity.ExecuteReaderAsync(CancellationToken.None))
                    {
                        if (!await checkedRows.ReadAsync(CancellationToken.None) || checkedRows.GetString(0) != "ok"
                            || await checkedRows.ReadAsync(CancellationToken.None))
                            throw new InvalidDataException("Legacy history integrity validation failed.");
                    }
                    await using var marker = Command(probe, snapshot, "SELECT Id,Format FROM HistoryFormat");
                    await using var reader = await marker.ExecuteReaderAsync(CancellationToken.None);
                    if (!await reader.ReadAsync() || reader.GetInt64(0) != 1 || reader.GetInt64(1) != 1 || await reader.ReadAsync())
                        throw new InvalidDataException("Unrecognized legacy history marker.");
                }
                else
                {
                    upgrade = RecognizeMirrorUpgrade(objects);
                    if (upgrade is null) await CheckMirrorsAsync(probe, snapshot);
                }
            }
            if (upgrade is not null) await ExtendMirrorsAsync(upgrade);
            if (legacy) PreserveLegacyGroup();
            if (!File.Exists(path))
            {
                if (Sidecars().Any(File.Exists)) throw new InvalidDataException("Orphan history sidecars require operator reconciliation.");
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                // Exclusive creation prevents an existing unknown file from being overwritten.
                using (new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
                await using var connection = Connection(false);
                await connection.OpenAsync(CancellationToken.None);
                await using var transaction = connection.BeginTransaction();
                foreach (var sql in MirrorDdl().Values) await ExecuteAsync(connection, transaction, sql);
                await CheckMirrorsAsync(connection, transaction);
                await transaction.CommitAsync(CancellationToken.None);
            }
            available = true;
        }
        catch (Exception exception) { LogFailure(exception, "initialization"); }
    }

    private Dictionary<string, string> MirrorDdl() => MirrorDdl(
        (schema ?? throw new InvalidOperationException("Missing retained schema."))
        .Concat(preservePriorMapMirrors ? PriorMapMirrors : []));

    private Dictionary<string, string> AllColumnDdl() => MirrorDdl(
        (schema ?? throw new InvalidOperationException("Missing retained schema."))
            .Where(t => t.Name is not (ExplanationTable or PieceTable)).Select(t => projections![t.Name].Source)
            .Concat(PriorMapMirrors.Select(x => x.Name != "MapScenes" ? x :
                x with { Columns = x.Columns.Append(new(x.Columns.Count, "ResolvedRoomId", "TEXT", false, null, 0)).ToArray() })),
        includeSoulDifficulty: false, includeCheckSoul: false, fishing: PriorFishing.None);

    private Dictionary<string, string> PriorRefinedDdl(bool withExplanations = false) => MirrorDdl(
        schema!.Where(t => t.Name != PieceTable && (withExplanations || t.Name != ExplanationTable)).Concat(PriorMapMirrors),
        includeSoulDifficulty: false, includeCheckSoul: false, fishing: PriorFishing.None);

    private MirrorUpgrade? RecognizeMirrorUpgrade(IReadOnlyDictionary<string, string> objects)
    {
        var allColumn = AllColumnDdl();
        var refined = PriorRefinedDdl();
        var refinedWithExplanations = PriorRefinedDdl(withExplanations: true);
        var withPriorMaps = schema!.Concat(PriorMapMirrors);
        var predecessorWithMaps = MirrorDdl(withPriorMaps, includeSoulDifficulty: false, includeCheckSoul: false, fishing: PriorFishing.None);
        var predecessor = MirrorDdl(schema!, includeSoulDifficulty: false, includeCheckSoul: false, fishing: PriorFishing.None);
        var beforeSoulWithMaps = MirrorDdl(withPriorMaps, includeCheckSoul: false, fishing: PriorFishing.None);
        var beforeSoul = MirrorDdl(schema!, includeCheckSoul: false, fishing: PriorFishing.None);
        var immediateWithMaps = MirrorDdl(withPriorMaps, fishing: PriorFishing.None);
        var immediate = MirrorDdl(schema!, fishing: PriorFishing.None);

        MirrorUpgrade? upgrade = null;
        preservePriorMapMirrors = true;
        if (SameDdl(objects, allColumn))
            upgrade = new(allColumn, AllColumn: true, AddPieces: true, AddExplanations: true);
        else if (SameMirrorDdl(objects, refined))
            upgrade = new(refined, AddPieces: true, AddExplanations: true);
        else if (SameMirrorDdl(objects, refinedWithExplanations))
            upgrade = new(refinedWithExplanations, AddPieces: true);
        else if (SameMirrorDdl(objects, predecessorWithMaps))
            upgrade = new(predecessorWithMaps);
        else if (SameMirrorDdl(objects, beforeSoulWithMaps))
            upgrade = new(beforeSoulWithMaps, AddSoulDifficulty: false);
        else if (SameMirrorDdl(objects, immediateWithMaps))
            upgrade = new(immediateWithMaps, AddSoulDifficulty: false, AddCheckSoul: false);
        else
        {
            // The deployed source-checkout lineage used these original names.
            // Match the whole mirror (including previous map mirrors and index names),
            // not just the presence of a table or a column.
            foreach (var fishing in new[] { PriorFishing.Comment, PriorFishing.Output, PriorFishing.Name })
            {
                var old = MirrorDdl(withPriorMaps, fishing: fishing);
                if (SameMirrorDdl(objects, old))
                    return new(old, AddSoulDifficulty: false, AddCheckSoul: false, Fishing: fishing);
                old = MirrorDdl(schema!, fishing: fishing);
                if (SameMirrorDdl(objects, old))
                {
                    preservePriorMapMirrors = false;
                    return new(old, AddSoulDifficulty: false, AddCheckSoul: false, Fishing: fishing);
                }
            }
            preservePriorMapMirrors = SameMirrorDdl(objects, MirrorDdl(withPriorMaps));
            if (SameMirrorDdl(objects, predecessor)) upgrade = new(predecessor);
            else if (SameMirrorDdl(objects, beforeSoul)) upgrade = new(beforeSoul, AddSoulDifficulty: false);
            else if (SameMirrorDdl(objects, immediate)) upgrade = new(immediate, AddSoulDifficulty: false, AddCheckSoul: false);
        }
        return upgrade;
    }

    private static Dictionary<string, string> MirrorDdl(IEnumerable<LogicCacheSql.TableSchema> tables,
        bool includeSoulDifficulty = true, bool includeCheckSoul = true, PriorFishing? fishing = null)
    {
        var ddl = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var table in tables)
        {
            if (fishing == PriorFishing.None && table.Name == ReelbugGroupsTable) continue;
            var name = Mirror(table.Name == ReelbugGroupsTable && fishing.HasValue ? PriorFishingGroupsTable : table.Name);
            var columns = table.Columns.Where(c => (table.Name != SoulTable || c.Name != SoulDifficultyColumn)
                    && (table.Name != CheckTable || c.Name is not ("Soul" or "ReelbugGroup"))
                    && (table.Name != ReelbugGroupsTable || c.Name is not ("OutputValue" or "Comment")))
                .Select(c => Quote(c.Name) + " " + c.DeclaredType);
            // ALTER appends after the existing metadata. Fresh stores use the
            // same order; reads and inserts explicitly name the retained cells.
            var appended = table.Name == SoulTable && includeSoulDifficulty ? "," + SoulDifficultyDdl : "";
            if (table.Name == CheckTable && includeCheckSoul) appended = "," + CheckSoulDdl;
            if (table.Name == CheckTable && fishing != PriorFishing.None)
                appended += "," + (fishing.HasValue ? "\"FishingGroup\" TEXT" : CheckReelbugGroupDdl);
            if (table.Name == ReelbugGroupsTable)
            {
                if (fishing != PriorFishing.Name) appended = "," + FishingOutputDdl;
                if (fishing is null or PriorFishing.Comment) appended += "," + FishingCommentDdl;
            }
            ddl.Add(name, $"CREATE TABLE {Quote(name)} ({string.Join(",", columns)},\"ChangeUtc\" TEXT NOT NULL,\"UserId\" TEXT NOT NULL,\"IsDeleted\" INTEGER NOT NULL{appended})");
            ddl.Add(name + "RecordLookup", $"CREATE INDEX {Quote(name + "RecordLookup")} ON {Quote(name)} (\"Id\",\"ChangeUtc\")");
            ddl.Add(name + "TimeLookup", $"CREATE INDEX {Quote(name + "TimeLookup")} ON {Quote(name)} (\"ChangeUtc\")");
        }
        return ddl;
    }

    private async Task CheckMirrorsAsync(SqliteConnection connection, SqliteTransaction transaction)
    {
        if (!SameMirrorDdl(await ObjectsAsync(connection, transaction), MirrorDdl()))
            throw new InvalidDataException("Unsupported history schema; no automatic repair or replacement is allowed.");
    }

    private async Task ExtendMirrorsAsync(MirrorUpgrade upgrade)
    {
        await using var connection = Connection(false);
        await connection.OpenAsync(CancellationToken.None);
        // One immediate write transaction: recheck the entire recognized old store
        // under the write lock. Named DROP/ADD preserve retained rows, rowids,
        // metadata and indexes; do not rebuild, backfill or requalify versions.
        await using var transaction = connection.BeginTransaction();
        var objects = await ObjectsAsync(connection, transaction);
        if (upgrade.AllColumn ? !SameDdl(objects, upgrade.Predecessor) : !SameMirrorDdl(objects, upgrade.Predecessor))
            throw new InvalidDataException("Prior history schema changed before extension.");
        if (upgrade.AllColumn)
        {
            foreach (var table in schema!.Where(t => t.Name is not (ExplanationTable or PieceTable)))
            foreach (var column in RetentionByTable[table.Name].Excluded.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                await ExecuteAsync(connection, transaction, $"ALTER TABLE {Quote(Mirror(table.Name))} DROP COLUMN {Quote(column)}");
            await ExecuteAsync(connection, transaction, "ALTER TABLE \"MapScenesHistory\" DROP COLUMN \"ResolvedRoomId\"");
        }
        foreach (var sql in MirrorDdl(schema!.Where(t => (upgrade.Fishing == PriorFishing.None && t.Name == ReelbugGroupsTable) || (upgrade.AddPieces && t.Name == PieceTable)
            || (upgrade.AddExplanations && t.Name == ExplanationTable))).Values)
            await ExecuteAsync(connection, transaction, sql);
        if (upgrade.AddSoulDifficulty)
            await ExecuteAsync(connection, transaction, $"ALTER TABLE {Quote(Mirror(SoulTable))} ADD COLUMN {SoulDifficultyDdl}");
        if (upgrade.AddCheckSoul)
            await ExecuteAsync(connection, transaction, $"ALTER TABLE {Quote(Mirror(CheckTable))} ADD COLUMN {CheckSoulDdl}");
        if (upgrade.Fishing == PriorFishing.None)
            await ExecuteAsync(connection, transaction, $"ALTER TABLE {Quote(Mirror(CheckTable))} ADD COLUMN {CheckReelbugGroupDdl}");
        else
        {
            var oldName = Mirror(PriorFishingGroupsTable);
            var name = Mirror(ReelbugGroupsTable);
            await ExecuteAsync(connection, transaction, $"""
                ALTER TABLE {Quote(Mirror(CheckTable))} RENAME COLUMN "FishingGroup" TO "ReelbugGroup";
                ALTER TABLE {Quote(oldName)} RENAME TO {Quote(name)};
                """);
            if (upgrade.Fishing == PriorFishing.Name)
                await ExecuteAsync(connection, transaction, $"ALTER TABLE {Quote(name)} ADD COLUMN {FishingOutputDdl}");
            if (upgrade.Fishing != PriorFishing.Comment)
                await ExecuteAsync(connection, transaction, $"ALTER TABLE {Quote(name)} ADD COLUMN {FishingCommentDdl}");
            var finalDdl = MirrorDdl([schema!.Single(t => t.Name == ReelbugGroupsTable)]);
            foreach (var suffix in new[] { "RecordLookup", "TimeLookup" })
            {
                await ExecuteAsync(connection, transaction, $"DROP INDEX {Quote(oldName + suffix)};");
                await ExecuteAsync(connection, transaction, finalDdl[name + suffix]);
            }
        }
        await CheckMirrorsAsync(connection, transaction);
        await transaction.CommitAsync(CancellationToken.None);
    }

    // SQLite DROP COLUMN rewrites only a column's source span and can leave spaces
    // next to commas. Compare the complete generated token stream, not loose SQL
    // equivalence: identifiers, casing, types, column/index order and constraints
    // must all remain exact. Only whitespace BETWEEN tokens may differ; quoted
    // identifiers are indivisible. No comments, alternate quoting or extra tokens.
    private static bool SameMirrorDdl(IReadOnlyDictionary<string, string> observed, IReadOnlyDictionary<string, string> expected) =>
        observed.Count == expected.Count && expected.All(x => observed.TryGetValue(x.Key, out var sql)
            && DdlTokens(sql) is { } actual && DdlTokens(x.Value) is { } wanted && actual.SequenceEqual(wanted, StringComparer.Ordinal));

    private static string[]? DdlTokens(string sql)
    {
        var tokens = new List<string>();
        var offset = 0;
        foreach (Match match in Regex.Matches(sql, "\\G(?:\\s+|\"[^\"]+\"|[A-Za-z_][A-Za-z_0-9]*|[(),])", RegexOptions.CultureInvariant))
        {
            if (match.Index != offset) return null;
            offset += match.Length;
            if (!char.IsWhiteSpace(match.Value[0])) tokens.Add(match.Value);
        }
        return offset == sql.Length ? tokens.ToArray() : null;
    }

    private static async Task<Dictionary<string, string>> ObjectsAsync(SqliteConnection connection, SqliteTransaction transaction)
    {
        await using var command = Command(connection, transaction, "SELECT name,sql FROM sqlite_schema WHERE name NOT GLOB 'sqlite_*'");
        await using var reader = await command.ExecuteReaderAsync(CancellationToken.None);
        var objects = new Dictionary<string, string>(StringComparer.Ordinal);
        while (await reader.ReadAsync(CancellationToken.None)) objects.Add(reader.GetString(0), reader.GetString(1));
        return objects;
    }

    private static bool SameDdl(IReadOnlyDictionary<string, string> observed, IReadOnlyDictionary<string, string> expected) =>
        observed.Count == expected.Count && expected.All(x => observed.TryGetValue(x.Key, out var sql) && sql == x.Value);

    private IEnumerable<string> Sidecars() => new[] { path + "-wal", path + "-shm", path + "-journal" };

    private void PreserveLegacyGroup()
    {
        var group = new[] { path }.Concat(Sidecars()).Where(File.Exists).ToArray();
        var destination = Path.Combine(Path.GetDirectoryName(path)!, "legacy-backups", DateTime.UtcNow.ToString("yyyyMMddTHHmmssfffffffZ") + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(destination);
        var handles = new List<(string Path, FileStream Stream)>();
        try
        {
            // Hold all original group members against writes while copying/verifying.
            foreach (var member in group) handles.Add((member, new FileStream(member, FileMode.Open, FileAccess.Read, FileShare.Read)));
            foreach (var (member, stream) in handles)
            {
                var copy = Path.Combine(destination, Path.GetFileName(member));
                using (var output = new FileStream(copy, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                { stream.CopyTo(output); output.Flush(flushToDisk: true); }
                stream.Position = 0;
                var originalHash = SHA256.HashData(stream);
                using var preserved = File.OpenRead(copy);
                if (stream.Length != preserved.Length || !originalHash.AsSpan().SequenceEqual(SHA256.HashData(preserved)))
                    throw new IOException("Legacy history group preservation verification failed.");
            }
            if (!new[] { path }.Concat(Sidecars()).Where(File.Exists).SequenceEqual(group))
                throw new IOException("Legacy history group changed during preservation.");
        }
        finally { foreach (var (_, stream) in handles) stream.Dispose(); }
        // The fully verified private copy precedes ANY retirement. Main first means
        // an interrupted sidecar retirement cannot expose a truncated legacy group
        // as a valid database on next startup. Orphan sidecars fail closed above.
        File.Delete(path);
        foreach (var member in group.Skip(1)) File.Delete(member);
    }
}
