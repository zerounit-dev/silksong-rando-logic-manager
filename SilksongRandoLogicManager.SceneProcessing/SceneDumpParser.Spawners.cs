namespace Silksong_Rando_Logic_Manager.Services;

public sealed record SceneSpawnerCandidate(Guid Id, Guid SourceObjectId, string SourceName, string SourcePath,
    string Identity, double X, double Y, string? JournalName);

public sealed partial class SceneDumpParser
{
    private void ResolveWorkbenchSpawners(SceneDumpReview review)
    {
        var facts = placement;
        var identities = placementIdentities;
        var prior = priorSpawnerHierarchy;
        placement = null;
        placementIdentities = null;
        priorSpawnerHierarchy = null;
        if (facts is not null && identities is not null)
            review.Spawners = new PlacementResolver(review.RootObjects, facts, identities).Resolve(prior);
    }

    private sealed class PlacementResolver
    {
        private sealed record AlternateBranch(string Output, string Vector, string Event, string? Lookup);
        private sealed record NodePath(SceneDumpObject Actor, PlacementFsm Fsm, SceneDumpObject Folder,
            string Point, string? FolderSlot, bool Requested, AlternateBranch? Alternate);
        private sealed record NestSetup(Guid Parent, string Self, string ParentVariable, string Pool, string Selected,
            string RecipientFsm, string RecipientField, string SpawnEvent, string? Lookup, string ChildSlot, string? ChildLookup);
        private sealed record Nest(SceneDumpObject Node, NestSetup Setup, SceneDumpObject? Pool, bool Unbound);

        private readonly IReadOnlyList<SceneDumpObject> roots;
        private readonly SceneDumpObject[] nodes;
        private readonly Dictionary<Guid, SceneDumpObject> byUid;
        private readonly ILookup<int, SceneDumpObject> byCapture;
        private readonly Dictionary<SceneDumpComponent, PlacementFsm> facts;
        private readonly PlacementIdentityEvidence identities;
        private readonly HashSet<Guid> structural = [];
        private readonly Dictionary<Guid, HashSet<string?>> proven = [];

        public PlacementResolver(IReadOnlyList<SceneDumpObject> roots, Dictionary<SceneDumpComponent, PlacementFsm> facts,
            PlacementIdentityEvidence identities)
        {
            this.roots = roots;
            this.facts = facts;
            this.identities = identities;
            nodes = SceneTransport.Flatten(roots).ToArray();
            byUid = nodes.ToDictionary(n => n.Id);
            byCapture = nodes.Where(n => n.CaptureInstanceId is int and not 0).ToLookup(n => n.CaptureInstanceId!.Value);
            foreach (var node in nodes)
                if (identities.Objects.GetValueOrDefault(node.Id) is { Structural: true } &&
                    node.CaptureInstanceId is int id && identities.CaptureClaims.GetValueOrDefault(id) == 1 &&
                    (node.ParentId is not Guid parent || structural.Contains(parent)))
                    structural.Add(node.Id);
        }

        public IReadOnlyList<SceneSpawnerCandidate> Resolve(PriorCaptureHierarchy? prior)
        {
            ResolveActorChoices();
            ResolveNests();
            ResolveTemplates();
            List<SceneSpawnerCandidate> result = [];
            List<(int Order, SceneSpawnerCandidate Point)>? correlated = prior is null ? null : [];
            Emit(roots);
            return correlated is { Count: > 0 }
                ? correlated.OrderBy(match => match.Order).Select(match => match.Point).Concat(result).ToArray()
                : result;

            void Emit(IReadOnlyList<SceneDumpObject> siblings)
            {
                foreach (var node in siblings)
                {
                    if (proven.TryGetValue(node.Id, out var names) && IsPoint(node) && node.WorldPosition is { X: double x, Y: double y })
                    {
                        var point = new SceneSpawnerCandidate(Guid.NewGuid(), node.Id, node.Name, node.HierarchyPath,
                            node.EnemyIdentityPath, x, y, names.Count == 1 ? names.Single() : null);
                        if (prior?.Find(node) is { } match)
                            correlated!.Add((match.Order, point with { Identity = match.Path }));
                        else
                            result.Add(point);
                    }
                    if (node.Children.Count != 0) Emit(node.Children);
                }
            }
        }

