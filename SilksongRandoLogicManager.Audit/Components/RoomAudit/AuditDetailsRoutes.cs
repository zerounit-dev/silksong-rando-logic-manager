using System.Collections.Immutable;
using Silksong_Rando_Logic_Manager.Services;

namespace Silksong_Rando_Logic_Manager.Components.RoomAudit;

// One presentation ranking per physical inventory. Keep discovery order for
// the solver and exact route ownership; never copy the route descriptors.
internal sealed class AuditDetailsRoutes
{
    private readonly int[] numberByDiscovery;
    internal AuditPhysicalRoutes Physical { get; }
    internal ImmutableArray<AuditPhysicalRoute> Ranked { get; }

    internal AuditDetailsRoutes(PreparedAuditRoom room, AuditPhysicalRoutes physical, CancellationToken token)
    {
        Physical = physical;
        token.ThrowIfCancellationRequested();
        Ranked = physical.Paths.Order(Comparer<AuditPhysicalRoute>.Create(Compare)).ToImmutableArray();
        numberByDiscovery = new int[Ranked.Length];
        for (var index = 0; index < Ranked.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            numberByDiscovery[Ranked[index].DiscoveryOrdinal] = index + 1;
        }
        token.ThrowIfCancellationRequested();

        int Compare(AuditPhysicalRoute left, AuditPhysicalRoute right)
        {
            var count = left.Steps.Length.CompareTo(right.Steps.Length);
            if (count != 0) return count;
            for (var i = 0; i < left.Steps.Length; i++)
            {
                var order = room.Row(left.Steps[i]).Handle.Index.CompareTo(room.Row(right.Steps[i]).Handle.Index);
                if (order != 0) return order;
            }
            return 0;
        }
    }

    internal int Number(AuditPhysicalRoute route) => numberByDiscovery[route.DiscoveryOrdinal];
    internal bool Contains(AuditPhysicalRoute route) => (uint)route.DiscoveryOrdinal < (uint)Physical.Paths.Length
        && ReferenceEquals(Physical.Paths[route.DiscoveryOrdinal], route);

    internal AuditMinimumKits OrderSupport(AuditMinimumKits answer, CancellationToken token)
    {
        var kits = ImmutableArray.CreateBuilder<AuditMinimumKit>(answer.Kits.Length);
        foreach (var kit in answer.Kits)
        {
            token.ThrowIfCancellationRequested();
            kits.Add(kit.Routes.Length < 2 ? kit : kit with { Routes = kit.Routes.OrderBy(Number).ToImmutableArray() });
        }
        token.ThrowIfCancellationRequested();
        return answer with { Kits = kits.MoveToImmutable() };
    }
}
