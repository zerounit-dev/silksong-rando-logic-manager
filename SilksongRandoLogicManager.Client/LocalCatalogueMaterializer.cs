using System.Collections.Immutable;
using System.Text.Json;
using SilksongRandoLogicManager.Contracts;

namespace SilksongRandoLogicManager.Client;

internal sealed record LocalRoomFacts(ImmutableDictionary<Guid, ConfirmedRoomFacts> Rooms,
    ImmutableDictionary<Guid, RoomStatus> Statuses, ImmutableArray<Guid> Order, ImmutableArray<CatalogueGroup> Groups)
{
    internal ImmutableHashSet<Guid> ChangedRooms { get; init; } = [];
}

internal static class LocalCatalogueMaterializer
{
    internal static async Task<LocalRoomFacts> MergeAsync(LocalCatalogueReply read, LocalRoomFacts previous,
        IReadOnlyDictionary<Guid, bool> images, Func<Task> yield, CancellationToken token, LocalLoadWork? observation = null)
    {
        var work = 0;
        async Task Checkpoint()
        {
            token.ThrowIfCancellationRequested();
            if (++work % 128 == 0) { await yield(); token.ThrowIfCancellationRequested(); }
        }
        var rooms = previous.Rooms;
        var changedRooms = ImmutableHashSet.CreateBuilder<Guid>();
        var inventory = read.Inventory!.ToDictionary(x => x.Id);
        foreach (var id in rooms.Keys)
        {
            if (!inventory.ContainsKey(id)) { rooms = rooms.Remove(id); changedRooms.Add(id); }
            await Checkpoint();
        }
        foreach (var r in read.Rooms!)
        {
            observation?.Row(LogicCacheTable.Rooms);
            var id = r.Observation.RoomId;
            if (!inventory.ContainsKey(id)) throw new JsonException("Uninventoried global-purpose Room.");
            var transitions = ImmutableArray.CreateBuilder<TransitionLookupFacts>();
            var names = ImmutableArray.CreateBuilder<CheckLookupFacts>();
            var requirements = ImmutableArray.CreateBuilder<string>();
            foreach (var x in r.Transitions)
            {
                observation?.Row(LogicCacheTable.RoomTransitions);
                transitions.Add(x.FreezeFacts());
                if (!x.IsArchived) requirements.Add(x.Requirements!);
                await Checkpoint();
            }
            foreach (var x in r.Connections)
            {
                observation?.Row(LogicCacheTable.SubroomConnections);
                if (!x.IsArchived) requirements.Add(x.Requirements!);
                await Checkpoint();
            }
            foreach (var x in r.Checks)
            {
                observation?.Row(LogicCacheTable.CheckLocations);
                names.Add(x.FreezeFacts());
                if (!x.IsArchived) requirements.Add(x.Requirements!);
                await Checkpoint();
            }
            var header = new RoomLookupHeader(r.Identity.Freeze(), r.Values.Freeze(),
                r.RoomGroupId, r.SortOrder, LocalCatalogueValidation.Status(r.CompletionStatus), r.SceneImage.Freeze(),
                new(images.TryGetValue(id, out var known) ? known : null));
            var value = ConfirmedRoomFacts.Reuse(new(r.Observation.Freeze(), header,
                transitions.ToImmutable(), names.ToImmutable(), requirements.ToImmutable()), previous.Rooms.GetValueOrDefault(id));
            rooms = rooms.SetItem(id, value);
            if (!ReferenceEquals(value, previous.Rooms.GetValueOrDefault(id))) changedRooms.Add(id);
            await Checkpoint();
        }
        var statuses = previous.Statuses;
        foreach (var id in statuses.Keys) if (!inventory.ContainsKey(id)) statuses = statuses.Remove(id);
        var order = ImmutableArray.CreateBuilder<Guid>(read.Inventory!.Length);
        foreach (var stamp in read.Inventory)
        {
            if (!rooms.TryGetValue(stamp.Id, out var room) || room.Observation.CacheFlagUtc.Ticks !=
                stamp.CacheFlagTicks
                || room.Header.CompletionStatus != Status(stamp.CompletionStatus))
                throw new JsonException("Incomplete local global-purpose Room coverage.");
            bool? exists = images.TryGetValue(stamp.Id, out var known) ? known : null;
            if (room.Header.Metadata.ImageExists != exists)
            {
                rooms = rooms.SetItem(stamp.Id, room with { Header = room.Header with { Metadata = new(exists) } });
                changedRooms.Add(stamp.Id);
            }
            if (!statuses.TryGetValue(stamp.Id, out var old) || old != room.Header.CompletionStatus)
                statuses = statuses.SetItem(stamp.Id, room.Header.CompletionStatus);
            order.Add(stamp.Id); await Checkpoint();
        }
        var groups = ImmutableArray.CreateBuilder<CatalogueGroup>();
        foreach (var r in read.Groups!)
        {
            observation?.Row(LogicCacheTable.RoomGroups);
            groups.Add(r.Freeze()); await Checkpoint();
        }
        var groupIds = groups.Select(x => x.Id).ToHashSet();
        foreach (var room in rooms.Values)
        {
            if (room.Header.RoomGroupId is { } group && !groupIds.Contains(group)) throw new JsonException("Missing global group dependency.");
            await Checkpoint();
        }
        var ordered = order.ToImmutable(); var grouped = groups.ToImmutable();
        return new(rooms, statuses, previous.Order.SequenceEqual(ordered) ? previous.Order : ordered,
            previous.Groups.SequenceEqual(grouped) ? previous.Groups : grouped) { ChangedRooms = changedRooms.ToImmutable() };
    }
    private static RoomStatus Status(int value) => value switch {
        0 => RoomStatus.Neutral, 1 => RoomStatus.Success, 2 => RoomStatus.Warning, 3 => RoomStatus.Danger,
        _ => throw new JsonException("Invalid stored completion.") };
}