        private SceneDumpObject? Ref(SceneWorldReference? value)
        {
            if (value is not { Valid: true, IsNull: false, InstanceId: int id and not 0 } ||
                identities.CaptureClaims.GetValueOrDefault(id) != 1) return null;
            var found = byCapture[id].Take(2).ToArray();
            return found.Length == 1 && structural.Contains(found[0].Id) &&
                (value.Name is null || found[0].Name == value.Name) ? found[0] : null;
        }

        private bool IsPoint(SceneDumpObject node) => structural.Contains(node.Id) &&
            identities.Objects.GetValueOrDefault(node.Id) is { Point: true };

        private IEnumerable<PlacementFsm> Fs(SceneDumpObject node)
        {
            if (!structural.Contains(node.Id)) yield break;
            var claims = node.Components.Select(component => identities.Fsms.GetValueOrDefault(component))
                .OfType<PlacementFsmClaims>().ToArray();
            if (claims.Any(claim => claim.Unknown)) yield break;
            var names = claims.SelectMany(claim => claim.Names).ToLookup(name => name, StringComparer.Ordinal);
            foreach (var component in node.Components)
                if (facts.GetValueOrDefault(component) is { } fsm && names[fsm.Name].Count() == 1)
                    yield return fsm;
        }
        private SceneDumpObject? Bound(PlacementFsm fsm, FsmOwner? input)
        {
            if (input is not { UseOwner: false, Object: { } operand }) return null;
            if (!operand.Variable) return Ref(operand.Value);
            return Ref(fsm.Declared(ObjectVariable(operand))?.Value) is { } resolved &&
                (operand.Value.IsNull || Ref(operand.Value) == resolved) ? resolved : null;
        }

        private bool SameObservedBinding(FsmValue<SceneWorldReference> read, FsmValue<SceneWorldReference> declaration) =>
            read.Value.IsNull || Ref(read.Value) is { } point && Ref(declaration.Value) == point;

        private void Add(SceneDumpObject point, string? journal)
        {
            if (!proven.TryGetValue(point.Id, out var journals)) proven.Add(point.Id, journals = new(StringComparer.Ordinal));
            journals.Add(journal);
        }

        private void ResolveActorChoices()
        {
            List<NodePath> paths = [];
            foreach (var actor in nodes.Where(n => n.IsEnemyActorCandidate))
            foreach (var fsm in Fs(actor))
            foreach (var state in fsm.Reachable())
            {
                if (state.At(0) is { Kind: "GetRandomChild", Output: { } point } pick &&
                    Bound(fsm, pick.Owner) is { } folder && IsMarkerFolder(actor, folder) &&
                    OwnerVariable(pick.Owner) is { } folderSlot && folderSlot != point && fsm.Declared(point) is not null &&
                    state.At(1) is { Kind: "SetParent" } detach && Unparents(detach, point) &&
                    PositionPath(fsm, state, 2, point) is { } direct)
                    paths.Add(new(actor, fsm, folder, point, folderSlot, false, direct.Alternate));
                else if (RequesterPath(actor, fsm, state) is { } request)
                    paths.Add(request);
            }

            var assigned = paths
                .Select(path => (Path: path, Point: AssignedPoint(path)))
                .Where(pair => pair.Point is { ParentId: null } && pair.Point != pair.Path.Folder &&
                    pair.Point != pair.Path.Actor && !pair.Point.IsEnemyActorCandidate)
                .ToLookup(pair => pair.Point!.Id);
            foreach (var group in paths.GroupBy(path => path.Folder))
            {
                // Any detached marker must be vouched for by a requester/selector
                // in this same pool, not by the controller's last mutable snapshot.
                var current = group.Key.Children.ToHashSet();
                current.UnionWith(group.Select(AssignedPoint)
                    .OfType<SceneDumpObject>().Where(point => assigned[point.Id].Any() &&
                        assigned[point.Id].All(claim => claim.Path.Folder == group.Key)));
                // Corroboration travels only between equivalent proven branches:
                // same owner/scope and transfer kind, typed input/output, random
                // branch event, and destination vector actually used by the actor.
                var lookupNames = new Dictionary<NodePath, string>();
                foreach (var branch in group.Where(p => p.Alternate is not null)
                    .GroupBy(p => (p.Fsm.Name, p.Requested, p.FolderSlot, p.Point, p.Alternate)))
                {
                    var alternateBranch = branch.Key.Alternate!;
                    var names = branch.Select(path =>
                    {
                        if (!StableAlternateSlot(path, alternateBranch)) return null;
                        var selected = AssignedPoint(path);
                        var alternate = Ref(path.Fsm.Declared(alternateBranch.Output)?.Value);
                        return selected is not null && current.Contains(selected) && alternate?.ParentId == selected.Id
                            ? alternate.Name : null;
                    }).OfType<string>().Distinct(StringComparer.Ordinal).Take(2).ToArray();
                    var lookup = alternateBranch.Lookup ?? (names.Length == 1 ? names[0] : null);
                    if (lookup is null || names.Any(name => name != lookup)) continue;
                    foreach (var path in branch)
                        if (alternateBranch.Lookup is not null || StableAlternateSlot(path, alternateBranch))
                            lookupNames[path] = lookup;
                }

                foreach (var path in group)
                {
                    var destinations = current.Where(IsPoint).ToHashSet();
                    if (lookupNames.TryGetValue(path, out var lookup))
                        destinations.UnionWith(current.Select(point => UniqueChild(point, lookup))
                            .OfType<SceneDumpObject>().Where(IsPoint));
                    // A single primary and a proven alternate are a real choice
                    // for this actor. Two separate fixed singleton paths are not.
                    if (destinations.Count < 2) continue;
                    foreach (var point in destinations) Add(point, path.Actor.JournalName);
                }
            }
        }

