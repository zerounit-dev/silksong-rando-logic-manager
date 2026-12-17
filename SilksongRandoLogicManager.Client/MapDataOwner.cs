using System.Collections.Immutable;
using System.Text.Json;
using Silksong_Rando_Logic_Manager.Services;
using SilksongRandoLogicManager.Contracts;
using SilksongRandoLogicManager.Contracts.Diagnostics;

namespace SilksongRandoLogicManager.Client;

/// <summary>One map owner across Home and Room. Geometry depends on the accepted
/// canvas, displayed outlines and effective ownership, never on camera or status.</summary>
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
        internal required ImmutableArray<MapProjectionPiece> ProjectionInputs { get; init; }
        internal required ImmutableDictionary<Guid, ConfirmedRoomFacts> Canonical { get; set; }
        internal MapDataMap? Map => Input.Maps.SingleOrDefault();
        internal GlobalAreaMapGeometryView? Geometry { get; set; }
        internal AreaMapDecorationView? Decoration { get; set; }
        internal ImmutableDictionary<Guid, ConfirmedRoomFacts>? LabelSource { get; set; }
        internal ImmutableDictionary<Guid, RoomStatus>? StatusSource { get; set; }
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
        var candidate = Create(frozen, zones, pieces, associations, rooms, retained);
        preparation?.End();
        return candidate;
    }

    internal Entry Synchronize(ImmutableDictionary<Guid, ConfirmedRoomFacts> rooms,
        ImmutableDictionary<Guid, RoomStatus> statuses, long observation = 0)
    {
        using var synchronization = observation != 0 ? OperationTiming.Start("local-map-retained-input-synchronize", parent: observation) : null;
        var entry = retained ?? throw new InvalidOperationException("No accepted map input.");
        if (ReferenceEquals(entry.Canonical, rooms)) { synchronization?.End(TimingOutcome.Skipped); return entry; }
        var lifecycleChanged = false;
        foreach (var id in entry.AssociatedRooms)
        {
            if (!rooms.TryGetValue(id, out var room)) { lifecycleChanged = true; continue; }
            if (!statuses.ContainsKey(id)) throw new JsonException("Canonical map owner lacks status.");
            if (room.Header.Observation.IsArchived != entry.Canonical[id].Header.Observation.IsArchived) lifecycleChanged = true;
        }
        synchronization?.End();
        if (!lifecycleChanged) { entry.Canonical = rooms; return entry; }

        // Retire only formerly admitted associations after confirmed removal.
        // An archived room still exists; its effective ownership is masked.
        var associations = entry.Associations.ToImmutableDictionary(x => x.Key,
            x => x.Value is { } id && rooms.ContainsKey(id) ? x.Value : null);
        return Create(entry.Input, entry.Zones, entry.Pieces, associations, rooms, entry);
    }

    private static Entry Create(MapDataSnapshot input, ImmutableDictionary<Guid, MapDataZone> zones,
        ImmutableDictionary<Guid, MapDataPiece> pieces, ImmutableDictionary<Guid, Guid?> associations,
        ImmutableDictionary<Guid, ConfirmedRoomFacts> rooms, Entry? prior)
    {
        Guid? Effective(Guid id) => associations[id] is { } room && !rooms[room].Header.Observation.IsArchived ? room : null;
        var roomZones = pieces.Values.Select(x => (Owner: Effective(x.Id), x.MapZoneId)).Where(x => x.Owner is not null)
            .GroupBy(x => x.Owner!.Value)
            .ToImmutableDictionary(g => g.Key, g => g.Select(x => x.MapZoneId).Distinct().Select(id => zones[id]).ToImmutableArray());
        var inputs = pieces.Values.Where(x => x.IsDisplayed && x.Outline is not null)
            .OrderBy(x => x.Id).Select(x => new MapProjectionPiece(x.Id, Effective(x.Id), x.Z, x.Outline!)).ToImmutableArray();
        var map = input.Maps.SingleOrDefault();
        var reuse = prior is not null && map is not null && prior.Map is { } previousMap &&
            map.Id == previousMap.Id && map.Width == previousMap.Width && map.Height == previousMap.Height &&
            prior.ProjectionInputs.SequenceEqual(inputs);
        var geometry = reuse ? prior!.Geometry : null;
        return new Entry
        {
            Input = input, Zones = zones, Pieces = pieces, Associations = associations, Canonical = rooms,
            AssociatedRooms = associations.Values.OfType<Guid>().ToImmutableHashSet(), RoomZones = roomZones,
            ProjectionInputs = reuse ? prior!.ProjectionInputs : inputs, Geometry = geometry
        };
    }

    internal LandingAreaMapView Landing(Entry entry, ImmutableDictionary<Guid, ConfirmedRoomFacts> rooms,
        ImmutableDictionary<Guid, RoomStatus> statuses, long observation = 0)
    {
        var map = entry.Map;
        if (map is null) return new(LandingAreaMapState.NoImportedMap, null);
        if (map.ImageSha256 is null) return new(LandingAreaMapState.UnusableGeometry, null);
        var bounds = MapContextSelection.MapBounds(map)!;
        return new(LandingAreaMapState.Ready, Surface(entry, map, bounds,
            new("map-wireframe", map.Id.ToString(), bounds, null, false), rooms, statuses, observation));
    }

    internal RoomMapContextView Room(Entry entry, Guid room, ImmutableDictionary<Guid, ConfirmedRoomFacts> rooms,
        ImmutableDictionary<Guid, RoomStatus> statuses, long observation = 0)
    {
        var map = entry.Map;
        if (map is null) return new(room, RoomMapContextState.NoImportedMap, null);
        if (map.ImageSha256 is null) return new(room, RoomMapContextState.UnusableGeometry, null);
        var bounds = MapContextSelection.MapBounds(map)!;
        var linked = entry.RoomZones.GetValueOrDefault(room, []);
        // Count even linked zones with no displayed bounds; a hidden linked piece
        // still counts toward context membership, just never toward click geometry.
        var zone = linked.Length == 1 && MapContextSelection.ZoneBounds(linked[0]) is { } display
            ? (Id: (Guid?)linked[0].Id, Bounds: MapContextSelection.ProjectZone(display, bounds))
            : (Id: (Guid?)null, Bounds: bounds);
        var key = zone.Id is { } id ? $"room-context-{id:N}" : $"room-context-map-{map.Id:N}";
        return new(room, RoomMapContextState.Ready, Surface(entry, map, bounds,
            new($"room-map-context-{room:N}", key, zone.Bounds, room, true), rooms, statuses, observation));
    }

    private static AreaMapSurfaceView Surface(Entry entry, MapDataMap map, MapSvgBounds bounds,
        AreaMapHostContextView context, ImmutableDictionary<Guid, ConfirmedRoomFacts> rooms,
        ImmutableDictionary<Guid, RoomStatus> statuses, long observation)
    {
        using var surface = observation != 0 ? OperationTiming.Start("local-map-demanded-surface", parent: observation) : null;
        if (entry.Geometry is null)
        {
            using var projection = surface is not null ? OperationTiming.Start("local-map-geometry-projection", parent: surface.Id) : null;
            var work = projection is not null ? new MapProjectionObservation() : null;
            var owners = MapPieceProjection.Project(entry.ProjectionInputs, bounds, work).ToImmutableArray();
            entry.Geometry = new(map.Id, bounds, owners);
            if (projection is not null) { LocalLoadWork.Geometry(projection, work!); projection.End(); }
        }
        if (entry.Decoration is not { } decoration || !ReferenceEquals(entry.LabelSource, rooms) || !ReferenceEquals(entry.StatusSource, statuses))
        {
            var owners = entry.Geometry.Owners;
            var linked = owners.Where(x => x.ActiveResolvedRoomId is not null).ToImmutableDictionary(x => x.ActiveResolvedRoomId!.Value,
                x =>
                {
                    var id = x.ActiveResolvedRoomId!.Value;
                    return new AreaMapOwnerDecoration(id, null, rooms[id].Header.Values.FriendlyName, Status(statuses[id]));
                });
            var unlinked = entry.Decoration?.Unlinked ?? owners.Where(x => x.UnlinkedPieceId is not null)
                .ToImmutableDictionary(x => x.UnlinkedPieceId!.Value, x =>
                {
                    var piece = entry.Pieces[x.UnlinkedPieceId!.Value];
                    return new AreaMapOwnerDecoration(null, piece.Id,
                        $"unlinked | {entry.Zones[piece.MapZoneId].InGameId} | {piece.PieceName}", AppliedRoomStatus.Neutral);
                });
            entry.LabelSource = rooms;
            entry.StatusSource = statuses;
            entry.Decoration = decoration = new(linked, unlinked, map.ImageSha256!);
        }
        surface?.End();
        return new(entry.Geometry, decoration, context);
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
