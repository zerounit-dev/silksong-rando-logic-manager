namespace Silksong_Rando_Logic_Manager.Services;

public sealed partial class SceneDumpParser
{
    public void ResolveWorkbenchCandidates(SceneDumpReview review)
    {
        var components = checkComponents;
        var fsms = checkFsms;
        var componentsClaims = checkComponentClaims;
        var ownerClaims = checkOwnerClaims;
        var identities = placementIdentities;
        checkComponents = null;
        checkFsms = null;
        checkComponentClaims = null;
        checkOwnerClaims = null;
        // The placement resolver reads the original actor population and names.
        // Keep the shared identity facts alive locally for Check ownership joins.
        ResolveWorkbenchSpawners(review);
        if (components is null || fsms is null || componentsClaims is null || ownerClaims is null) return;
        new CheckReview(review, components, fsms, identities, componentsClaims, ownerClaims).Apply();
    }

    private sealed partial class CheckReview(SceneDumpReview review, Dictionary<SceneDumpComponent, CheckFields> facts,
        Dictionary<SceneDumpComponent, CheckFsm> fsmFacts, PlacementIdentityEvidence? identity,
        Dictionary<SceneDumpComponent, CheckComponentClaim> componentClaims, Dictionary<SceneDumpObject, CheckOwnerClaim> ownerClaims)
    {
        private sealed record Finding(string Reason, bool Independent);
        private readonly SceneDumpObject[] nodes = SceneTransport.Flatten(review.RootObjects).ToArray();
        private readonly Dictionary<SceneDumpObject, List<Finding>> findings = new(ReferenceEqualityComparer.Instance);
        private IReadOnlyDictionary<Guid, SceneDumpObject> byId = null!;
        private ILookup<int, SceneDumpObject> byCapture = null!;
        private ILookup<string, SceneDumpObject> byName = null!;
        private SceneDumpObject[] unknownOwnerNames = [];

        public void Apply()
        {
            byId = nodes.ToDictionary(n => n.Id);
            byCapture = ownerClaims.Keys.SelectMany(n => ownerClaims[n].Locators.OfType<int>().Where(id => id != 0).Select(id => (id, n)))
                .ToLookup(pair => pair.id, pair => pair.n);
            byName = ownerClaims.Keys.SelectMany(n => ownerClaims[n].Names.Where(ReadableIdentity).Distinct(StringComparer.Ordinal).Select(name => (name, n)))
                .ToLookup(pair => pair.name, pair => pair.n, StringComparer.Ordinal);
            unknownOwnerNames = ownerClaims.Keys.Where(n => ownerClaims[n].Names.Count == 0 || ownerClaims[n].Names.Any(name => !ReadableIdentity(name))).ToArray();

            HashSet<Guid> saltsporeActors = [];
            foreach (var node in nodes)
            {
                if (AdmitSaltspore(node)) saltsporeActors.Add(node.Id);
                ReadNative(node);
                ReadGrant(node);
                ReadBlockade(node);
            }
            var marked = ReadTrextantMarkers();
            ReadReleaseAndCopies(marked);
            ReadControls();
            ReadRestTravelAndLore();
            foreach (var node in marked)
                if (node.Classification == SceneDumpClassification.Other && !Has(node, "Remasker") &&
                    !findings[node].Any(finding => finding.Independent))
                    ReadMarkedClearance(node);

            foreach (var node in nodes)
            {
                node.CandidateReasons.Clear();
                if (saltsporeActors.Contains(node.Id))
                    node.CandidateReasons.Add(SaltsporeReason);
                else if (node.IsEnemyActorCandidate)
                    node.CandidateReasons.Add("Direct enemy actor structure (spawn placement unverified)");
                var evidence = findings.GetValueOrDefault(node);
                if (evidence is not null)
                    foreach (var reason in evidence.Select(f => f.Reason).Distinct(StringComparer.Ordinal))
                        node.CandidateReasons.Add(reason);
                var ap = node.Components.Any(c => c.IsArchipelagoLocationPickup);
                var veto = Has(node, "Remasker");
                node.HasWorkbenchEvidence = evidence is { Count: > 0 } || ap || node.HasSleepingFleaRescue && !veto;
                node.WorkbenchCheckEvidence = evidence?.Select(f => f.Reason).Distinct(StringComparer.Ordinal).ToArray() ?? [];
                if (node.Classification != SceneDumpClassification.Other) continue;
                if (ap)
                {
                    node.CandidateReasons.Add("Collects a verified Archipelago location pickup.");
                    node.Classification = SceneDumpClassification.Check;
                }
                else if (!veto &&
                    (node.HasSleepingFleaRescue || evidence?.Any(f => f.Independent) is true && HasPoint(node)))
                {
                    if (node.HasSleepingFleaRescue)
                        node.CandidateReasons.Add("Touching this actor triggers its Lost Flea rescue reward.");
                    node.Classification = SceneDumpClassification.Check;
                }
            }
        }

        private void Add(SceneDumpObject node, string reason, bool independent = true)
        {
            if (!findings.TryGetValue(node, out var list)) findings.Add(node, list = []);
            list.Add(new(reason, independent));
        }

        private SceneDumpObject? Parent(SceneDumpObject node) => node.ParentId is Guid id ? byId.GetValueOrDefault(id) : null;
        private IEnumerable<SceneDumpObject> Ancestors(SceneDumpObject node)
        {
            for (var parent = Parent(node); parent is not null; parent = Parent(parent)) yield return parent;
        }
        private static bool Has(SceneDumpObject node, string type) => node.Components.Any(c => c.Type == type);
        private IEnumerable<SceneDumpComponent?> ComponentClaims(SceneDumpObject node, string type)
        {
            var owner = ownerClaims[node];
            if (owner.UnreadableComponents) yield return null;
            foreach (var component in owner.Components)
                if (componentClaims[component].Claims(type))
                    yield return component;
        }
        private bool ProvesComponent(SceneDumpObject owner, SceneDumpComponent component, string kind) =>
            byId.ContainsKey(owner.Id) && ownerClaims[owner] is { EnvelopeValid: true, UniqueComponentArray: true } &&
            owner.Components.Any(actual => ReferenceEquals(actual, component)) &&
            componentClaims[component].Proves(kind);
        private SceneDumpComponent? OwnComponent(SceneDumpObject node, string type) =>
            SingleCheck(ComponentClaims(node, type)) is { } component && ProvesComponent(node, component, type)
                ? component : null;
        private CheckFields? Native(SceneDumpObject node, string type) => OwnComponent(node, type) is { } component
            ? facts.GetValueOrDefault(component) : null;
        private IEnumerable<CheckFsm> Fsms(SceneDumpObject node) =>
            node.Components.Select(c => fsmFacts.GetValueOrDefault(c)).OfType<CheckFsm>()
                .Where(fsm => ReferenceEquals(Fsm(node, fsm.Name), fsm));
        private CheckFsm? Fsm(SceneDumpObject node, string name)
        {
            var matches = ComponentClaims(node, "PlayMakerFSM")
                .Where(c => c is null || componentClaims[c].ClaimsFsmName(name));
            return SingleCheck(matches) is { } component && ProvesComponent(node, component, "PlayMakerFSM") &&
                fsmFacts.GetValueOrDefault(component) is { } found && found.Name == name ? found : null;
        }

        private bool HasPoint(SceneDumpObject node) =>
            identity?.Objects.GetValueOrDefault(node.Id) is { Point: true } &&
            node.WorldPosition is { X: double x, Y: double y } && double.IsFinite(x) && double.IsFinite(y);
        private SceneDumpObject? GameObject(SceneWorldReference? reference)
        {
            if (reference is not { Valid: true, Type: "UnityEngine.GameObject", InstanceId: int id and not 0, Name: { } name } ||
                !ReadableIdentity(name) ||
                byName[name].Concat(unknownOwnerNames).Any(n => ownerClaims[n].UnknownLocator && ownerClaims[n].Claims(name)))
                return null;
            var owner = SingleCheck(byCapture[id]);
            return owner is not null && byId.ContainsKey(owner.Id) && ownerClaims[owner].ProvesLocator(id, name) ? owner : null;
        }

        // Components have no entry ID in this format. Use this only as an
        // ownership join for an explicit typed operand, not as effect evidence.
        // A possible second owner makes the component relation unavailable.
        private SceneDumpObject? ComponentOwner(SceneWorldReference? reference, string type) =>
            ResolveComponent(reference, type)?.Owner;

        private (SceneDumpObject Owner, SceneDumpComponent Component)? ResolveComponent(SceneWorldReference? reference, string type, string? playerEvent = null)
        {
            if (identity is null || reference is not { Valid: true, InstanceId: int and not 0, Name: { Length: > 0 } name } ||
                reference.Type != type || !ReadableIdentity(name)) return null;
            // A component ID and a GameObject ID are different kinds of
            // locator. Never compare them. An unknown name/type may compete,
            // but cannot prove the selected owner or the control's effect.
            var candidates = byName[name].Concat(unknownOwnerNames).Distinct()
                .SelectMany(owner => ComponentClaims(owner, type).Where(c =>
                    playerEvent is null || c is null || !ProvesComponent(owner, c, type) ||
                    fsmFacts.GetValueOrDefault(c) is not { } fsm || fsm.Claims(playerEvent)).Select(c => (owner, c))).Take(2).ToArray();
            return candidates.Length == 1 && candidates[0] is var candidate &&
                candidate.c is { } component && ownerClaims[candidate.owner].Proves(name) &&
                ProvesComponent(candidate.owner, component, type) ? (candidate.owner, component) : null;
        }

        private SceneDumpObject? ActionTarget(SceneDumpObject source, CheckFsm fsm, FsmOwner? owner)
        {
            if (owner is { UseOwner: true }) return source;
            if (owner?.Object is not { } obj) return null;
            if (!obj.Variable) return GameObject(obj.Value);
            if (ObjectVariable(obj) is not { } slot) return null;
            var binding = fsm.Variables.PlacementObjects?.Find(slot);
            if (binding is null) return null;
            if (!binding.Value.IsNull)
                return GameObject(binding.Value) is { } target && (obj.Value.IsNull || GameObject(obj.Value) == target) ? target : null;
            // A supported start-state owner assignment also works on an
            // uninitialized wall. Snapshot null in a slot alone never binds it.
            return SingleCheck(fsm.State(fsm.Start)?.Actions.Where(action =>
                action.Kind is "GetOwner" or "SetGameObjectSelf" &&
                (ObjectVariable(action.Get<FsmValue<SceneWorldReference>>("storeGameObject")) ??
                 ObjectVariable(action.Get<FsmValue<SceneWorldReference>>("gameObject"))) == slot) ?? []) is not null
                && (obj.Value.IsNull || GameObject(obj.Value) == source) ? source : null;
        }

        // A documentary action's snapshot slot can differ from its value at
        // execution. These effect proofs only need owner-relative or literal operands.
        private SceneDumpObject? DirectActionTarget(SceneDumpObject source, FsmOwner? owner) =>
            owner is { UseOwner: true } ? source :
            owner?.Object is { Variable: false } target ? GameObject(target.Value) : null;

        private static bool PickupType(SceneWorldReference? item) => item?.Type is "CollectableItemBasic" or
            "ToolItemBasic" or "ToolItemToggleState" or "ToolItemLerpStates" or "CollectableRelic" or
            "PlayerDataCollectable" or "CollectableItemMemento" or "CollectableItemStates" or "CollectableItemStack" or "Quest";
        private static bool PayoutCoin(SceneWorldReference? coin) =>
            coin is { Type: "UnityEngine.GameObject", Name: "Geo Small" or "Geo Med" or "Geo Large" };
        private bool Terrain(SceneDumpObject node) => node.Layer == 8 &&
            HasCollider(node, "UnityEngine.BoxCollider2D", "UnityEngine.PolygonCollider2D", "UnityEngine.EdgeCollider2D", "UnityEngine.CompositeCollider2D");
        private bool HasCollider(SceneDumpObject node) =>
            HasCollider(node, "UnityEngine.BoxCollider2D", "UnityEngine.PolygonCollider2D", "UnityEngine.CircleCollider2D", "UnityEngine.CapsuleCollider2D");
        private bool HasCollider(SceneDumpObject node, params string[] kinds) =>
            kinds.Any(kind => OwnComponent(node, kind) is not null);
        private bool OwnedTerrain(SceneDumpObject node) => Terrain(node) || SceneTransport.Flatten(node.Children).Any(Terrain);
        private bool IsSaving(SceneDumpObject? node) => node is not null && Native(node, "PersistentBoolItem") is { } p &&
            p.Get("dontSave")?.Flag is false && p.Get("itemData") is { } item && item.Get("IsSemiPersistent")?.Flag is false &&
            item.String("ID") is { Length: > 0 } id && !string.IsNullOrWhiteSpace(id);
        private bool LocalDescendant(SceneDumpObject node, SceneDumpObject root) => node == root || Ancestors(node).Contains(root);

        private void ReadNative(SceneDumpObject node)
        {
            if (Native(node, "SilkGrubCocoon") is { } cocoon &&
                cocoon.Get("dropItem")?.Reference() is { Type: "CollectableItemStates", Name: "Silk Grub" } &&
                cocoon.Get("dropItemPrefab")?.Reference() is { Type: "CollectableItemPickup" })
                Add(node, "Breaks to release a Silkeater.");
            if (Native(node, "RosaryCacheString") is { } rosary && rosary.List("rosaryGroups").Any(g =>
                g.String("$type") == "RosaryCacheString+RosaryGroup" && PayoutCoin(g.Get("SpawnPrefab")?.Reference()) &&
                g.List("RepresentingObjects").Any(r => GameObject(r.Reference()) is { } bead && LocalDescendant(bead, node))))
                Add(node, "Breaks to release a string of rosaries.");
            if (Native(node, "BreakableHolder") is { } holder &&
                (holder.Get("payoutPerHit")?.Integer is > 0 || holder.Get("finalPayout")?.Integer is > 0))
            {
                var forward = holder.Get("forwardToBreakable");
                if (forward?.Null is true || ComponentOwner(forward?.Reference(), "Breakable") == node)
                    Add(node, "Pays out shell shards when hit or broken.");
                else
                    Add(node, "Shell-shard payout configured; no independent payout verified here.", false);
            }
            if (Native(node, "GeoRock")?.Get("geoRockData")?.String("$type") == "GeoRockData" &&
                Fsms(node).Any(rock => rock.ValidStates.Any(entry => rock.Next(entry, "TAKE DAMAGE") is { } hit &&
                    hit.Actions.Any(a => a.Kind == "FlingObjectsFromGlobalPool" &&
                        a.Get<FsmValue<SceneWorldReference>>("gameObject") is { Variable: false } obj && PayoutCoin(obj.Value)))))
                Add(node, "Hitting the rock releases rosaries.");
            if (Native(node, "ShopOwner") is not null)
                Add(node, "Merchant interaction.", false);
        }
    }
}
