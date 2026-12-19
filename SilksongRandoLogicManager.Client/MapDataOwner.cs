using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using Silksong_Rando_Logic_Manager.Services;
using SilksongRandoLogicManager.Contracts;
using SilksongRandoLogicManager.Contracts.Diagnostics;

namespace SilksongRandoLogicManager.Client;

/// <summary>Local map facts across Home, Room and Map Links; only a compatible
/// prepared overlay can become the separately retained surface.</summary>
public sealed class MapDataOwner : IDisposable
{
    internal sealed class Entry
    {
        internal required MapDataSnapshot Input { get; init; }
        internal required ImmutableDictionary<Guid, MapDataZone> Zones { get; init; }
        internal required ImmutableDictionary<Guid, MapDataPiece> Pieces { get; init; }
        internal required ImmutableDictionary<Guid, Guid?> Associations { get; init; }
        internal required ImmutableHashSet<Guid> AssociatedRooms { get; init; }
        internal required ImmutableDictionary<Guid, ImmutableArray<MapDataZone>> RoomZones { get; init; }
        internal required ImmutableDictionary<Guid, ConfirmedRoomFacts> Canonical { get; set; }
        internal MapDataMap? Map => Input.Maps.SingleOrDefault();

        internal Entry WithCanonical(ImmutableDictionary<Guid, ConfirmedRoomFacts> rooms)
        {
            var candidate = (Entry)MemberwiseClone();
            candidate.Canonical = rooms;
            return candidate;
        }
    }

    private Entry? retained;
    internal bool IsDisposed { get; private set; }
    internal Entry? Capture() => IsDisposed ? null : retained;
    internal void Accept(Entry entry) { if (!IsDisposed) retained = entry; }

    internal Entry Prepare(MapDataSnapshot input, ImmutableDictionary<Guid, ConfirmedRoomFacts> rooms,
        ImmutableDictionary<Guid, RoomStatus> statuses, long observation = 0)
    {
        using var preparation = observation != 0 ? OperationTiming.Start("local-map-hierarchy-index-validation", parent: observation) : null;
        var frozen = new MapDataSnapshot(input.Maps.ToImmutableArray(), input.Zones.ToImmutableArray(), input.Pieces.ToImmutableArray());
        if (frozen.Maps.Count > 1 || frozen.Maps.Any(x => x.Id == Guid.Empty ||
            !double.IsFinite(x.PixelsPerUnit) || x.PixelsPerUnit <= 0 || MapContextSelection.MapBounds(x) is null ||
            x.ImageSha256 is { } hash && !ValidHash(hash)))
            throw new JsonException("Invalid installed map frame.");
        var map = frozen.Maps.SingleOrDefault();
        var zones = Index(frozen.Zones, x => x.Id);
        var pieces = Index(frozen.Pieces, x => x.Id);
        if (zones.Values.Any(x => x.MapId != map?.Id || string.IsNullOrWhiteSpace(x.InGameId)) ||
            pieces.Values.Any(x => !zones.ContainsKey(x.MapZoneId) || string.IsNullOrWhiteSpace(x.ObjectId)
                || string.IsNullOrWhiteSpace(x.PieceName) || x.ResolvedRoomId == Guid.Empty ||
                x.Z is double z && !double.IsFinite(z) ||
                x.Outline is not null && MapContextSelection.Bounds(x.MinX, x.MinY, x.MaxX, x.MaxY) is null))
            throw new JsonException("Invalid map membership or display facts.");
        foreach (var piece in pieces.Values)
            if (piece.ResolvedRoomId is { } id && (!rooms.ContainsKey(id) || !statuses.ContainsKey(id)))
                throw new JsonException("Map owner lacks canonical coverage.");
        var associations = pieces.ToImmutableDictionary(x => x.Key, x => x.Value.ResolvedRoomId);
        var candidate = Create(frozen, zones, pieces, associations, rooms);
        preparation?.End();
        return candidate;
    }

    internal Entry Synchronize(ImmutableDictionary<Guid, ConfirmedRoomFacts> rooms,
        ImmutableDictionary<Guid, RoomStatus> statuses, long observation = 0)
    {
        using var synchronization = observation != 0 ? OperationTiming.Start("local-map-retained-input-synchronize", parent: observation) : null;
        var entry = retained ?? throw new InvalidOperationException("No accepted map input.");
        if (ReferenceEquals(entry.Canonical, rooms))
        {
            synchronization?.End(TimingOutcome.Skipped);
            return entry;
        }
        var lifecycleChanged = false;
        foreach (var id in entry.AssociatedRooms)
        {
            if (!rooms.TryGetValue(id, out var room)) { lifecycleChanged = true; continue; }
            if (!statuses.ContainsKey(id)) throw new JsonException("Canonical map owner lacks status.");
            if (room.Header.Observation.IsArchived != entry.Canonical[id].Header.Observation.IsArchived) lifecycleChanged = true;
        }
        synchronization?.End();
        if (!lifecycleChanged) return entry.WithCanonical(rooms);

        // Retire only formerly admitted associations after confirmed removal.
        // An archived room still exists; its effective ownership is masked.
        var associations = entry.Associations.ToImmutableDictionary(x => x.Key,
            x => x.Value is { } id && rooms.ContainsKey(id) ? x.Value : null);
        return Create(entry.Input, entry.Zones, entry.Pieces, associations, rooms);
    }

