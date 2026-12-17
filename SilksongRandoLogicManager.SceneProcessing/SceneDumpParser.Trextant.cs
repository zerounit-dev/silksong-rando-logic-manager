namespace Silksong_Rando_Logic_Manager.Services;

public sealed partial class SceneDumpParser
{
    private const string TrextantProxy = "TreasureTrackerItemProxy";

    private sealed partial class CheckReview
    {
        private const string PlayMakerAction = "HutongGames.PlayMaker.Actions.";
        private const string AddTracker = "AddTreasureTrackerItemProxy";
        private const string DisableTracker = "DisableTreasureTrackerItemProxy";

        private HashSet<SceneDumpObject> ReadTrextantMarkers()
        {
            var attached = new Dictionary<SceneDumpObject, List<CheckFields>>();
            var scripted = new HashSet<SceneDumpObject>();
            foreach (var node in nodes)
            {
                foreach (var component in node.Components)
                    if (component.Type == TrextantProxy && ProvesComponent(node, component, TrextantProxy) &&
                        facts.GetValueOrDefault(component) is { } proxy)
                    {
                        if (!attached.TryGetValue(node, out var proxies)) attached.Add(node, proxies = []);
                        proxies.Add(proxy);
                    }

                foreach (var fsm in Fsms(node))
                foreach (var state in fsm.ValidStates)
                foreach (var action in state.Actions.Where(a => a.Kind == AddTracker))
                    if (DirectActionTarget(node, action.Get<FsmOwner>("Target")) is { } target &&
                        RunsTrackerAction(node, fsm, state, action) && TrackerPathReaches(node, fsm, state, action.Order))
                        scripted.Add(target);
            }

            var links = new List<(CheckFields From, int ReferenceId, SceneDumpObject Owner, CheckFields To)>();
            foreach (var proxies in attached.Values)
            foreach (var proxy in proxies)
                if (proxy.Get("appearAfter")?.Reference() is { InstanceId: int referenceId } reference &&
                    ResolveComponent(reference, TrextantProxy) is { } link &&
                    facts.GetValueOrDefault(link.Component) is { } preceding)
                    links.Add((proxy, referenceId, link.Owner, preceding));
            var conflictingReferences = links.GroupBy(link => link.ReferenceId)
                .Where(group => group.Select(link => link.To).Distinct().Skip(1).Any()).Select(group => group.Key).ToHashSet();
            var conflictingProxies = links.GroupBy(link => link.To)
                .Where(group => group.Select(link => link.ReferenceId).Distinct().Skip(1).Any()).Select(group => group.Key).ToHashSet();
            var predecessors = links.Where(link => !conflictingReferences.Contains(link.ReferenceId) &&
                !conflictingProxies.Contains(link.To)).ToDictionary(link => link.From, link => (link.Owner, Proxy: link.To));

            // Component references carry a different ID namespace from objects.
            // The existing typed ownership join is required; these edges describe
            // hint ordering, never aliasing, payout sharing or placement.
            var finite = new Dictionary<CheckFields, bool>();
            bool FiniteSequence(CheckFields start)
            {
                var path = new HashSet<CheckFields>();
                var current = start;
                while (!finite.ContainsKey(current) && path.Add(current) &&
                    predecessors.TryGetValue(current, out var step))
                    current = step.Proxy;
                var valid = finite.TryGetValue(current, out var known) ? known :
                    !predecessors.ContainsKey(current) &&
                    (!current.ClaimsField("appearAfter") || current.Get("appearAfter") is { Null: true });
                foreach (var proxy in path) finite[proxy] = valid;
                return valid;
            }

            var marked = attached.Keys.Concat(scripted).ToHashSet();
            foreach (var node in marked)
            {
                var proxies = attached.GetValueOrDefault(node);
                var reason = proxies is null ? "A configured script can attach a Trextant marker here." :
                    scripted.Contains(node) ? "Marked by the Trextant; a configured script can also attach this marker." :
                    "Marked by the Trextant.";
                Add(node, reason, false);
                if (proxies is not null)
                foreach (var proxy in proxies)
                {
                    if (proxy.Get("appearAfter") is { Null: true } || !proxy.ClaimsField("appearAfter")) continue;
                    if (predecessors.TryGetValue(proxy, out var before) && before.Owner != node && FiniteSequence(proxy))
                        Add(node, $"Trextant hint follows the marker on {before.Owner.Name}.", false);
                    else
                        Add(node, "Trextant hint order could not be verified.", false);
                }
            }
            return marked;
        }