        private SceneDumpObject? AssignedPoint(NodePath path)
        {
            var point = Ref(path.Fsm.Declared(path.Point)?.Value);
            if (point is not { ParentId: null }) return point; // Attached membership is structural.
            foreach (var action in path.Fsm.Reachable().SelectMany(state => state.Actions))
            {
                if (action.Output != path.Point) continue;
                if (action.Kind == "GetRandomChild" && Bound(path.Fsm, action.Owner) == path.Folder) continue;
                if (action.Kind == "SetGameObject" &&
                    (LiteralNull(action.Input) || ObjectVariable(action.Input) is { } input &&
                     path.Fsm.Declared(input) is { Value.IsNull: true } && action.Input is { Value.IsNull: true })) continue;
                // A populated override or another selector means the current
                // detached snapshot cannot demonstrate membership in this pool.
                return null;
            }
            return point;
        }

        private static bool StableAlternateSlot(NodePath path, AlternateBranch branch)
        {
            bool writerFound = false;
            foreach (var state in path.Fsm.Reachable())
            {
                if (state.Actions.Length == 0) return false;
                foreach (var action in state.Actions)
                {
                    if (action.Kind == "FindNamedChild" && action.Output == branch.Output)
                    {
                        // A snapshot may come from the initial or the repeat
                        // placement path. Both must perform the same lookup
                        // on the selected marker, not merely use the same slot.
                        var roll = state.At(action.Order - 1);
                        var main = state.At(action.Order - 2);
                        if (main is { Kind: "SetGameObject", Output: { } transient } &&
                            IsSeparateDeclaredCopy(path, branch, transient) &&
                            ObjectVariable(main.Input) == path.Point)
                            main = state.At(action.Order - 3);
                        if (OwnerVariable(action.Owner) != path.Point || action.Lookup != branch.Lookup ||
                            roll is not { Kind: "SendRandomEvent" } || roll.Event != branch.Event ||
                            main is not { Kind: "GetPosition2D", Local: false } || main.Vector != branch.Vector ||
                            OwnerVariable(main.Owner) != path.Point ||
                            state.At(action.Order + 1) is not { Kind: "GetPosition2D", Local: false } read ||
                            read.Vector != branch.Vector || OwnerVariable(read.Owner) != branch.Output) return false;
                        writerFound = true;
                    }
                    else if (action.Output == branch.Output || action.UnreadableObjectWrite ||
                        action.ObjectMentions.Contains(branch.Output) &&
                        !(action.Kind == "GetPosition2D" && OwnerVariable(action.Owner) == branch.Output ||
                          action.Kind == "SetGameObject" && action.Output is { } copy &&
                          IsSeparateDeclaredCopy(path, branch, copy) && ObjectVariable(action.Input) == branch.Output))
                        return false;
                }
            }
            return writerFound;
        }

