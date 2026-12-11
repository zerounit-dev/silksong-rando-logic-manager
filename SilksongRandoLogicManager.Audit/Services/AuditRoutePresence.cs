using System.Collections.Immutable;

namespace Silksong_Rando_Logic_Manager.Services;

// Project admitted choices directly into typed sets at original program
// boundaries. Placement, count, and hidden witness choices are not output fields.
internal sealed class AuditRoutePresenceQuery : AuditFamilyQuery
{
    private readonly Dictionary<int, List<int>> emissions = [];
    private readonly CancellationToken token;
    private AuditFamilyProduct? product;
    private AuditRelation? neutral;
    internal override AuditFiniteSchema Schema { get; }

    internal AuditRoutePresenceQuery(AuditStaticLanes layout, IReadOnlyDictionary<AuditApplicationVariant, int> fields,
        CancellationToken token)
    {
        this.token = token;
        Schema = new(Enumerable.Repeat(2, fields.Count).ToImmutableArray());
        foreach (var lane in layout.Lanes)
            foreach (var (use, value) in lane.Contributions)
            {
                token.ThrowIfCancellationRequested();
                var node = layout.EmissionNode(use);
                if (!emissions.TryGetValue(node, out var at)) { at = []; emissions.Add(node, at); }
                at.AddRange(lane.Packets[value]!.Tokens.Select(part => fields[part.Variant]));
            }
    }

    private AuditRelation Vector(AuditMddArena output, IReadOnlyCollection<int> present)
    {
        var bits = new bool[Schema.Count]; foreach (var field in present) bits[field] = true;
        var result = output.True;
        for (var field = bits.Length - 1; field >= 0; field--)
        {
            token.ThrowIfCancellationRequested();
            result = bits[field] ? output.Mk(field, [output.False, result]) : output.Mk(field, [result, output.False]);
        }
        return result;
    }
    internal override AuditRelation Neutral(AuditMddArena output) => neutral ??= Vector(output, []);
    internal override AuditRelation Scalar(AuditMddArena output, AuditProgramNode node, bool selected) => Neutral(output);
    internal override AuditFieldMerge Merge(AuditProgramKind boundary, int field, int state, int left, int right) =>
        new(true, left | right, 0);
    internal override AuditRelation Finish(AuditMddArena output, AuditProgramNode node, AuditRelation family, bool selected)
    {
        if (!emissions.TryGetValue(node.Index, out var at)) return family;
        product ??= new(output, this, token);
        return product.Apply(AuditProgramKind.BoundAll, family, Vector(output, at));
    }
}

internal sealed class AuditRoutePresence
{
    private readonly AuditStaticLanes layout;
    private readonly CancellationToken token;
    private readonly AuditMddArena source;
    private readonly AuditGuardedFamily family;
    private readonly ImmutableDictionary<AuditApplicationVariant, int> fields;
    private readonly ImmutableDictionary<AuditLaneUse, AuditRelation> activation;
    private readonly ImmutableArray<ImmutableArray<AuditRelation>> sourceFeatures;
    private readonly ImmutableArray<AuditRelation>[] laneCases;
    private readonly Dictionary<string, int>?[] recipes;
    private readonly Dictionary<(int Lane, int Value), AuditRelation> normalized = [];
    private readonly Dictionary<(int Lane, AuditApplicationVariant Variant), AuditRelation> seenEarlier = [];
    private AuditMddArena Sets => family.Output;