        private HashSet<SceneDumpObject> MarkedPickupCopies(HashSet<SceneDumpObject> marked,
            Dictionary<SceneDumpObject, SceneWorldReference> pickups)
        {
            var copies = new HashSet<SceneDumpObject>();
            foreach (var controller in marked.Select(Parent).OfType<SceneDumpObject>().Distinct())
            {
                if (Native(controller, "PlayerDataTestResponse") is not { } condition ||
                    condition.String("runOn") != "StartThenOnEnable" ||
                    ActiveSwitches(condition, "IsFullfilled") is not { Count: 2 } yes ||
                    ActiveSwitches(condition, "IsNotFulfilled") is not { Count: 2 } no) continue;
                var pair = yes.Keys.ToArray();
                var (first, second) = (pair[0], pair[1]);
                if (Parent(first) != controller || Parent(second) != controller ||
                    !marked.Contains(first) || !marked.Contains(second) || yes[first] == yes[second] ||
                    !no.TryGetValue(first, out var noFirst) || noFirst == yes[first] ||
                    !no.TryGetValue(second, out var noSecond) || noSecond == yes[second] ||
                    !pickups.TryGetValue(first, out var item) || item.Type != "PlayerDataCollectable" ||
                    pickups.GetValueOrDefault(second) != item || !ReadableSwitchTest(condition) ||
                    !HasPoint(first) || !HasPoint(second) || first.WorldPosition != second.WorldPosition ||
                    !first.HasReliableActivity || !second.HasReliableActivity ||
                    first.ActiveInHierarchy is not bool firstActive || second.ActiveInHierarchy != !firstActive ||
                    PickupCompletion(first) is not { } completion || PickupCompletion(second) != completion ||
                    EventCallList(condition, "IsFullfilled") is not { Count: 2 } ||
                    EventCallList(condition, "IsNotFulfilled") is not { Count: 2 })
                    continue;

                copies.Add(firstActive ? second : first);
            }
            return copies;
        }

        private static bool ReadableSwitchTest(CheckFields controller)
        {
            var test = controller.Get("test");
            return test?.String("$type") == "PlayerDataTest" && test.List("TestGroups") is { Count: > 0 } groups &&
                groups.All(group => group.String("$type") == "PlayerDataTest+TestGroup" &&
                    group.List("Tests") is { Count: > 0 } tests && tests.All(term =>
                        term.String("$type") == "PlayerDataTest+Test" && term.String("Type") == "Bool" &&
                        ReadableIdentity(term.String("FieldName")) && term.Get("BoolValue")?.Flag is not null));
        }

        private static IReadOnlyList<CheckFields>? EventCallList(CheckFields data, string field) =>
            data.Get(field) is { } evt && evt.String("$type") == "UnityEngine.Events.UnityEvent" &&
            evt.Get("m_PersistentCalls") is { } calls && calls.String("$type") == "UnityEngine.Events.PersistentCallGroup" &&
            calls.Get("m_Calls") is { Array: true } list ? list.Entries ?? (IReadOnlyList<CheckFields>)[] : null;

        private (string Scene, string Id)? PickupCompletion(SceneDumpObject owner)
        {
            // The native pickup writes its completion through this very
            // PersistentBoolItem when it owns persistence. If the shared
            // asset instead handles uniqueness, both pickups use that exact
            // same native payload. Do not assume PlayerDataCollectable is unique.
            if (Native(owner, "CollectableItemPickup") is not { } pickup ||
                pickup.String("playerDataBool") != "" || pickup.String("pickupFailSendEventUp") != "" ||
                !LocalPickupPresentation(owner, pickup) ||
                ComponentOwner(pickup.Get("persistent")?.Reference(), "PersistentBoolItem") != owner ||
                Native(owner, "PersistentBoolItem") is not { } save || save.Get("dontSave")?.Flag is not false ||
                save.Get("saveCondition") is not { } condition || condition.String("$type") != "PlayerDataTest" ||
                condition.Get("TestGroups") is not { Array: true, Entries: null } ||
                save.Get("itemData") is not { } data || data.String("$type") != "PersistentBoolItem+PersistentBoolData" ||
                data.String("Mutator") != "None" || data.Get("IsSemiPersistent")?.Flag is not false ||
                data.String("ID") is not { } id || !ReadableIdentity(id) ||
                data.String("SceneName") is not { } scene || ownerClaims[owner].Scene is not { } capturedScene ||
                capturedScene != review.SceneName || !ReadableIdentity(capturedScene)) return null;
            foreach (var phase in new[] { "OnPickupStart", "OnPickedUp", "OnPreviouslyPickedUp", "OnPickupEnd" })
                if (EventCallList(pickup, phase) is not { Count: 0 }) return null;
            if (EventCallList(pickup, "OnPickup") is not { } pickupCalls ||
                Callbacks(pickup, "OnPickup").Count(call => call is { Method: "Stop", Mode: "Void" } &&
                    call.Target.Type is "TimedEventCaller" or "UnityEngine.AudioSource" &&
                    ComponentOwner(call.Target, call.Target.Type) == owner) != pickupCalls.Count)
                return null;
            if (scene.Length == 0)
            {
                // PersistentItem.EnsureSetup uses GameManager.GetBaseSceneName
                // only for unset scope, never for an explicitly stored scope.
                string[] suffixes = ["_boss_defeated", "_boss", "_preload", "_bellway", "_mapper", "_boss_golem",
                    "_boss_golem_rest", "_boss_beastfly", "_additive", "_pre", "_caravan", "_festival"];
                var suffix = suffixes.FirstOrDefault(value => capturedScene.EndsWith(value, StringComparison.InvariantCultureIgnoreCase));
                scene = suffix is null ? capturedScene : capturedScene[..^suffix.Length];
            }
            return ReadableIdentity(scene) ? (scene, id) : null;
        }