        private static bool IsSeparateDeclaredCopy(NodePath path, AlternateBranch branch, string output) =>
            output != branch.Output && output != path.Point && output != path.FolderSlot && path.Fsm.Declared(output) is not null;

        private NodePath? RequesterPath(SceneDumpObject actor, PlacementFsm fsm, PlacementState state)
        {
            // Return old assignment, clear it, then send a synchronous request to
            // exactly the same resolved folder. Join its explicit reply transition.
            var request = state.Actions.FirstOrDefault(a => a.Kind == "SendEventByName" && a.Event is not null);
            if (request is null || request.Order < 2 || !state.EndsAt(request.Order + 1) ||
                // All enabled actions before return must be proven documentary.
                // A write to either consumed slot or an early event can change
                // the return target, the allocator, or whether this path runs.
                Enumerable.Range(0, request.Order - 2).Any(i => state.At(i)?.Kind != "Comment") ||
                OwnerVariable(request.Owner) is not { } folderVar ||
                Bound(fsm, request.Owner) is not { } folder || !IsMarkerFolder(actor, folder) ||
                state.At(request.Order - 2) is not { Kind: "SetParent", Input: { } returnFolder, Owner.Object: { } previous } giveBack ||
                ObjectVariable(returnFolder) != folderVar || OwnerVariable(giveBack.Owner) is not { } point || point == folderVar ||
                fsm.Declared(folderVar) is not { } folderDeclaration || !SameObservedBinding(returnFolder, folderDeclaration) ||
                fsm.Declared(point) is not { } pointDeclaration || !SameObservedBinding(previous, pointDeclaration) ||
                state.At(request.Order - 1) is not { Kind: "SetGameObject" } clear || clear.Output != point ||
                !LiteralNull(clear.Input)) return null;
            var receivers = Fs(folder).SelectMany(candidate => candidate.Reachable().Select(s => s.Next(candidate, request.Event))
                .Append(candidate.State(candidate.Global.GetValueOrDefault(request.Event!))).OfType<PlacementState>().Distinct()
                .Select(receiverState => (Allocator: candidate, Assignment: receiverState)))
                .Take(2).ToArray();
            if (receivers.Length != 1) return null;
            var (allocator, assignment) = receivers[0];
            if (assignment.At(0) is not { Kind: "GetEventSender", Output: { } requester } ||
                assignment.At(1) is not { Kind: "GetRandomChild", Owner.UseOwner: true, Output: { } selected } || requester == selected ||
                !allocator.HasObjectSlots(requester, selected) ||
                assignment.At(2) is not { Kind: "SetFsmGameObject" } assign || OwnerVariable(assign.Owner) != requester ||
                assign.Fsm != fsm.Name || assign.Variable != point || ObjectVariable(assign.Input) != selected ||
                Fs(actor).Count(candidate => candidate.Name == assign.Fsm) != 1 ||
                assignment.At(3) is not { Kind: "SetParent" } detach || !Unparents(detach, selected) ||
                assignment.At(4) is not { Kind: "SendEventByName", Event: { } reply } response || OwnerVariable(response.Owner) != requester ||
                !assignment.EndsAt(5) || fsm.Global.ContainsKey(reply) || state.Next(fsm, reply) is not { } next ||
                PositionPath(fsm, next, 0, point) is not { } use) return null;
            return new(actor, fsm, folder, point, folderVar, true, use.Alternate);
        }

        private static bool IsMarkerFolder(SceneDumpObject actor, SceneDumpObject folder) =>
            folder != actor && !folder.IsEnemyActorCandidate &&
            folder.Children.All(child => !child.IsEnemyActorCandidate && child != actor);

        private static bool Unparents(PlacementAction action, string selected) =>
            OwnerVariable(action.Owner) == selected && LiteralNull(action.Input);

        private sealed record PointUse(AlternateBranch? Alternate);