    internal AuditRoutePresence(AuditStaticLanes layout, AuditApplicationCounts counts, CancellationToken token)
    {
        this.layout = layout; this.token = token;
        source = counts.Compilation.Arena;
        fields = counts.Features.Select((feature, field) => KeyValuePair.Create(feature.Variant, field)).ToImmutableDictionary();
        activation = counts.Activations.ToImmutableDictionary(active => new AuditLaneUse(active.Occurrence, active.Variant.Refinement), active => active.Active);
        sourceFeatures = counts.Features.Select(feature =>
        {
            token.ThrowIfCancellationRequested();
            var absent = feature.EqualsCount[0];
            return ImmutableArray.Create(absent, source.Not(absent));
        }).ToImmutableArray();
        family = new(layout.Program, source, new AuditRoutePresenceQuery(layout, fields, token), token);
        laneCases = new ImmutableArray<AuditRelation>[layout.Lanes.Length];
        recipes = new Dictionary<string, int>?[layout.Lanes.Length];
        var seen = new Dictionary<AuditApplicationVariant, AuditRelation>();
        for (var index = 0; index < layout.Lanes.Length; index++)
        {
            var lane = layout.Lanes[index];
            var present = new Dictionary<AuditApplicationVariant, AuditRelation>();
            foreach (var (use, value) in lane.Contributions)
            {
                token.ThrowIfCancellationRequested();
                foreach (var part in lane.Packets[value]!.Tokens)
                    present[part.Variant] = source.Or(present.GetValueOrDefault(part.Variant, source.False), activation[use]);
            }
            foreach (var (variant, when) in present)
            {
                var before = seen.GetValueOrDefault(variant, source.False);
                seenEarlier.Add((index, variant), before);
                seen[variant] = source.Or(before, when);
            }
        }
    }

    private AuditRelation Preimage(AuditRelation sets) => AuditApplicationCounts.Preimage(sets, source, sourceFeatures, token);

    internal IEnumerable<AuditBagRectangle> Publish(AuditRelation scope)
    {
        var remaining = family.Build(scope);
        var members = scope;
        while (!remaining.IsEmpty)
        {
            token.ThrowIfCancellationRequested();
            var seed = FirstRepresentative(members);
            var (rectangle, sets) = Cover(seed, members, remaining);
            var covered = Preimage(sets);
            yield return new(rectangle, sets, source.And(scope, covered));
            remaining = Sets.Difference(remaining, sets);
            members = source.Difference(members, covered);
        }
    }

    internal AuditRelation Members(AuditBagRectangle rectangle, int lane, int value, AuditRelation scope)
    {
        var sets = rectangle.Bags;
        foreach (var part in layout.Lanes[lane].Packets[value]!.Tokens)
            sets = Sets.And(sets, Sets.EqualsValue(fields[part.Variant], 1));
        // Lane vocabularies are disjoint and the only joined packets are
        // single-token: these bits select exactly this rectangle option.
        return source.And(scope, Preimage(sets));
    }

    private ImmutableArray<AuditRelation> LaneCases(int index)
    {
        if (!laneCases[index].IsDefault) return laneCases[index];
        var lane = layout.Lanes[index];
        var cases = Enumerable.Repeat(source.False, lane.Packets.Length).ToArray(); cases[0] = source.True;
        foreach (var (use, contribution) in lane.Contributions)
        {
            token.ThrowIfCancellationRequested();
            var active = activation[use];
            var absent = source.Not(active);
            var next = Enumerable.Repeat(source.False, cases.Length).ToArray();
            for (var value = 0; value < cases.Length; value++)
            {
                if (cases[value].IsEmpty) continue;
                next[value] = source.Or(next[value], source.And(absent, cases[value]));
                var merged = value == 0 ? contribution : lane.Merge.GetValueOrDefault((value, contribution), 0);
                if (merged != 0) next[merged] = source.Or(next[merged], source.And(active, cases[value]));
            }
            cases = next;
        }
        return laneCases[index] = cases.ToImmutableArray();
    }

    private int[] FirstRepresentative(AuditRelation members)
    {
        // Query one authored lane at a time on the same remaining members.
        // Restrict with its original value (not the later display erasure).
        var seed = new int[layout.Lanes.Length];
        var seen = new HashSet<AuditApplicationVariant>();
        for (var lane = 0; lane < seed.Length; lane++)
        {
            token.ThrowIfCancellationRequested();
            var cases = LaneCases(lane);
            var value = 0;
            for (; value < cases.Length; value++)
            {
                var slice = source.And(members, cases[value]);
                if (slice.IsEmpty) continue;
                members = slice; break;
            }
            if (value == cases.Length) throw new InvalidOperationException("No selected-route lane value for admitted members");
            if (value == 0) continue;
            var packets = layout.Lanes[lane].Packets;
            var tokens = packets[value]!.Tokens;
            var unique = tokens.Where(part => seen.Add(part.Variant)).ToImmutableArray();
            if (unique.IsEmpty) continue;
            if (unique.Length != tokens.Length)
            {
                // Only synthetic direction folds have multiple tokens; every
                // supported subset already has a typed recipe in this lane.
                var table = recipes[lane] ??= Enumerable.Range(1, packets.Length - 1)
                    .ToDictionary(packet => AuditStaticLanes.PacketKey(packets[packet]!.Tokens));
                value = table[AuditStaticLanes.PacketKey(unique)];
            }
            seed[lane] = value;
        }
        return seed;
    }