        private bool LocalPickupPresentation(SceneDumpObject owner, CheckFields pickup) =>
            // DoPickupAction turns pickupEffect ON and extraEffects OFF.
            // Only the captured no-activation / empty-local-holder form can
            // rule out a separate payload in that native path.
            pickup.Get("pickupEffect") is { Null: true } &&
            ComponentOwner(pickup.Get("spriteRenderer")?.Reference(), "UnityEngine.SpriteRenderer") == owner &&
            pickup.Get("extraEffects") is { } extra && (extra.Null ||
                GameObject(extra.Reference()) is { HasReliableFillerEvidence: true, Children.Count: 0 } holder &&
                Parent(holder) == owner && holder.Components is [{ Type: "UnityEngine.Transform" }]);

        // Intentionally a proof of a bounded configured entry, not arbitrary
        // graph reachability or a replay of the current FSM. Only the observed
        // setup/guard action families can advance it; unrecognized actions,
        // unsupported event sources and ambiguous edges stop this proof.
        private bool TrackerPathReaches(SceneDumpObject owner, CheckFsm fsm, CheckState destination, int addOrder)
        {
            if (!fsm.Global.Empty) return false;
            var guards = new HashSet<TrackerSlot> { new("FsmBool", "Activated") };
            foreach (var action in destination.Actions)
                if (action.Order < addOrder && action.Kind == "BoolTest" &&
                    TrackerBool(action) is { Variable: true, Name: { } slot })
                    guards.Add(new("FsmBool", slot));
            var visited = new HashSet<CheckState>();
            var budget = 64;
            bool Reaches(CheckState? state)
            {
                if (state is null || budget-- <= 0 || !visited.Add(state)) return false;
                try
                {
                    // This runs on every accepted predecessor, including both
                    // converging configuration arms. A cleared slot cannot be
                    // recovered from the ready declaration in the next state.
                    if (state == destination)
                        return PreservesSlots(state.Actions.Where(action => action.Order < addOrder), guards);
                    if (!PreservesSlots(state.Actions, guards)) return false;
                    if (VerifiedSetup(fsm, owner, state))
                        return Reaches(fsm.Next(state, "FINISHED"));

                    // Effect selection is documentary only. Require every
                    // configured branch to reach the same attachment path.
                    if (ExactActions(state, "EnumSwitch") && state.One("EnumSwitch")?
                        .Get<TrackerEnumBranch>("trackerBranch") is { } selection &&
                        ReadableIdentity(selection.Selector.Name) && !fsm.Variables.UnreadableCheckTables.Contains("enumVariables") &&
                        SingleCheck(fsm.Variables.CheckEnums.Where(value => value is null ||
                            value.Name == selection.Selector.Name)) is { Variable: true } declaration &&
                        declaration.EnumType == selection.Selector.EnumType &&
                        selection.Event != "FINISHED" &&
                        state.Transitions.ReadableEvents.All(evt => evt == selection.Event || evt == "FINISHED"))
                        return Reaches(fsm.Next(state, "FINISHED")) && Reaches(fsm.Next(state, selection.Event));

                    if (ExactActions(state, "GameObjectIsNull", "SetGameObject") &&
                        state.One("GameObjectIsNull") is { } nullTest && nullTest.IsFalse("everyFrame") &&
                        nullTest.Get<FsmValue<SceneWorldReference>>("gameObject") is not null &&
                        CompletionEvent(nullTest, "isNull") && CompletionEvent(nullTest, "isNotNull") &&
                        state.One("SetGameObject")?.IsFalse("everyFrame") is true &&
                        state.Transitions.Only("FINISHED"))
                        return Reaches(fsm.Next(state, "FINISHED"));

                    if ((ExactActions(state, "BoolTest") ||
                         ExactActions(state, "BoolTest", "StringCompare", "PlayerDataBoolTest") && EmptySaveName(fsm, state)) &&
                        UnclearedBranch(owner, fsm, state) is { } pending &&
                        FirstTypedAction(fsm.Next(state, state.One("BoolTest")!.TrackerEvent("isTrue")!))
                            is { Kind: DisableTracker } disable &&
                        disable.Get<FsmOwner>("Target") is { UseOwner: true })
                        return Reaches(pending);
                    return false;
                }
                finally { visited.Remove(state); }
            }
            return Reaches(fsm.State(fsm.Start));
        }

