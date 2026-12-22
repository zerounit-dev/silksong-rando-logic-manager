using System.Collections.Immutable;
using System.Diagnostics;

namespace Silksong_Rando_Logic_Manager.Services;

internal sealed record AuditMinimumKit(ImmutableArray<AuditCondition> Header, ImmutableArray<AuditCondition> Body,
    ImmutableArray<AuditPhysicalRoute> Routes);
internal sealed record AuditMinimumKits(ImmutableArray<AuditMinimumKit> Kits, ImmutableArray<AuditAnalysisIssue> Unresolved);

// This consumer needs sufficient conditions, not a family of authored choices
// and display witnesses. Own-gate consumers still use the exact AER2 publication.
internal sealed class AuditMinimumKitPreparation(PreparedAuditRoom room, AuditRequirementsContext requirements, CancellationToken token)
{
    private static readonly AuditConditionKey Run = new(AuditConditionKind.Fact, "move:dash:run");
    private static readonly AuditConditionKey Left = new(AuditConditionKind.Fact, "move:dash:left");
    private static readonly AuditConditionKey Right = new(AuditConditionKind.Fact, "move:dash:right");
    private static readonly Vector Free = new([]);
    private readonly Dictionary<AuditRowHandle, Antichain> gates = [];
    private readonly Dictionary<AuditConditionKey, AuditConditionMetadata> metadata = [];
    private readonly HashSet<AuditAnalysisIssue> seenIssues = [];
    private readonly List<AuditAnalysisIssue> unresolved = [];
    private int operations;
    private long slice = Stopwatch.GetTimestamp();