    private AuditRelation NormalizedCase(int index, int value)
    {
        var key = (index, value);
        if (normalized.TryGetValue(key, out var ready)) return ready;
        var lane = layout.Lanes[index]; var original = LaneCases(index);
        var retained = lane.Packets[value]?.Tokens ?? [];
        var result = value == 0 ? original[0] : source.False;
        for (var packet = 1; packet < original.Length; packet++)
        {
            token.ThrowIfCancellationRequested();
            if (original[packet].IsEmpty) continue;
            var tokens = lane.Packets[packet]!.Tokens;
            if (retained.Any(part => !tokens.Contains(part))) continue;
            var when = original[packet];
            foreach (var part in tokens)
            {
                var before = seenEarlier[(index, part.Variant)];
                when = source.And(when, retained.Contains(part) ? source.Not(before) : before);
            }
            result = source.Or(result, when);
        }
        normalized.Add(key, result);
        return result;
    }

    private (AuditLaneRectangle, AuditRelation) Cover(int[] seed, AuditRelation members, AuditRelation remaining)
    {
        var used = new HashSet<int>();
        for (var lane = 0; lane < seed.Length; lane++)
        {
            if (layout.Lanes[lane].Packets[seed[lane]] is not { } packet) continue;
            foreach (var part in packet.Tokens) used.Add(fields[part.Variant]);
        }
        var sets = Sets.True;
        for (var field = Sets.Schema.Count - 1; field >= 0; field--)
        {
            token.ThrowIfCancellationRequested();
            sets = used.Contains(field) ? Sets.Mk(field, [Sets.False, sets]) : Sets.Mk(field, [sets, Sets.False]);
        }
        if (!Sets.Difference(sets, remaining).IsEmpty) throw new InvalidOperationException("Selected-route representative outside admitted sets");

        // Compare same-class cofactors along the representative prefix, in
        // typed set space, never as a family of normalized placements. Also
        // check the entire added stripe against the available sets: projected
        // equivalent layouts must not introduce cross-pairings or duplicates.
        var values = ImmutableArray.CreateBuilder<ImmutableArray<int>>(seed.Length);
        var prefix = members;
        for (var lane = 0; lane < seed.Length; lane++)
        {
            token.ThrowIfCancellationRequested();
            var table = layout.Lanes[lane];
            var first = seed[lane];
            var next = source.And(prefix, NormalizedCase(lane, first));
            var options = ImmutableArray.CreateBuilder<int>(); options.Add(first);
            if (first != 0 && table.Packets[first]!.Tokens is [{ Variant: var original }])
            {
                var anchor = fields[original];
                var stripe = Sets.Cofactor(sets, anchor, 1);
                AuditRelation? anchorSuffix = null;
                for (var value = 1; value < table.Packets.Length; value++)
                {
                    token.ThrowIfCancellationRequested();
                    if (table.JoinClasses[value] != table.JoinClasses[first] ||
                        table.Packets[value]!.Tokens is not [{ Variant: var alternative }]) continue;
                    var field = fields[alternative];
                    if (used.Contains(field)) continue;
                    var added = Sets.And(Sets.And(Sets.EqualsValue(anchor, 0), Sets.EqualsValue(field, 1)),
                        Sets.Cofactor(stripe, field, 0));
                    if (!Sets.Difference(added, remaining).IsEmpty) continue;
                    var matching = source.And(prefix, NormalizedCase(lane, value));
                    if (matching.IsEmpty) continue;
                    anchorSuffix ??= Without(family.Build(next), anchor);
                    if (Without(family.Build(matching), field).Node != anchorSuffix.Value.Node) continue;
                    sets = Sets.Or(sets, added); used.Add(field); options.Add(value);
                }
            }
            values.Add(options.ToImmutable());
            prefix = next;
        }
        return (new(values.MoveToImmutable()), sets);
    }

    private AuditRelation Without(AuditRelation sets, int field) =>
        Sets.And(Sets.EqualsValue(field, 0), Sets.Cofactor(sets, field, 1));
}