        private CheckState? UnclearedBranch(SceneDumpObject owner, CheckFsm fsm, CheckState state)
        {
            // Native PersistentBoolItem binds Activated on its owning FSM and
            // supplies the saved bit on load (default false). The ready bit
            // isn't the startup input. Do not infer the binding from a writer
            // elsewhere in the graph or from a state/FSM name.
            if (Native(owner, "PersistentBoolItem") is not { } persistence || persistence.Get("dontSave")?.Flag is not false ||
                persistence.Get("itemData")?.String("$type") != "PersistentBoolItem+PersistentBoolData" ||
                Has(owner, "CollectableItemPickup") ||
                state.One("BoolTest") is not { } test || TrackerBool(test) is not { Variable: true, Name: "Activated" } input ||
                TrackerBoolValue(fsm, input) is null || !CompletionEvent(test, "isFalse") ||
                test.TrackerEvent("isTrue") is not { Length: > 0 } skip || skip == "FINISHED" ||
                fsm.Next(state, "FINISHED") is not { } next || fsm.Next(state, skip) is not { } other || other == next ||
                !state.Transitions.ReadableEvents.All(evt => evt == "FINISHED" || evt == skip))
                return null;
            var fsms = Fsms(owner).ToArray();
            return fsms.Length == ComponentClaims(owner, "PlayMakerFSM").Count() &&
                fsms.All(candidate => !candidate.Variables.UnreadableCheckTables.Contains("boolVariables") &&
                    candidate.Variables.CheckBooleans.All(slot => slot is not null &&
                        (candidate == fsm || slot.Name != "Activated"))) ? next : null;
        }

        private static bool EmptySaveName(CheckFsm fsm, CheckState state) =>
            state.One("BoolTest")?.TrackerEvent("isFalse") == "" &&
            state.One("StringCompare") is { } compare && compare.IsFalse("everyFrame") &&
            compare.Get<SceneLiteralString>("stringVariable") is { IsVariable: true, VariableName.Length: > 0 } name &&
            StringSlot(fsm, name) == "" && compare.Text("compareTo") == "" &&
            compare.TrackerEvent("equalEvent") == "FINISHED" && compare.TrackerEvent("notEqualEvent") == "" &&
            state.One("PlayerDataBoolTest") is { } test &&
            test.Get<SceneLiteralString>("boolName") is { IsVariable: true } lookup && lookup.VariableName == name.VariableName &&
            test.TrackerEvent("isTrue") == state.One("BoolTest")!.TrackerEvent("isTrue") &&
            test.TrackerEvent("isFalse") == "";

        private bool RunsTrackerAction(SceneDumpObject owner, CheckFsm fsm, CheckState state, CheckAction action)
        {
            for (var index = 0; index < action.Order; index++)
            {
                if (state.ActionTypes[index] is not { } type) continue;
                if (type == PlayMakerAction + AddTracker &&
                    state.Actions.FirstOrDefault(prior => prior.Order == index)?.Get<FsmOwner>("Target") is { } target &&
                    DirectActionTarget(owner, target) is not null) continue;
                if (type != PlayMakerAction + "BoolTest" ||
                    state.Actions.FirstOrDefault(a => a.Order == index) is not { } test ||
                    TrackerBool(test) is not { } condition || condition.Variable && condition.Name == "Activated" ||
                    condition.Variable && SingleCheck(fsm.Variables.CheckBooleans.Where(value =>
                        value is null || value.Name == condition.Name)) is not { Exposed: true } ||
                    TrackerBoolValue(fsm, condition) is not bool value ||
                    test.TrackerEvent(value ? "isTrue" : "isFalse") != "") return false;
            }
            return true;
        }

        private static bool CompletionEvent(CheckAction action, string field) =>
            action.TrackerEvent(field) is "" or "FINISHED";

        private static FsmValue<bool?>? TrackerBool(CheckAction action) =>
            action.IsFalse("everyFrame") ? action.Get<FsmValue<bool?>>("boolVariable") : null;

        private static bool? TrackerBoolValue(CheckFsm fsm, FsmValue<bool?> condition) => !condition.Variable ? condition.Value :
            !ReadableIdentity(condition.Name) || fsm.Variables.UnreadableCheckTables.Contains("boolVariables") ? null :
            SingleCheck(fsm.Variables.CheckBooleans.Where(v => v is null || v.Name == condition.Name))?.Value;

