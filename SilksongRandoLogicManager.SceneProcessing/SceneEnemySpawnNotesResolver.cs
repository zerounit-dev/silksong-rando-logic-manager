namespace Silksong_Rando_Logic_Manager.Services;

// EPN3 finite documentation/presence evidence. Never used as SW1 world proof.
public static class SceneEnemySpawnNotesResolver
{
    public static void Apply(SceneDumpReview review)
    {
        var nodes = Flatten(review.RootObjects).ToArray();
        var identities = nodes.Where(node => node.CaptureInstanceId is not null)
            .GroupBy(node => node.CaptureInstanceId!.Value).ToDictionary(group => group.Key, group => group.ToArray());
        var byId = nodes.ToDictionary(node => node.Id);
        var inbound = new Dictionary<Guid, List<(bool Direct, SceneBooleanTest Fact)>>();
        var presence = new HashSet<Guid>();
        var uncertain = new HashSet<Guid>();
        var nativeActivation = new Dictionary<Guid, List<SceneBooleanTest>>();
        var inverseRestriction = new HashSet<Guid>();
        var breakSources = new Dictionary<Guid, List<string>>();
        // Inbound lists retain source preorder/component order for equal target depth.
        foreach (var owner in nodes)
        {
            if (!owner.HasReliableWorldComponents || owner.Components.Any(component => !component.HasReliableConditionCoverage)) uncertain.Add(owner.Id);
            foreach (var component in owner.Components)
            {
                if (component.EnemyConditionEvidence is not { } condition || component.WorldEvidence is not { } evidence) continue;
                if (!owner.HasReliableWorldComponents) continue;
                if (!condition.HasReliableTargets) { uncertain.Add(owner.Id); continue; }
                if (component.Type == "TestGameObjectActivator")
                {
                    var active = Target(evidence.Activate, identities);
                    var inactive = Target(evidence.Deactivate, identities);
                    var referencesValid = evidence.Activate is { Valid: true } && evidence.Deactivate is { Valid: true } &&
                        (evidence.Activate.IsNull || active is not null) && (evidence.Deactivate.IsNull || inactive is not null) &&
                        (active is not null || inactive is not null) &&
                        (active is null || inactive is null || active.Id != inactive.Id);
                    if (!referencesValid) uncertain.Add(owner.Id);
                    if (active is not null) Record(owner, active, condition, referencesValid ? condition.Facts : [], !referencesValid);
                    if (referencesValid && active is not null && !condition.Incomplete)
                        RecordNativeActivation(owner, active, condition.Facts);
                    if (inactive is not null)
                    {
                        // Only the existing complete pure single-Bool schema permits inversion.
                        IReadOnlyList<SceneBooleanTest> inverse = referencesValid && evidence is { NotesValid: true, Test: { } test }
                            ? [new(test.Field, !test.Value)] : [];
                        Record(owner, inactive, condition, inverse, !referencesValid);
                        // A verified paired restriction is not evidence of an active reverse write.
                        if (inverse.Count > 0 && active?.ParentId == owner.Id && inactive.ParentId == owner.Id)
                            inverseRestriction.Add(inactive.Id);
                    }
                }
                else
                {
                    var target = evidence.GateTarget is { Valid: true, IsNull: true } ? owner : Target(evidence.GateTarget, identities);
                    if (target is null) uncertain.Add(owner.Id);
                    else
                    {
                        Record(owner, target, condition, condition.Facts, false);
                        if (!condition.Incomplete && component.Type is ("ActivateIfPlayerdataFalse" or "ActivateIfPlayerdataTrue"))
                            RecordNativeActivation(owner, target, condition.Facts);
                    }
                }
            }
            if (!owner.HasReliableWorldComponents ||
                !owner.Components.Any(component => component.FsmBreakActivations.Count > 0) || !CanRun(owner)) continue;
            var ownerChain = Chain(owner).Select(node => node.Id).ToHashSet();
            foreach (var proof in owner.Components.SelectMany(component => component.FsmBreakActivations))
            {
                if (Target(proof.Target, identities) is not { HasReliableActivity: true, ActiveSelf: false } target ||
                    ownerChain.Contains(target.Id)) continue;
                var relevant = Chain(target).Select(node => node.Id).Concat(ownerChain).ToHashSet();
                // A disabled ancestor cuts off the target even if its own activation action runs.
                // This recognizer does not prove re-enables of relevant ancestors.
                if (proof.DisabledAlongPath.Concat(proof.MovedAlongPath).Any(reference =>
                        Target(reference, identities) is not { } affected || relevant.Contains(affected.Id) ||
                        !Chain(affected).Any(node => node.Id == owner.Id) || !KnownWallSideEffect(affected)) ||
                    proof.EnabledBeforeTarget.Any(reference => Target(reference, identities) is not { } enabled ||
                        relevant.Contains(enabled.Id) || !Chain(enabled).Any(node => node.Id == owner.Id) || !PassiveVisual(enabled)))
                    continue;
                if (!breakSources.TryGetValue(target.Id, out var sources)) breakSources[target.Id] = sources = [];
                if (!sources.Contains(owner.Name, StringComparer.Ordinal)) sources.Add(owner.Name);
            }
        }
        foreach (var root in review.RootObjects)
            Resolve(root, [], [], false, false, false, false, true, null, false, false, false, true, [], [], false);

        IEnumerable<SceneDumpObject> Chain(SceneDumpObject node)
        {
            for (var current = node;; current = byId[current.ParentId!.Value])
            {
                yield return current;
                if (current.ParentId is null) yield break;
            }
        }

        bool CanRun(SceneDumpObject owner) => Chain(owner).All(node =>
            node is { HasReliableActivity: true, ActiveSelf: true, ActiveInHierarchy: true } &&
            !node.Components.Any(component => component.IsCapturedDead));

        // Starting a known visual child may run its animation/self-cleanup, not another
        // scene controller. Unfamiliar components or unreliable subtrees are insufficient.
        static bool PassiveVisual(SceneDumpObject node) => node.HasReliableWorldComponents &&
            node.Components.All(c => c.HasReliableConditionCoverage && c.Type is ("UnityEngine.Transform" or
                "UnityEngine.MeshFilter" or "UnityEngine.MeshRenderer" or "tk2dSprite" or "tk2dSpriteAnimator" or
                "DeactivateAfter2dtkAnimation")) && node.Children.All(PassiveVisual);

        // Supported collider/marker subtrees may be switched or moved without running
        // another PlayMaker controller. Unknown scripts are not inert evidence.
        static bool KnownWallSideEffect(SceneDumpObject node) => node.HasReliableWorldComponents &&
            node.Components.All(c => c.HasReliableConditionCoverage && c.Type is ("UnityEngine.Transform" or
                "UnityEngine.PolygonCollider2D" or "UnityEngine.SpriteRenderer" or "DamageHero" or "DamageEnemies" or
                "MaskerBase" or "NonThunker" or "IgnoreHeroCollision" or "EventRegister" or "ConstrainPosition" or
                "TeamCherry.NestedFadeGroup.NestedFadeGroupSpriteRenderer")) && node.Children.All(KnownWallSideEffect);

        void RecordNativeActivation(SceneDumpObject owner, SceneDumpObject target, IReadOnlyList<SceneBooleanTest> conditions)
        {
            // Native controllers explicitly support owned self targets (e.g. the quest gate).
            // External controllers do not establish their own ability to run on a dead branch.
            if (owner.Components.Any(component => component.IsCapturedDead) || owner.Id != target.Id && !CanRun(owner)) return;
            if (!nativeActivation.TryGetValue(target.Id, out var facts)) nativeActivation[target.Id] = facts = [];
            facts.AddRange(conditions.Where(test => test.Field == "blackThreadWorld"));
        }

        void Record(SceneDumpObject owner, SceneDumpObject target, SceneEnemyConditionEvidence evidence, IReadOnlyList<SceneBooleanTest> facts, bool badReference)
        {
            if (evidence.HasConditions) presence.Add(target.Id);
            if (evidence.Incomplete || badReference) uncertain.Add(target.Id);
            if (!inbound.TryGetValue(target.Id, out var conditions)) inbound[target.Id] = conditions = [];
            conditions.AddRange(facts.Where(test => test.Field != "blackThreadWorld").Select(test => (owner.Id == target.Id, test)));
        }

        void Resolve(SceneDumpObject node, IReadOnlyList<SceneBooleanTest> outer, IReadOnlyList<string> outerReads,
            bool conditionsAbove, bool uncertaintyAbove,
            bool persistenceAbove, bool incompletePersistenceAbove, bool isRoot,
            bool? parentHierarchy, bool disabledSelfAbove, bool disabledHierarchyAbove, bool contradictoryAbove,
            bool ancestorsAvailable, IReadOnlyList<SceneBooleanTest> disabledAncestorWorldActivation,
            IReadOnlyList<string> ancestorBreakActivationSources, bool ancestorInverseRestriction)
        {
            // Actor then nearest-to-outer governed ancestry; no sibling/descendant borrowing.
            node.SpawnConditions = inbound.TryGetValue(node.Id, out var own)
                ? own.OrderByDescending(item => item.Direct).Select(item => item.Fact).Concat(outer).Distinct().ToArray() : outer;
            node.HasGoverningConditions = conditionsAbove || presence.Contains(node.Id);
            node.HasIncompleteConditionEvidence = uncertaintyAbove || uncertain.Contains(node.Id);
            node.FsmBooleanNames = (node.HasReliableWorldComponents ? node.Components.SelectMany(component => component.FsmBooleanNames) : [])
                .Concat(outerReads).Distinct(StringComparer.Ordinal).ToArray();
            node.HasPersistenceContext = persistenceAbove || node.Components.Any(component => component.HasPersistenceContext);
            node.HasIncompletePersistenceEvidence = incompletePersistenceAbove ||
                node.Components.Any(component => component.HasIncompletePersistenceEvidence);
            var hasConditionsOrUncertainty = node.HasGoverningConditions || node.HasIncompleteConditionEvidence || node.FsmBooleanNames.Count > 0 ||
                node.HasPersistenceContext || node.HasIncompletePersistenceEvidence;
            // Preserve the approved whole-chain reliable-activity contradiction algebra.
            var self = node.HasReliableActivity ? node.ActiveSelf : null;
            var hierarchy = node.HasReliableActivity ? node.ActiveInHierarchy : null;
            var contradictory = contradictoryAbove ||
                hierarchy == true && (self == false || disabledSelfAbove || disabledHierarchyAbove) ||
                self == true && hierarchy == false && (isRoot || parentHierarchy == true);
            node.ObservedDisablement = contradictory || hierarchy != false ? SceneEnemyDisablement.None : (self, disabledSelfAbove) switch
            {
                (false, true) => SceneEnemyDisablement.SelfAndAncestor,
                (false, false) => SceneEnemyDisablement.Self,
                (true, true) => SceneEnemyDisablement.Ancestor,
                _ => SceneEnemyDisablement.None
            };
            node.BreakActivationSources = breakSources.TryGetValue(node.Id, out var sources) ? sources : [];
            node.HasDirectActivation = nativeActivation.TryGetValue(node.Id, out var activation) || node.BreakActivationSources.Count > 0;
            node.HasUnverifiedInverseActivation = !node.HasDirectActivation && inverseRestriction.Contains(node.Id);
            node.HasUnverifiedAncestorInverseActivation = ancestorInverseRestriction;
            node.DisabledAncestorWorldActivation = disabledAncestorWorldActivation;
            node.AncestorBreakActivationSources = ancestorBreakActivationSources;
            // Every disabled node on the actual chain needs its own enabling evidence.
            // An independently running source may enable a parent without targeting its already-enabled child.
            var available = ancestorsAvailable && (self == true || self == false && node.HasDirectActivation);
            node.PlacementAvailable = available;
            node.InactiveEnemyReason = !contradictory && hierarchy == false && !hasConditionsOrUncertainty && !available &&
                (self == false || disabledSelfAbove)
                ? self == false ? "Disabled; no activation found." : "Disabled ancestor; no activation found."
                : string.Empty;
            var inheritedActivation = self == false && activation is { Count: > 0 }
                ? activation.Concat(disabledAncestorWorldActivation).Distinct().ToArray() : disabledAncestorWorldActivation;
            var inheritedBreakSources = node.BreakActivationSources.Count > 0
                ? node.BreakActivationSources.Concat(ancestorBreakActivationSources).Distinct(StringComparer.Ordinal).ToArray()
                : ancestorBreakActivationSources;
            foreach (var child in node.Children)
                Resolve(child, node.SpawnConditions, node.FsmBooleanNames, node.HasGoverningConditions,
                    node.HasIncompleteConditionEvidence, node.HasPersistenceContext, node.HasIncompletePersistenceEvidence, false, hierarchy, disabledSelfAbove || self == false,
                    disabledHierarchyAbove || hierarchy == false, contradictory, available, inheritedActivation, inheritedBreakSources,
                    ancestorInverseRestriction || self == false && node.HasUnverifiedInverseActivation);
        }
    }