        private static PointUse? PositionPath(PlacementFsm fsm, PlacementState state, int first, string point)
        {
            if (state.At(first) is not { Kind: "GetPosition2D", Local: false, Vector: { } output, X: null, Y: null } main ||
                OwnerVariable(main.Owner) != point) return null;
            var branch = state.Actions.FirstOrDefault(a => a.Order > first && a.Kind == "SendRandomEvent");
            var finish = branch?.Event ?? "FINISHED";
            if (fsm.Global.ContainsKey(finish) ||
                state.Next(fsm, finish)?.At(0) is not { Kind: "SetPosition2D", Owner.UseOwner: true, Local: false } write ||
                write.Vector != output) return null;
            if (branch is null)
                return state.EndsAt(first + 1) ? new(Alternate: null) : null;
            if (branch.Event is null || branch.Order != first + 1) return null;
            if (!state.EndsAt(branch.Order + 3) ||
                state.At(branch.Order + 1) is not { Kind: "FindNamedChild", Output: { } child } find ||
                OwnerVariable(find.Owner) != point || fsm.Declared(child) is null ||
                state.At(branch.Order + 2) is not { Kind: "GetPosition2D", Local: false, X: null, Y: null } alt ||
                OwnerVariable(alt.Owner) != child || alt.Vector != output)
                return new(Alternate: null); // The immediate FINISHED branch is still proven.
            return new(Alternate: new(child, output, branch.Event, find.Lookup));
        }

        private static SceneDumpObject? UniqueChild(SceneDumpObject parent, string name)
        {
            var matches = parent.Children.Where(child => child.Name == name).Take(2).ToArray();
            return matches.Length == 1 ? matches[0] : null;
        }

        private void ResolveNests()
        {
            var nests = nodes.SelectMany(node => Fs(node).SelectMany(fsm => ReadNest(node, fsm))).ToArray();
            var relationships = new Dictionary<SceneDumpObject, HashSet<SceneDumpObject>>();
            foreach (var peers in nests.GroupBy(nest => nest.Setup))
            {
                var resolutions = peers.Select(n => n.Pool).OfType<SceneDumpObject>().Distinct().Take(2).ToArray();
                var agreed = resolutions.Length == 1 && peers.All(n => n.Unbound || n.Pool == resolutions[0]);
                foreach (var nest in peers)
                {
                    var pool = nest.Pool ?? (nest.Unbound && agreed ? resolutions[0] : null);
                    if (pool is null || pool == nest.Node || pool.IsEnemyActorCandidate || !IsPoint(nest.Node)) continue;
                    foreach (var actor in pool.Children.Where(actor => actor.IsEnemyActorCandidate && WormPlacement(actor, nest.Setup)))
                    {
                        if (!relationships.TryGetValue(actor, out var locations)) relationships.Add(actor, locations = []);
                        locations.Add(nest.Node);
                    }
                }
            }
            foreach (var (actor, locations) in relationships)
                if (locations.Count >= 2)
                    foreach (var point in locations) Add(point, actor.JournalName);
        }

        private IEnumerable<Nest> ReadNest(SceneDumpObject node, PlacementFsm fsm)
        {
            if (node.ParentId is not { } parentId || byUid.GetValueOrDefault(parentId) is not { } parent ||
                fsm.State(fsm.Start) is not { } init || init.At(0) is not { Kind: "GetOwner", Output: { } self } ||
                init.At(1) is not { Kind: "GetParent", Owner.UseOwner: true, Output: { } parentVar } ||
                init.At(2) is not { Kind: "FindNamedChild", Output: { } poolVar } lookup ||
                init.At(3) is not { Kind: "FindNamedChild", Owner.UseOwner: true, Output: { } otherChild } ownLookup ||
                otherChild == self || otherChild == parentVar || otherChild == poolVar ||
                fsm.Declared(otherChild) is null ||
                OwnerVariable(lookup.Owner) != parentVar || fsm.Declared(self) is not { } selfDecl ||
                fsm.Declared(parentVar) is not { } parentDecl || fsm.Declared(poolVar) is not { } poolDecl ||
                !selfDecl.Value.IsNull && Ref(selfDecl.Value) != node ||
                !parentDecl.Value.IsNull && Ref(parentDecl.Value) != parent) yield break;
            foreach (var state in fsm.Reachable())
            {
                if (state.At(0) is not { Kind: "GetRandomChild", Output: { } selected } pick ||
                    fsm.Declared(selected) is null ||
                    new[] { self, parentVar, poolVar, selected, otherChild }.Distinct(StringComparer.Ordinal).Count() != 5 ||
                    OwnerVariable(pick.Owner) != poolVar ||
                    state.At(1) is not { Kind: "SetFsmGameObject", Fsm: { } targetFsm, Variable: { } targetVar } give ||
                    OwnerVariable(give.Owner) != selected || ObjectVariable(give.Input) != self ||
                    state.At(2) is not { Kind: "SendEventByName", Event: "SPAWN" } send || OwnerVariable(send.Owner) != selected)
                    continue;
                var setup = new NestSetup(parent.Id, self, parentVar, poolVar, selected, targetFsm, targetVar,
                    send.Event!, lookup.Lookup, otherChild, ownLookup.Lookup);
                if (!NestBindingContinues(fsm, init, state, setup)) continue;
                var resolved = lookup.Lookup is { } name ? UniqueChild(parent, name) : Bound(fsm, pick.Owner);
                if (resolved is not null && (resolved.ParentId != parent.Id ||
                    !poolDecl.Value.IsNull && Ref(poolDecl.Value) != resolved ||
                    pick.Owner?.Object is { Value.IsNull: false } read && Ref(read.Value) != resolved)) resolved = null;
                var unbound = lookup.Lookup is null && poolDecl.Value.IsNull && pick.Owner?.Object?.Value.IsNull == true;
                yield return new(node, setup, resolved, unbound);
            }
        }