        private static bool ExactActions(CheckState state, params string[] kinds) =>
            state.ActionTypes.OfType<string>().SequenceEqual(kinds.Select(kind => kind is
                "CheckAlertRangeByName" or "WaitForHeroInPosition" or "PlayAudioEvent" ? kind : PlayMakerAction + kind));

        private static bool PreservesSlots(IEnumerable<CheckAction> prefix, IReadOnlySet<TrackerSlot> protectedSlots) =>
            prefix.All(action => action.TrackerWrites is { } writes &&
                !writes.Any(protectedSlots.Contains));

        private static CheckAction? FirstTypedAction(CheckState? state)
        {
            if (state is null) return null;
            var order = Array.FindIndex(state.ActionTypes.ToArray(), type => type is not null);
            return state.Actions.FirstOrDefault(action => action.Order == order);
        }

        private bool VerifiedSetup(CheckFsm fsm, SceneDumpObject owner, CheckState state)
        {
            if (!state.Transitions.Only("FINISHED")) return false;
            if (ExactActions(state, "WaitForHeroInPosition"))
                return state.One("WaitForHeroInPosition") is { } wait &&
                    wait.TrackerEvent("sendEvent") == "FINISHED" &&
                    wait.Get<FsmValue<bool?>>("skipIfAlreadyPositioned") is { Variable: false, Value: true };
            // Native lookup/setup operations finish on entry; GetPosition
            // and SetIntValue do so only in their verified one-shot form.
            var enabled = state.ActionTypes.OfType<string>().ToArray();
            if (enabled.Length != state.Actions.Count) return false;
            for (var i = 0; i < enabled.Length; i++)
            {
                var action = state.Actions[i];
                if (enabled[i] != PlayMakerAction + action.Kind) return false;
                switch (action.Kind)
                {
                    case "GetOwner" when ObjectVariable(action.Get<FsmValue<SceneWorldReference>>("storeGameObject")) is not null:
                    case "FindNamedChild" when action.Get<FsmOwner>("gameObject") is not null &&
                        ObjectVariable(action.Get<FsmValue<SceneWorldReference>>("storeResult")) is not null:
                    case "FindChild" when action.Get<FsmOwner>("gameObject") is not null && action.Text("childName") is not null &&
                        ObjectVariable(action.Get<FsmValue<SceneWorldReference>>("storeResult")) is not null:
                    case "SetParent" when action.Get<FsmOwner>("gameObject") is not null &&
                        action.Get<FsmValue<SceneWorldReference>>("parent") is { Variable: false, Value.IsNull: true }:
                    case "GetPosition" or "SetIntValue" when action.IsFalse("everyFrame"):
                    case "PreBuildTK2DSprites" when action.Get<FsmValue<SceneWorldReference>>("gameObject") is not null:
                        continue;
                    case "ActivateAllChildren" when state.Name == fsm.Start && action.IsFalse("activate") &&
                        action.Get<FsmValue<SceneWorldReference>>("gameObject") is { } group &&
                        EmptySetupChild(owner, fsm, state.Actions.Take(i), group):
                        continue;
                    case "NextFrameEvent" when i == enabled.Length - 1 && action.TrackerEvent("sendEvent") == "FINISHED":
                        continue;
                    default: return false;
                }
            }
            return true;
        }

        private bool EmptySetupChild(SceneDumpObject owner, CheckFsm fsm, IEnumerable<CheckAction> prior,
            FsmValue<SceneWorldReference> group)
        {
            if (ObjectVariable(group) is not { } slot || ActionTarget(owner, fsm, new(false, group)) is not { } child ||
                Parent(child) != owner || !child.HasReliableFillerEvidence || child.Children.Count != 0 ||
                owner.Children.Count(other => other.Name == child.Name) != 1) return false;
            var actions = prior.ToArray();
            var lookup = SingleCheck(actions.Where(action => action.Kind == "FindChild" &&
                action.Get<FsmOwner>("gameObject") is { UseOwner: true } && action.Text("childName") == child.Name &&
                !child.Name.Contains('/') && ObjectVariable(action.Get<FsmValue<SceneWorldReference>>("storeResult")) == slot));
            return lookup is not null &&
                actions.All(action => action.Kind is "GetOwner" or "FindChild" or "FindNamedChild") &&
                PreservesSlots(actions.Where(action => action != lookup), new HashSet<TrackerSlot> { new("FsmGameObject", slot) });
        }