    public static string EnemyRequirements(SceneDumpObject node) => node.InactiveEnemyReason.Length > 0
        ? "Invalid" : ScenePlacementWorldResolver.EnemyRequirements(node);

    public static string EnemyNotes(SceneDumpObject node) => node.InactiveEnemyReason.Length > 0 ? node.InactiveEnemyReason
        : string.Join('\n', new[] { SpawnNotes(node), FsmNotes(node) }.Where(section => section.Length > 0));

    public static string SpawnNotes(SceneDumpObject node) => node.SpawnConditions.Count == 0 ? string.Empty
        : "Spawn conditions: " + string.Join(", ", node.SpawnConditions.Select(test => $"{test.Field}={(test.Value ? "true" : "false")}"));

    public static string FsmNotes(SceneDumpObject node)
    {
        var names = node.FsmBooleanNames.Where(name => name != "blackThreadWorld").ToArray();
        return names.Length == 0 ? string.Empty : "FSM Boolean flags: " + string.Join(", ", names);
    }

    private static SceneDumpObject? Target(SceneWorldReference? reference, Dictionary<int, SceneDumpObject[]> identities)
    {
        if (reference is not { Valid: true, IsNull: false, Type: "UnityEngine.GameObject", InstanceId: { } id } || id == 0 ||
            !identities.TryGetValue(id, out var matches) || matches.Length != 1) return null;
        var node = matches[0];
        return node.HasReliableWorldIdentity && (reference.Name is null || reference.Name == node.Name) ? node : null;
    }

    private static IEnumerable<SceneDumpObject> Flatten(IEnumerable<SceneDumpObject> nodes) =>
        nodes.SelectMany(node => new[] { node }.Concat(Flatten(node.Children)));
}

internal enum SceneEnemyDisablement { None, Self, Ancestor, SelfAndAncestor }