        private static bool NestBindingContinues(PlacementFsm fsm, PlacementState setupState, PlacementState spawn, NestSetup binding)
        {
            // Check the explicit setup-to-consumer slice, including loops that
            // can return to selection. There is no state execution or simulated
            // variable environment. Only the witnessed local, non-binding actions
            // between the producer and consumer may preserve the relationship.
            if (fsm.Global.Count != 0) return false;
            var reachable = fsm.Reachable().ToArray();
            if (reachable.Any(s => s.Transitions.Values.Any(next => fsm.State(next) is null))) return false;
            var predecessors = reachable.SelectMany(state => state.Transitions.Values.Select(next => (next, state)))
                .ToLookup(edge => edge.next, edge => edge.state, StringComparer.Ordinal);
            var relevant = new HashSet<string>(StringComparer.Ordinal);
            var pending = new Stack<PlacementState>();
            pending.Push(spawn);
            while (pending.TryPop(out var state))
            {
                if (!relevant.Add(state.Name)) continue;
                foreach (var predecessor in predecessors[state.Name]) pending.Push(predecessor);
            }
            if (!relevant.Contains(setupState.Name)) return false;
            var bindingSlots = new HashSet<string>([binding.Self, binding.ParentVariable, binding.Pool, binding.Selected], StringComparer.Ordinal);
            foreach (var state in reachable.Where(s => relevant.Contains(s.Name)))
            {
                if (state.Actions.Length == 0) return false; // no readable enabled-action layout
                var skip = state == setupState ? 4 : state == spawn ? 3 : 0;
                foreach (var a in state.Actions.Where(a => a.Order >= skip))
                {
                    bool LocalEvent(string? value) => value == "" || value is not null && state.Transitions.ContainsKey(value);
                    bool known = a.Kind switch
                    {
                        "End" or "Comment" => true,
                        "Wait" or "WaitRandom" or "NextFrameEvent" => LocalEvent(a.Event),
                        "CheckAlertRangeByName" => a.Lookup is { Length: > 0 } && a.Lookup != binding.Pool &&
                            LocalEvent(a.Event) && LocalEvent(a.OtherEvent),
                        "CheckHeroPerformanceRegion" => a.Owner?.UseOwner == true && LocalEvent(a.Event) &&
                            LocalEvent(a.OtherEvent) && LocalEvent(a.OuterEvent),
                        "AddEventRegister" => a.Owner?.UseOwner == true && a.Event is { Length: > 0 },
                        "FindNamedChild" => a.Owner?.UseOwner == true && a.Output is { } output &&
                            !bindingSlots.Contains(output) && fsm.Declared(output) is not null,
                        "ActivateGameObject" => OwnerVariable(a.Owner) is { } child && !bindingSlots.Contains(child) &&
                            fsm.Declared(child) is not null &&
                            state.At(a.Order - 1) is { Kind: "FindNamedChild", Owner.UseOwner: true } find && find.Output == child,
                        "SetFsmBool" when state == spawn => OwnerVariable(a.Owner) == binding.Selected &&
                            a.Fsm == binding.RecipientFsm && a.Variable is { } flag && flag != binding.RecipientField,
                        _ => false
                    };
                    if (!known) return false;
                }
            }
            return true;
        }