        private void ReadMarkedClearance(SceneDumpObject node)
        {
            // Only the supported repeated-strike mechanic. Existing native
            // access proofs still run independently (no general FSM walk).
            if (!OwnedTerrain(node) || !HasCollider(node) || Has(node, "CollectableItemPickup") || Has(node, "BreakableHolder")) return;
            foreach (var fsm in Fsms(node))
            {
                if (!fsm.Global.Empty || fsm.State(fsm.Start) is not { } start ||
                    !ExactActions(start, "NextFrameEvent") || !VerifiedSetup(fsm, node, start) ||
                    fsm.Next(start, "FINISHED") is not { } init || !ClamSetup(fsm, init) ||
                    UnclearedBranch(node, fsm, init) is not { } idle || !ExactActions(idle, "ReceivedDamage") ||
                    idle.One("ReceivedDamage") is not { } damage ||
                    damage.Get<FsmOwner>("Target") is not { UseOwner: true } || !damage.IsFalse("ignoreNail") ||
                    damage.Get<SceneLiteralString>("collideTag") is not { IsVariable: true, VariableName: "" } ||
                    damage.TrackerEvent("sendEvent") is not { Length: > 0 } impact ||
                    fsm.Next(idle, impact) is not { } range || !ClamRange(node, fsm, init, range, idle) ||
                    fsm.Next(range, "FINISHED") is not { } hit || !ClamHit(node, fsm, init, hit) ||
                    fsm.Next(hit, "FINISHED") is not { } strike || !ExactActions(strike, "SpawnObjectFromGlobalPool",
                        "IntAdd", "IntCompare", "PlayRandomAudioClipTableV2") ||
                    strike.One("IntAdd") is not { } decrement || !decrement.IsFalse("everyFrame") ||
                    decrement.Get<FsmValue<int?>>("intVariable") is not { Variable: true, Name.Length: > 0 } counter ||
                    decrement.Get<FsmValue<int?>>("add") is not { Variable: false, Value: -1 } ||
                    fsm.Variables.UnreadableCheckTables.Contains("intVariables") ||
                    SingleCheck(fsm.Variables.Integers.Where(value => value is null || value.Name == counter.Name)) is not { Value: >= 0 } ||
                    strike.One("IntCompare") is not { } compare || !compare.IsFalse("everyFrame") ||
                    compare.Get<FsmValue<int?>>("integer1") is not { Variable: true } tested || tested.Name != counter.Name ||
                    compare.Get<FsmValue<int?>>("integer2") is not { Variable: false, Value: 0 } ||
                    compare.TrackerEvent("lessThan") is not { Length: > 0 } clears || compare.TrackerEvent("equal") != clears ||
                    compare.TrackerEvent("greaterThan") != "" || fsm.Next(strike, "FINISHED") != idle ||
                    fsm.Next(strike, clears) is not { } effect || !ClamEffect(node, fsm, init, effect) ||
                    !StableClamSlots(node, fsm, init, idle, range, hit, strike, effect, decrement, counter.Name)) continue;
                Add(node, "Striking this obstruction can clear the passage.");
                return;
            }
        }

        private static bool ClamSetup(CheckFsm fsm, CheckState init)
        {
            // This setup initializes the native local damage listener. The
            // typed optional operands below are absent in this configuration,
            // so they cannot deactivate the owner or a sibling before entry.
            var actions = init.Actions;
            return init.ActionTypes.OfType<string>().SequenceEqual(actions.Select(action => PlayMakerAction + action.Kind)) &&
                actions.Count >= 8 && actions[0].Kind == "GetOwner" &&
                ObjectVariable(actions[0].Get<FsmValue<SceneWorldReference>>("storeGameObject")) is not null &&
                actions[1] is { Kind: "SetBoolValue" } set && set.IsFalse("everyFrame") &&
                set.Get<FsmValue<bool?>>("boolVariable") is { Variable: true, Name: not (null or "" or "Activated") } &&
                actions.Skip(2).Take(actions.Count - 7).All(action => action.Kind == "FindNamedChild" &&
                    action.Get<FsmOwner>("gameObject") is { UseOwner: true } &&
                    ObjectVariable(action.Get<FsmValue<SceneWorldReference>>("storeResult")) is not null) &&
                actions[^5] is { Kind: "FadeNestedFadeGroup" } fade && UnchangedNullTarget(fsm, init, fade.Get<FsmOwner>("Target")) &&
                actions[^4] is { Kind: "ActivateGameObject" } activate && activate.IsFalse("everyFrame") &&
                activate.IsFalse("resetOnExit") && UnchangedNullTarget(fsm, init, activate.Get<FsmOwner>("gameObject")) &&
                actions[^3].Kind == "BoolTest" && actions[^2].Kind == "StringCompare" &&
                actions[^1].Kind == "PlayerDataBoolTest" && EmptySaveName(fsm, init);
        }

        private static bool NullTarget(CheckFsm fsm, FsmOwner? target) =>
            target is { UseOwner: false, Object: { Value.IsNull: true } operand } &&
            (!operand.Variable || fsm.Variables.PlacementObjects?.Find(operand.Name) is { Value.IsNull: true });