    internal async Task<AuditMinimumKits> PrepareAsync(AuditPhysicalRoutes physical)
    {
        foreach (var issue in physical.Unresolved) AddIssue(issue);
        var roots = new Dictionary<AuditStart, Prefix>();
        var minimum = new Antichain();
        foreach (var route in physical.Paths)
        {
            token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(room.Owner, route.Owner)) throw new InvalidOperationException("Audit route snapshot mismatch");
            if (!roots.TryGetValue(route.Origin, out var prefix)) roots.Add(route.Origin, prefix = new(Neutral()));
            foreach (var step in route.Steps)
            {
                var row = room.Row(step).Handle;
                if (!prefix.Children.TryGetValue(row, out var next))
                {
                    next = new(await AndAsync(prefix.Family, await GateAsync(step, row)));
                    prefix.Children.Add(row, next);
                }
                prefix = next;
            }
            // A target row is conjoined last, not followed as another movement.
            var local = route.OwnGate is { } own ? await AndAsync(prefix.Family, await GateAsync(own, room.Row(own).Handle)) : prefix.Family;
            foreach (var candidate in local.Entries)
                await InsertAsync(minimum, candidate);
        }
        var kits = ImmutableArray.CreateBuilder<AuditMinimumKit>(minimum.Entries.Count);
        foreach (var kit in minimum.Entries)
        {
            await CheckpointAsync();
            var support = await SupportingRoutesAsync(kit, physical);
            var header = ImmutableArray.CreateBuilder<AuditCondition>();
            var body = ImmutableArray.CreateBuilder<AuditCondition>();
            foreach (var constraint in kit.Conditions)
            {
                var info = metadata[constraint.Key];
                (AuditFixedHeaders.Includes(constraint.Key, info) ? header : body).Add(info.Display(constraint));
            }
            kits.Add(new(header.OrderBy(HeaderOrder).ToImmutableArray(), body.ToImmutable(), support));
        }
        token.ThrowIfCancellationRequested();
        return new(kits.MoveToImmutable(), unresolved.ToImmutableArray());
    }

    private async ValueTask<ImmutableArray<AuditPhysicalRoute>> SupportingRoutesAsync(Vector kit, AuditPhysicalRoutes physical)
    {
        var routes = ImmutableArray.CreateBuilder<AuditPhysicalRoute>();
        var byRow = new Dictionary<AuditRowHandle, bool>();
        foreach (var route in physical.Paths)
        {
            await CheckpointAsync();
            var passes = true;
            foreach (var step in route.Steps)
            {
                if (await CoversAsync(step)) continue;
                passes = false;
                break;
            }
            if (passes && (route.OwnGate is not { } terminal || await CoversAsync(terminal))) routes.Add(route);
        }
        return routes.ToImmutable();

        async ValueTask<bool> CoversAsync(AuditRow gate)
        {
            await CheckpointAsync();
            var row = room.Row(gate).Handle;
            if (byRow.TryGetValue(row, out var covered)) return covered;
            covered = await CoversGateAsync(kit, gates[row].Entries);
            byRow.Add(row, covered);
            return covered;
        }
    }

    private async ValueTask<bool> CoversGateAsync(Vector kit, IReadOnlyList<Vector> terms)
    {
        // Dominance preserves the gate's OR truth, but an OR can cover the
        // entire kit without any term individually covering it.
        foreach (var term in terms)
        {
            await CheckpointAsync();
            if (term.WeakerOrEqual(kit)) return true;
        }
        if (terms.Count == 0) return false;

        var restricted = ImmutableDictionary<AuditConditionKey, int>.Empty;
        foreach (var condition in kit.Conditions)
        {
            await CheckpointAsync();
            var atom = CoverageAtom.For(condition);
            restricted = restricted.SetItem(atom.Axis, restricted.GetValueOrDefault(atom.Axis, DomainMask(atom.Axis)) & atom.Mask);
        }
        var pending = new Stack<ImmutableDictionary<AuditConditionKey, int>>();
        pending.Push(restricted);
        while (pending.TryPop(out var cube))
        {
            await CheckpointAsync();
            while (true)
            {
                // A counterexample must miss EVERY complete term. Pick the
                // compatible term with fewest undecided atoms. No independent
                // union of coordinate projections can establish coverage.
                var fewest = int.MaxValue;
                CoverageAtom pivot = default;
                foreach (var term in terms)
                {
                    await CheckpointAsync();
                    var uncertain = 0;
                    var overlaps = true;
                    CoverageAtom first = default;
                    foreach (var condition in term.Conditions)
                    {
                        await CheckpointAsync();
                        var atom = CoverageAtom.For(condition);
                        var possible = cube.GetValueOrDefault(atom.Axis, DomainMask(atom.Axis));
                        var match = possible & atom.Mask;
                        if (match == 0) { overlaps = false; break; }
                        if (match != possible && uncertain++ == 0) first = atom;
                    }
                    if (!overlaps || uncertain >= fewest) continue;
                    fewest = uncertain;
                    pivot = first;
                    if (fewest <= 1) break;
                }
                if (fewest == 0) break; // An admitted term contains the whole cube.
                if (fewest == int.MaxValue) return false; // No term meets this nonempty legal cube.

                var domain = cube.GetValueOrDefault(pivot.Axis, DomainMask(pivot.Axis));
                // These halves partition the cube. With just one undecided
                // atom, the matching half is already covered by this term.
                if (fewest > 1) pending.Push(cube.SetItem(pivot.Axis, domain & pivot.Mask));
                cube = cube.SetItem(pivot.Axis, domain & ~pivot.Mask);
            }
        }
        return true;
    }

    private int DomainMask(AuditConditionKey axis) => axis == Run ? 0b11111 : axis.Kind switch
    {
        AuditConditionKind.Level => requirements.Advanced ? 0b11111 : 0b00001,
        AuditConditionKind.Act => 0b111,
        AuditConditionKind.Fact or AuditConditionKind.SoulMode => 0b11,
        _ => throw new InvalidOperationException("Unknown audit coverage domain")
    };

    // Dash is ONE axis with legal states (off, Run only, Left, Right, Both),
    // not three independently selectable Boolean coordinates.
    private readonly record struct CoverageAtom(AuditConditionKey Axis, int Mask)
    {
        internal static CoverageAtom For(AuditConstraint constraint)
        {
            var key = constraint.Key;
            var value = constraint.Value;
            if (key == Run || key == Left || key == Right)
            {
                var on = key == Run ? 0b11110 : key == Left ? 0b10100 : 0b11000;
                return new(Run, value == 1 ? on : 0b11111 ^ on);
            }
            return new(key, key.Kind switch
            {
                AuditConditionKind.Level => (0b11111 << value) & 0b11111,
                AuditConditionKind.Act => value,
                AuditConditionKind.Fact or AuditConditionKind.SoulMode => 1 << value,
                _ => throw new InvalidOperationException("Unknown audit coverage constraint")
            });
        }
    }

    private static int HeaderOrder(AuditCondition condition) => condition.Kind == "soul-mode" ? 0 : condition.Kind == "act" ? 7
        : AuditFixedHeaders.Settings.IndexOf(condition.Key["setting:".Length..]) + 1;
    private void AddIssue(AuditAnalysisIssue issue)
    {
        if (seenIssues.Add(issue)) unresolved.Add(issue);
    }

    private async ValueTask<Antichain> GateAsync(AuditRow source, AuditRowHandle row)
    {
        if (gates.TryGetValue(row, out var cached)) return cached;
        // One shared typed plan, including ARM1 admission and original authored /
        // bound boundaries. Do not instantiate the MDD or presentation solver here.
        var program = AuditRequirementProgram.Own(room, source, requirements, token);
        foreach (var issue in program.Issues)
            if (issue.Unresolved) AddIssue(new(source, issue.Reason));
        foreach (var (key, value) in AuditConditionMetadata.Collect(program, token)) metadata.TryAdd(key, value);
        var families = new Antichain[program.Nodes.Length];
        foreach (var node in program.Nodes)
        {
            await CheckpointAsync();
            switch (node.Kind)
            {
                case AuditProgramKind.True: families[node.Index] = Neutral(); break;
                case AuditProgramKind.False:
                case AuditProgramKind.Unresolved: families[node.Index] = new(); break;
                case AuditProgramKind.Condition:
                    var condition = node.Condition!.Value;
                    families[node.Index] = condition.Key.Kind switch
                    {
                        AuditConditionKind.Level when condition.Value == 0 => Neutral(),
                        AuditConditionKind.Level when !requirements.Advanced => new(),
                        AuditConditionKind.Act when condition.Value == 7 => Neutral(),
                        _ => Singleton(new([condition]))
                    };
                    break;
                case AuditProgramKind.Application: families[node.Index] = families[node.Children[0]]; break;
                case AuditProgramKind.AuthoredAnd:
                case AuditProgramKind.BoundAll:
                    var product = Neutral();
                    foreach (var child in node.Children)
                    {
                        product = await AndAsync(product, families[child]);
                        if (product.Entries.Count == 0) break;
                    }
                    families[node.Index] = product;
                    break;
                case AuditProgramKind.Alternative:
                    var union = new Antichain();
                    foreach (var child in node.Children)
                        foreach (var candidate in families[child].Entries)
                            await InsertAsync(union, candidate);
                    families[node.Index] = union;
                    break;
                default: throw new InvalidOperationException("Unexpected endpoint kit program operator");
            }
        }
        var result = families[program.Root];
        gates.Add(row, result);
        return result;
    }

    private async ValueTask<Antichain> AndAsync(Antichain left, Antichain right)
    {
        if (left.Entries.Count == 0) return left;
        if (right.Entries.Count == 0) return right;
        if (left.IsNeutral) return right;
        if (right.IsNeutral) return left;
        var result = new Antichain();
        foreach (var a in left.Entries)
            foreach (var b in right.Entries)
            {
                await CheckpointAsync();
                if (a.Conjoin(b) is { } candidate) await InsertAsync(result, candidate);
            }
        return result;
    }

    private async ValueTask InsertAsync(Antichain family, Vector candidate)
    {
        await CheckpointAsync();
        if (family.Exact.Contains(candidate)) return;
        // A presently retained weaker vector also covers any retained vector
        // dominated by candidate, so no deletion is needed when insertion fails.
        foreach (var existing in family.Entries)
        {
            await CheckpointAsync();
            if (existing.WeakerOrEqual(candidate)) return;
        }
        for (var index = family.Entries.Count - 1; index >= 0; index--)
        {
            await CheckpointAsync();
            var existing = family.Entries[index];
            if (!candidate.WeakerOrEqual(existing)) continue;
            family.Entries.RemoveAt(index);
            family.Exact.Remove(existing);
        }
        family.Entries.Add(candidate);
        family.Exact.Add(candidate);
    }

    private async ValueTask CheckpointAsync()
    {
        // Check inside candidate/comparison loops, not just between whole routes.
        // A browser turn yields to input/rendering; it never publishes half an answer.
        if ((++operations & 63) != 0) return;
        token.ThrowIfCancellationRequested();
        if (Stopwatch.GetElapsedTime(slice).TotalMilliseconds < 8) return;
        await Task.Delay(1, token);
        slice = Stopwatch.GetTimestamp();
    }

    private static Antichain Singleton(Vector vector) => new() { Entries = { vector }, Exact = { vector } };
    private static Antichain Neutral() => Singleton(Free);

    private sealed class Antichain
    {
        internal readonly List<Vector> Entries = [];
        internal readonly HashSet<Vector> Exact = [];
        internal bool IsNeutral => Entries.Count == 1 && ReferenceEquals(Entries[0], Free);
    }

    private sealed class Prefix(Antichain family)
    {
        internal Antichain Family { get; } = family;
        internal Dictionary<AuditRowHandle, Prefix> Children { get; } = [];
    }

    // Sorted structural keys; hashing only accelerates exact equality. Under
    // the bound domain double implication has one canonical vector (rank zero
    // and a total Act mask are absent, positive dash sides imply positive Run).
    // At any boundary P=>Q implies (P AND S)=>(Q AND S) for every suffix S.
    // Auto facts never enter these vectors, so replacements carry no future state.
    private sealed class Vector(ImmutableArray<AuditConstraint> conditions) : IEquatable<Vector>
    {
        private readonly int hash = Fingerprint(conditions);
        internal ImmutableArray<AuditConstraint> Conditions { get; } = conditions;
        private bool ImpliesRun { get; } = conditions.Any(item => item.Value == 1 && (item.Key == Left || item.Key == Right));

        private static int Fingerprint(ImmutableArray<AuditConstraint> items)
        {
            var hash = new HashCode();
            foreach (var item in items) hash.Add(item);
            return hash.ToHashCode();
        }
        public bool Equals(Vector? other) => other is not null && hash == other.hash && Conditions.AsSpan().SequenceEqual(other.Conditions.AsSpan());
        public override bool Equals(object? obj) => obj is Vector other && Equals(other);
        public override int GetHashCode() => hash;
        private static int Compare(AuditConditionKey a, AuditConditionKey b) =>
            a.Kind == b.Kind ? StringComparer.Ordinal.Compare(a.Key, b.Key) : a.Kind.CompareTo(b.Kind);

        internal bool WeakerOrEqual(Vector stronger)
        {
            var index = 0;
            foreach (var condition in Conditions)
            {
                if (condition.Key == Run && condition.Value == 1 && stronger.ImpliesRun) continue;
                while (index < stronger.Conditions.Length && Compare(stronger.Conditions[index].Key, condition.Key) < 0) index++;
                if (index == stronger.Conditions.Length || !AuditFixedHeaders.CoversSameKey(condition, stronger.Conditions[index])) return false;
            }
            return true;
        }

        internal Vector? Conjoin(Vector other)
        {
            if (ReferenceEquals(this, other)) return this;
            var a = Conditions.AsSpan(); var b = other.Conditions.AsSpan();
            var merged = ImmutableArray.CreateBuilder<AuditConstraint>();
            int i = 0, j = 0, runIndex = -1;
            var hasSide = false;
            while (i < a.Length || j < b.Length)
            {
                AuditConstraint item;
                var order = i == a.Length ? 1 : j == b.Length ? -1 : Compare(a[i].Key, b[j].Key);
                if (order < 0) item = a[i++];
                else if (order > 0) item = b[j++];
                else
                {
                    var left = a[i++]; var right = b[j++];
                    var binding = AuditConstraintNormalization.Merge(left.Key, left.Value, right.Value);
                    if (!binding.Compatible) return null;
                    item = new(left.Key, binding.Value!.Value);
                }
                if (item.Key == Run) runIndex = merged.Count;
                if (item.Value == 1 && (item.Key == Left || item.Key == Right)) hasSide = true;
                merged.Add(item);
            }
            if (runIndex >= 0 && hasSide)
            {
                if (merged[runIndex].Value != 1) return null;
                merged.RemoveAt(runIndex);
            }
            return new(merged.ToImmutable());
        }
    }
}