        private bool WormPlacement(SceneDumpObject actor, NestSetup setup)
        {
            var fsms = Fs(actor).Where(fsm => fsm.Name == setup.RecipientFsm).Take(2).ToArray();
            if (fsms.Length != 1 || fsms[0].Declared(setup.RecipientField) is null) return false;
            var fsm = fsms[0];
            foreach (var state in fsm.Reachable())
            {
                var use = state.Next(fsm, setup.SpawnEvent);
                if (use?.At(0) is not { Kind: "SetParent", Owner.UseOwner: true } attach ||
                    ObjectVariable(attach.Input) != setup.RecipientField) continue;
                // Coordinates are local to the assigned nest, and their X range
                // and Y input come from that same nest. Persist the discrete nest
                // anchor, not a manufactured exact emergence point.
                foreach (var write in use.Actions.Where(a => a is { Kind: "SetPosition", Owner.UseOwner: true, Local: true, X: not null, Y: not null }))
                {
                    if (Enumerable.Range(1, write.Order - 1).Any(order => use.At(order)?.Kind is not
                        ("GetFsmFloat" or "GetPosition2D" or "FloatAdd" or "RandomFloat"))) continue;
                    if (use.At(write.Order - 1) is { Kind: "RandomFloat", X: { } min, Y: { } max } range &&
                        range.Output == write.X && FedByNest(min, range.Order) && FedByNest(max, range.Order) && FedByNest(write.Y!, write.Order))
                        return true;
                }
                bool FedByNest(string slot, int before) => use.Actions.LastOrDefault(read => read.Order < before &&
                    (read.Output == slot || read.Kind == "GetPosition2D" && (read.X == slot || read.Y == slot))) is
                    { Kind: "GetFsmFloat", Fsm: not null, Variable: not null } read && OwnerVariable(read.Owner) == setup.RecipientField;
            }
            return false;
        }

        private void ResolveTemplates()
        {
            foreach (var owner in nodes)
            foreach (var fsm in Fs(owner))
            foreach (var state in fsm.Reachable())
            {
                // The paired Mist captures corroborate this external Wraith prefab
                // and Control.Current Node contract. No arbitrary CreateObject
                // name, literal scene identity, or capture ID is a template rule.
                if (state.At(0) is not { Kind: "GetRandomChildSceneSeed", Output: { } selected } choose ||
                    Bound(fsm, choose.Owner) is not { } folder || !IsMarkerFolder(owner, folder) ||
                    state.At(1) is not { Kind: "CreateObject", Output: { } created,
                        Input: { Variable: false, Value: { Name: "Wraith", Valid: true, IsNull: false, InstanceId: int prefab } } } create ||
                    identities.CaptureClaims.ContainsKey(prefab) || create.Variable != selected || created == selected ||
                    state.At(2) is not { Kind: "SetParent" } parentActor || OwnerVariable(parentActor.Owner) != created ||
                    state.At(3) is not { Kind: "DestroyObject" } cleanup ||
                    // The marker is consumed after Create; the slot is not reassigned.
                    ObjectVariable(cleanup.Input) != selected ||
                    state.At(4) is not { Kind: "SetParent" } parentMarker || OwnerVariable(parentMarker.Owner) != selected ||
                    ObjectVariable(parentActor.Input) is not { } actorParent || ObjectVariable(parentMarker.Input) is not { } markerParent ||
                    !fsm.HasObjectSlots(selected, created, actorParent, markerParent) ||
                    state.At(5) is not { Kind: "SetFsmGameObject", Fsm: "Control", Variable: "Current Node" } assign ||
                    OwnerVariable(assign.Owner) != created || ObjectVariable(assign.Input) != selected) continue;
                var destinations = folder.Children.Where(IsPoint).ToArray();
                if (destinations.Length >= 2)
                    foreach (var point in destinations) Add(point, "Wraith");
            }
        }
    }
}