        private static bool UnchangedNullTarget(CheckFsm fsm, CheckState init, FsmOwner? target) =>
            NullTarget(fsm, target) && (OwnerVariable(target) is not { } slot ||
                PreservesSlots(init.Actions, new HashSet<TrackerSlot> { new("FsmGameObject", slot) }));

        private bool ClamRange(SceneDumpObject owner, CheckFsm fsm, CheckState init, CheckState range, CheckState idle) =>
            ExactActions(range, "GameObjectIsNull", "CheckAlertRangeByName") &&
            range.One("GameObjectIsNull") is { } test && test.IsFalse("everyFrame") &&
            test.Get<FsmValue<SceneWorldReference>>("gameObject") is { Value.IsNull: true } guard &&
            ObjectVariable(guard) is { } slot && NullChildLookup(owner, fsm, init, slot) &&
            test.TrackerEvent("isNull") == "FINISHED" && test.TrackerEvent("isNotNull") == "" &&
            range.One("CheckAlertRangeByName") is { } check && check.IsFalse("everyFrame") &&
            check.Get<CheckEventTarget>("eventTarget") is { Kind: "Self", Owner.UseOwner: true } &&
            check.Get<string>("alertRangeName") == slot && check.Text("sendEvent") == "FINISHED" &&
            check.Text("outOfRangeEvent") is { Length: > 0 } cancel && cancel != "FINISHED" &&
            fsm.Next(range, cancel) == idle;

        private bool NullChildLookup(SceneDumpObject owner, CheckFsm fsm, CheckState init, string slot) =>
            owner.HasReliableFillerEvidence && !slot.Contains('/') && owner.Children.All(child => ReadableIdentity(child.Name) && child.Name != slot) &&
            fsm.Variables.PlacementObjects?.Find(slot) is { Value.IsNull: true } &&
            SingleCheck(init.Actions.Where(action => action.Kind == "FindNamedChild" &&
                ObjectVariable(action.Get<FsmValue<SceneWorldReference>>("storeResult")) == slot)) is not null;

        private bool ClamHit(SceneDumpObject owner, CheckFsm fsm, CheckState init, CheckState hit) =>
            ExactActions(hit, "PlayAudioEvent", "SendEventByName", "DoCameraShake", "Tk2dPlayFrame",
                "SetPositionToObject", "PlayParticleEmitterChildren", "SendMessage", "NextFrameEvent") &&
            hit.One("SendEventByName") is { } send && send.IsFalse("everyFrame") &&
            send.Get<CheckEventTarget>("eventTarget") is { Kind: "GameObject" } target &&
            UnchangedNullTarget(fsm, init, target.Owner) &&
            hit.One("DoCameraShake")?.Get<FsmValue<double?>>("Delay") is { Variable: false, Value: 0 } &&
            hit.One("SetPositionToObject")?.IsFalse("everyFrame") is true &&
            hit.One("SendMessage")?.Get<FsmOwner>("gameObject") is { } message &&
            OwnerVariable(message) is { } slot && NullTarget(fsm, message) && NullChildLookup(owner, fsm, init, slot) &&
            hit.One("NextFrameEvent")?.TrackerEvent("sendEvent") == "FINISHED";

        private bool ClamEffect(SceneDumpObject owner, CheckFsm fsm, CheckState init, CheckState effect)
        {
            if (!ExactActions(effect, "ActivateGameObject", "ActivateGameObject", "SetPolygonCollider")) return false;
            var first = ClearedChild(owner, fsm, init, effect.Actions[0]);
            var second = ClearedChild(owner, fsm, init, effect.Actions[1]);
            // The first switch disables the local damage/mask surface. Its
            // native collision and presentation cleanup does not issue a
            // local FSM exit; an added scripted child would not be evidence.
            return first is not null && OwnComponent(first, "DamageHero") is not null &&
                SceneTransport.Flatten(first.Children).Prepend(first).All(part =>
                    part.HasReliableFillerEvidence && part.Components.All(component => component.Type is
                        "UnityEngine.Transform" or "UnityEngine.PolygonCollider2D" or "UnityEngine.BoxCollider2D" or
                        "UnityEngine.SpriteRenderer" or "UnityEngine.AudioSource" or "DamageHero" or "MaskerBase" or
                        "CameraLockArea" or "PersistentBoolItem" or "Remasker" or "DebugDrawColliderRuntime" or "EventRegister" or
                        "TeamCherry.NestedFadeGroup.NestedFadeGroupSpriteRenderer")) &&
                second is not null && first != second && Terrain(second);
        }