    private static Entry Create(MapDataSnapshot input, ImmutableDictionary<Guid, MapDataZone> zones,
        ImmutableDictionary<Guid, MapDataPiece> pieces, ImmutableDictionary<Guid, Guid?> associations,
        ImmutableDictionary<Guid, ConfirmedRoomFacts> rooms)
    {
        Guid? Effective(Guid id) => associations[id] is { } room && !rooms[room].Header.Observation.IsArchived ? room : null;
        var roomZones = pieces.Values.Select(x => (Owner: Effective(x.Id), x.MapZoneId)).Where(x => x.Owner is not null)
            .GroupBy(x => x.Owner!.Value)
            .ToImmutableDictionary(g => g.Key, g => g.Select(x => x.MapZoneId).Distinct().Select(id => zones[id]).ToImmutableArray());
        return new Entry
        {
            Input = input, Zones = zones, Pieces = pieces, Associations = associations, Canonical = rooms,
            AssociatedRooms = associations.Values.OfType<Guid>().ToImmutableHashSet(), RoomZones = roomZones
        };
    }

    internal sealed record Display(Entry Entry, MapGeometryVersion Version, GlobalAreaMapGeometryView Geometry,
        AreaMapDecorationView Decoration);

    internal static Display BindOverlay(Entry entry, MapGeometryVersion version, GlobalAreaMapGeometryView geometry,
        ImmutableDictionary<Guid, RoomStatus> statuses, Display? previous = null)
    {
        if (entry.Map is not { ImageSha256: not null } map || geometry.MapId != map.Id ||
            geometry.MapBounds != MapContextSelection.MapBounds(map) || geometry.Owners is null)
            throw new JsonException("Prepared map geometry does not match the installed frame.");
        if (previous is null || !ReferenceEquals(previous.Entry, entry))
        {
            var eligible = entry.Pieces.Values.Where(x => x.IsDisplayed && x.Outline is not null)
                .Select(x => entry.Associations[x.Id] is { } room && !entry.Canonical[room].Header.Observation.IsArchived
                    ? (Room: (Guid?)room, Piece: (Guid?)null) : (Room: (Guid?)null, Piece: (Guid?)x.Id)).ToHashSet();
            (bool Unlinked, Guid Id)? last = null;
            foreach (var owner in geometry.Owners)
            {
                if (owner is null || !eligible.Remove((owner.ActiveResolvedRoomId, owner.UnlinkedPieceId)))
                    throw new JsonException("Invalid or duplicate prepared map owner.");
                var key = (owner.ActiveResolvedRoomId is null, (owner.ActiveResolvedRoomId ?? owner.UnlinkedPieceId)!.Value);
                if (last is { } prior && prior.CompareTo(key) >= 0)
                    throw new JsonException("Invalid prepared map owner ordering.");
                last = key;
                if (previous is null && (owner.Bounds is not { } b ||
                    MapContextSelection.Bounds(b.MinX, b.MinY, b.MaxX, b.MaxY) is null ||
                    b.MaxX <= 0 || b.MaxY <= 0 || b.MinX >= geometry.MapBounds.Width || b.MinY >= geometry.MapBounds.Height ||
                    !ValidPath(owner.SvgPathData)))
                    throw new JsonException("Invalid prepared map contours.");
            }
        }
        var linked = geometry.Owners.Where(x => x.ActiveResolvedRoomId is not null).ToImmutableDictionary(x => x.ActiveResolvedRoomId!.Value,
            x =>
            {
                var id = x.ActiveResolvedRoomId!.Value;
                return new AreaMapOwnerDecoration(id, null, entry.Canonical[id].Header.Values.FriendlyName, Status(statuses[id]));
            });
        var unlinked = geometry.Owners.Where(x => x.UnlinkedPieceId is not null).ToImmutableDictionary(x => x.UnlinkedPieceId!.Value, x =>
        {
            var piece = entry.Pieces[x.UnlinkedPieceId!.Value];
            return new AreaMapOwnerDecoration(null, piece.Id,
                $"unlinked | {entry.Zones[piece.MapZoneId].InGameId} | {piece.PieceName}", AppliedRoomStatus.Neutral);
        });
        return new(entry, version, geometry, new(linked, unlinked));
    }

