using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json;
using SilksongRandoLogicManager.Contracts;

namespace SilksongRandoLogicManager.Client;

// Fixed layouts paired with logicCacheQueries.mjs. The small JSON control
// envelope is checked separately; this reader never runs for a conflict.
internal sealed class LocalNamedReadReader(byte[] bytes)
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly string[] DateFormats = ["yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm:ss.FFFFFFF"];
    private int at;
    private static JsonException Invalid() => new("Invalid named local SQLite result.");
    private ReadOnlySpan<byte> Take(int size)
    {
        if (size < 0 || size > bytes.Length - at) throw Invalid();
        var span = bytes.AsSpan(at, size);
        at += size;
        return span;
    }
    private byte Byte() => Take(1)[0];
    private int I() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));
    private long L() => BinaryPrimitives.ReadInt64LittleEndian(Take(8));
    private bool B() => Byte() switch { 0 => false, 1 => true, _ => throw Invalid() };
    private bool? NB() => Byte() switch { 0 => false, 1 => true, 2 => null, _ => throw Invalid() };
    private string Text(int size)
    {
        try { return Utf8.GetString(Take(size)); }
        catch (DecoderFallbackException) { throw Invalid(); } // Do not disclose malformed payload bytes.
    }
    private string S() => Text(I());
    private string? N() { var size = I(); return size == -1 ? null : Text(size); }
    private double D() => ND() ?? throw Invalid();
    private double? ND() => Byte() switch
    {
        0 => null, 1 => (double)L(), 2 => BitConverter.Int64BitsToDouble(L()), _ => throw Invalid()
    };
    private static Guid PersistedId(string text) => Guid.TryParse(text, out var id) ? id : throw Invalid();
    private Guid G() => PersistedId(S());
    private Guid? NG() => N() is { } text ? PersistedId(text) : null;
    private Guid OrderedId()
    {
        // The former JSON Guid reader admitted exactly the D layout, not the
        // broader persisted Guid.Parse grammar used for domain row fields.
        var text = S();
        return text.Length == 36 && Guid.TryParseExact(text, "D", out var id) ? id : throw Invalid();
    }
    private DateTime U() => DateTime.TryParseExact(S(), DateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
        ? DateTime.SpecifyKind(date, DateTimeKind.Utc) : throw Invalid();
    private DateTime Ticks()
    {
        var ticks = L();
        return ticks >= 0 && ticks <= DateTime.MaxValue.Ticks ? new(ticks, DateTimeKind.Utc) : throw Invalid();
    }
    private int Count(int rowMinimum)
    {
        var count = I();
        if (count < 0 || count > (bytes.Length - at) / rowMinimum) throw Invalid();
        return count;
    }
    private T Complete<T>(T result) => at == bytes.Length ? result : throw Invalid();
    private T[] Array<T>(int rowMinimum, Func<T> read)
    {
        var result = new T[Count(rowMinimum)];
        for (var i = 0; i < result.Length; ++i) result[i] = read();
        return result;
    }
    private ImmutableArray<T> List<T>(int rowMinimum, Func<T> read, Func<T, Guid>? identity = null)
    {
        var count = Count(rowMinimum);
        var result = ImmutableArray.CreateBuilder<T>(count);
        var ids = identity is null ? null : new HashSet<Guid>();
        for (var i = 0; i < count; ++i)
        {
            var next = read();
            if (identity is not null) RequireIdentity(ids!, identity(next));
            result.Add(next);
        }
        return result.MoveToImmutable();
    }
    private static void RequireIdentity(HashSet<Guid> ids, Guid id)
    {
        if (id == Guid.Empty || !ids.Add(id)) throw Invalid();
    }
    private int OwnerIndex(int roomCount)
    {
        var index = I();
        return (uint)index < (uint)roomCount ? index : throw Invalid();
    }
    private RoomRowObservation Row() => new(G(), U(), B());
    private LocalCatalogueGroup Group() => new(G(), S(), I(), N(), NG(), B(), U());
    private RoomInGameMetadata Metadata() => new(N(), ND(), ND(), ND(), ND(), ND(), ND(), ND(), ND());
    private SoulIntendedDifficulty IntendedDifficulty()
    {
        var value = (SoulIntendedDifficulty)I();
        return Enum.IsDefined(value) ? value : throw Invalid();
    }
    private LocalCatalogueDefinition Definition(bool predicate, bool soul) =>
        new(G(), S(), N(), I(), S(), predicate ? S() : null, S(), S(), soul ? IntendedDifficulty() : null);
    private LocalVocabularySource<T> Definitions<T>(Func<bool, bool, int, IReadOnlyList<T>> read) =>
        new(read(true, false, 32), read(false, false, 28), read(false, false, 28), read(false, false, 28), read(false, false, 28), read(false, true, 32));

    internal LocalCatalogueReply Catalogue(LocalCacheState state)
    {
        var inventory = Array(16, () =>
        {
            var id = OrderedId();
            var ticks = L();
            // Catalogue formerly parsed an unsigned decimal grammar into Int64.
            if (ticks < 0) throw Invalid();
            return new LocalCatalogueInventory(id, ticks, I());
        });
        var groups = Array(25, Group);
        var definitions = Definitions<LocalCatalogueDefinition>((predicate, soul, minimum) => Array(minimum, () => Definition(predicate, soul)));
        var fishingGroups = List(16, () => new FishingGroupName(G(), S(), I(), N(), N()), row => row.Id);
        var rooms = Array(42, () =>
        {
            var id = G();
            var ticks = Ticks();
            var archived = B();
            return new LocalCatalogueRoom(new(id, ticks), new(id, archived), new(S(), S(), N()), NG(), I(), I(),
                new(B(), B(), B(), ND(), ND()));
        });
        for (int i = 0, count = Count(33); i < count; ++i)
        {
            var owner = rooms[OwnerIndex(rooms.Length)];
            owner.Transitions.Add(new(G(), B(), S(), N(), N(), NG(), NG(), N()));
        }
        for (int i = 0, count = Count(13); i < count; ++i)
        {
            var owner = rooms[OwnerIndex(rooms.Length)];
            owner.Connections.Add(new(G(), B(), N()));
        }
        for (int i = 0, count = Count(17); i < count; ++i)
        {
            var owner = rooms[OwnerIndex(rooms.Length)];
            owner.Checks.Add(new(G(), B(), S(), N()));
        }
        return Complete(new LocalCatalogueReply(state, inventory, rooms, groups, definitions, fishingGroups));
    }

    internal ImmutableArray<LocalRoomInventory> Inventory() =>
        Complete(List(16, () => new LocalRoomInventory(OrderedId(), L(), I())));

    internal LocalVocabularySource<VocabularyDefinition> Vocabulary() =>
        Complete(Definitions<VocabularyDefinition>((predicate, soul, minimum) => List(minimum, () => Definition(predicate, soul).Freeze(), row => row.Id)));

    internal LocalMapsSource Maps() => Complete(new LocalMapsSource(
        List(31, () => new MapDataMap(G(), D(), D(), D(), null), row => row.Id),
        List(16, () => new MapDataZone(G(), G(), S(), ND(), ND(), ND(), ND()), row => row.Id),
        List(34, () => new MapDataPiece(G(), G(), S(), S(), ND(), ND(), ND(), ND(), ND(), B(), N(), N(), NG()), row => row.Id),
        List(8, () => new LocalArtworkSource(G(), S()), row => row.Id)));

    internal LocalRoomSource Room(Guid roomId)
    {
        var count = Count(84);
        if (count > 1) throw Invalid();
        Guid Owner()
        {
            var owner = G();
            return owner == roomId ? owner : throw Invalid();
        }
        if (count == 0)
        {
            // Only child ownership/identity is supplied on the missing branch.
            for (var family = 0; family < 5; ++family)
            {
                var ids = new HashSet<Guid>();
                for (int i = 0, length = Count(8); i < length; ++i)
                {
                    _ = Owner();
                    RequireIdentity(ids, G());
                }
            }
            return Complete(new LocalRoomSource([], [], [], [], [], [], [], [], []));
        }
        var id = Owner();
        if (id == Guid.Empty) throw Invalid();
        var observed = new RoomDocumentObservation(id, Ticks());
        var row = new RoomRowObservation(id, U(), B());
        var values = new RoomHeaderValues(S(), S(), N(), N(), N());
        var groupId = NG();
        var order = I();
        var status = LocalCatalogueValidation.Status(I());
        var image = new RoomSceneImageBaseline(D(), D(), ND(), ND(), ND(), ND(), ND(), ND(),
            B(), B(), B(), N(), N(), row.UpdatedUtc);
        var header = new LocalRoomHeaderSource(observed, row, values, groupId, order, status, image);
        var explanations = List(33, () => new LocalExplanationSource(Owner(), new(Row(), I(), new(S(), S(), S(), S()))),
            item => item.Snapshot.Observation.EntityId);
        var subrooms = List(34, () => new LocalSubroomSource(Owner(), new(Row(), I(), new(S(), S(), N()),
            new(ND(), ND(), ND(), ND(), B()))), item => item.Snapshot.Observation.EntityId);
        var transitions = List(74, () => new LocalTransitionSource(Owner(), new(Row(), I(),
            new(S(), S(), N(), N(), N(), S(), S(), B(), NB(), B()), Metadata(), B(), NB(), NG(), NG(), NG())),
            item => item.Snapshot.Observation.EntityId);
        var connections = List(55, () => new LocalConnectionSource(Owner(), new(Row(), I(),
            new(S(), S(), S(), S(), S(), S(), B(), NB()), ND(), ND(), B(), NB(), NG(), NG())),
            item => item.Snapshot.Observation.EntityId);
        var checks = List(61, () => new LocalCheckSource(Owner(), new(Row(), I(),
            new(S(), N(), S(), S(), N(), B(), NB()), Metadata(), B(), NB(), NG(), N(), N())),
            item => item.Snapshot.Observation.EntityId);
        var groups = List(25, () => Group().Freeze(), item => item.Id);
        if (groups.Length != (groupId is null ? 0 : 1) || groups.SingleOrDefault()?.Id != groupId) throw Invalid();
        return Complete(new LocalRoomSource([header], subrooms, transitions, connections, checks, groups,
            List(4, OrderedId), List(4, OrderedId), explanations));
    }
}