        private bool StableClamSlots(SceneDumpObject owner, CheckFsm fsm, CheckState init, CheckState idle,
            CheckState range, CheckState hit, CheckState strike, CheckState effect, CheckAction decrement, string counter)
        {
            var guard = range.One("GameObjectIsNull")?.Get<FsmValue<SceneWorldReference>>("gameObject");
            var eventTarget = hit.One("SendEventByName")?.Get<CheckEventTarget>("eventTarget")?.Owner;
            var messageTarget = hit.One("SendMessage")?.Get<FsmOwner>("gameObject");
            var move = hit.One("SetPositionToObject");
            var locator = move?.Get<FsmOwner>("gameObject");
            var spawn = strike.One("SpawnObjectFromGlobalPool");
            if (ObjectVariable(guard) is not { } rangeSlot || OwnerVariable(messageTarget) is not { } messageSlot ||
                OwnerVariable(locator) is not { } locatorSlot || BoundLocalChild(owner, fsm, init, locator) is not { } point ||
                point.Children.Count != 0 || !point.HasReliableFillerEvidence ||
                point.Components.Any(component => component.Type is not ("UnityEngine.Transform" or "ConstrainPosition")) ||
                ObjectVariable(move?.Get<FsmValue<SceneWorldReference>>("targetObject")) is not { } damageSource ||
                idle.One("ReceivedDamage")?.TrackerWrites is not { } inputWrites ||
                !inputWrites.Contains(new("FsmGameObject", damageSource)) ||
                spawn?.Get<FsmValue<SceneWorldReference>>("gameObject") is not { Variable: false, Value: { IsNull: false, Type: "UnityEngine.GameObject" } } ||
                ObjectVariable(spawn.Get<FsmValue<SceneWorldReference>>("spawnPoint")) != locatorSlot ||
                OwnerVariable(effect.Actions[0].Get<FsmOwner>("gameObject")) is not { } damageSlot ||
                OwnerVariable(effect.Actions[1].Get<FsmOwner>("gameObject")) is not { } terrainSlot)
                return false;

            var protectedSlots = new HashSet<TrackerSlot> { new("FsmBool", "Activated"), new("FsmInt", counter) };
            // Permit exactly the verified local child lookup as each object
            // slot's source. Neither an unrelated lookup nor the damage
            // listener may overwrite one of those slots.
            var lookups = new HashSet<CheckAction>();
            foreach (var slot in new[] { rangeSlot, messageSlot, locatorSlot, damageSlot, terrainSlot })
            {
                if (!protectedSlots.Add(new("FsmGameObject", slot))) return false;
                if (SingleCheck(init.Actions.Where(action => action.Kind == "FindNamedChild" &&
                    ObjectVariable(action.Get<FsmValue<SceneWorldReference>>("storeResult")) == slot)) is not { } lookup)
                    return false;
                lookups.Add(lookup);
            }
            if (OwnerVariable(eventTarget) is { } receiver && !protectedSlots.Add(new("FsmGameObject", receiver))) return false;
            if (!PreservesSlots(init.Actions.Where(action => !lookups.Contains(action)), protectedSlots) ||
                !PreservesSlots(idle.Actions, protectedSlots)) return false;

            // Both returns to the listener reuse the same established
            // bindings. Check the full admitted range/hit/counter segment,
            // not just the first traversal. Only the verified decrement
            // changes the counter, and only ReceivedDamage sets the hit source.
            protectedSlots.Add(new("FsmGameObject", damageSource));
            return decrement.TrackerWrites is [{ Type: "FsmInt", Name: var written }] &&
                written == counter && PreservesSlots(range.Actions.Concat(hit.Actions)
                    .Concat(strike.Actions.Where(action => action != decrement)).Concat(effect.Actions), protectedSlots);
        }

        private SceneDumpObject? ClearedChild(SceneDumpObject owner, CheckFsm fsm, CheckState init, CheckAction action)
        {
            return action.Get<FsmValue<bool?>>("activate") is { Variable: false, Value: false } &&
                action.IsFalse("everyFrame") && action.IsFalse("resetOnExit")
                ? BoundLocalChild(owner, fsm, init, action.Get<FsmOwner>("gameObject")) : null;
        }

        private SceneDumpObject? BoundLocalChild(SceneDumpObject owner, CheckFsm fsm, CheckState init, FsmOwner? operand)
        {
            if (OwnerVariable(operand) is not { } slot || ActionTarget(owner, fsm, operand) is not { } child ||
                Parent(child) != owner || child.Name != slot || slot.Contains('/') || owner.Children.Count(peer => peer.Name == slot) != 1 ||
                SingleCheck(init.Actions.Where(find => find.Kind == "FindNamedChild" &&
                    ObjectVariable(find.Get<FsmValue<SceneWorldReference>>("storeResult")) == slot)) is null)
                return null;
            return child;
        }
    }
}