    internal static LandingAreaMapView Landing(Entry entry, Display? displayed, bool preparing)
    {
        if (entry.Map is null) return new(LandingAreaMapState.NoImportedMap, null);
        var frameEntry = displayed?.Entry ?? entry;
        if (frameEntry.Map is not { ImageSha256: { } artwork } map ||
            MapContextSelection.MapBounds(map) is not { } bounds)
            return new(LandingAreaMapState.UnusableGeometry, null);
        var state = displayed is not null ? LandingAreaMapState.Ready :
            preparing ? LandingAreaMapState.LoadingGeometry : LandingAreaMapState.UnusableGeometry;
        return new(state, Surface(bounds, artwork, displayed,
            new("map-wireframe", map.Id.ToString(), bounds, null, false)));
    }

    internal static RoomMapContextView Room(Entry entry, Guid room, Display? displayed, bool preparing)
    {
        if (entry.Map is null) return new(room, RoomMapContextState.NoImportedMap, null);
        // Context must come from the SAME snapshot as paths and hit targets,
        // not the newer local entry which Map Links may already be using.
        var frameEntry = displayed?.Entry ?? entry;
        if (frameEntry.Map is not { ImageSha256: { } artwork } map ||
            MapContextSelection.MapBounds(map) is not { } bounds)
            return new(room, RoomMapContextState.UnusableGeometry, null);
        var linked = frameEntry.RoomZones.GetValueOrDefault(room, []);
        // Count even linked zones with no displayed bounds; a hidden linked piece
        // still counts toward context membership, just never toward click geometry.
        var zone = linked.Length == 1 && MapContextSelection.ZoneBounds(linked[0]) is { } display
            ? (Id: (Guid?)linked[0].Id, Bounds: MapContextSelection.ProjectZone(display, bounds))
            : (Id: (Guid?)null, Bounds: bounds);
        var key = zone.Id is { } id ? $"room-context-{id:N}" : $"room-context-map-{map.Id:N}";
        var state = displayed is not null ? RoomMapContextState.Ready :
            preparing ? RoomMapContextState.LoadingGeometry : RoomMapContextState.UnusableGeometry;
        return new(room, state, Surface(bounds, artwork, displayed,
            new($"room-map-context-{room:N}", key, zone.Bounds, room, true)));
    }

    private static AreaMapSurfaceView Surface(MapSvgBounds bounds, string artwork, Display? displayed, AreaMapHostContextView context) =>
        new(bounds, artwork, context, displayed is null ? null : new(displayed.Geometry, displayed.Decoration));

    // Accept the server generator's closed M/L rings only. This validates the
    // response structure, not polygon topology or ownership by reprojection.
    private static bool ValidPath(string? path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        var vertices = 0;
        for (var i = 0; i < path.Length;)
        {
            var command = path[i++];
            if (command == 'Z')
            {
                if (vertices < 3) return false;
                vertices = 0;
                continue;
            }
            if (command != (vertices == 0 ? 'M' : 'L')) return false;
            var x = i;
            while (i < path.Length && CoordinateCharacter(path[i])) i++;
            if (i == path.Length || path[i] != ' ' || !Finite(path.AsSpan(x, i - x))) return false;
            var y = ++i;
            while (i < path.Length && CoordinateCharacter(path[i])) i++;
            if (!Finite(path.AsSpan(y, i - y))) return false;
            vertices++;
        }
        return vertices == 0;

        static bool CoordinateCharacter(char c) => c is >= '0' and <= '9' or '-' or '+' or '.' or 'E' or 'e';
        static bool Finite(ReadOnlySpan<char> text) =>
            double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value);
    }

    private static ImmutableDictionary<Guid, T> Index<T>(IReadOnlyList<T> items, Func<T, Guid> id) where T : class
    {
        if (items.Any(x => x is null || id(x) == Guid.Empty) || items.Select(id).Distinct().Count() != items.Count)
            throw new JsonException("Invalid map identities.");
        return items.ToImmutableDictionary(id);
    }

    private static bool ValidHash(string hash) =>
        hash.Length == 64 && hash.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    internal static AppliedRoomStatus Status(RoomStatus status) => status switch
    {
        RoomStatus.Neutral => AppliedRoomStatus.Neutral, RoomStatus.Success => AppliedRoomStatus.Success,
        RoomStatus.Warning => AppliedRoomStatus.Warning, RoomStatus.Danger => AppliedRoomStatus.Danger,
        _ => throw new JsonException("Invalid canonical map status.")
    };

    public void Dispose() { IsDisposed = true; retained = null; }
}
