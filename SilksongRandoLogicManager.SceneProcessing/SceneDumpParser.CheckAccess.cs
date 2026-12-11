namespace Silksong_Rando_Logic_Manager.Services;

public sealed partial class SceneDumpParser
{
    private sealed partial class CheckReview
    {
        private sealed record Callback(SceneWorldReference Target, string Method, string Mode, CheckFields? Argument);
        private static IEnumerable<Callback> Callbacks(CheckFields data, string evt)
        {
            if (data.Get(evt) is not { } callGroup || callGroup.String("$type") != "UnityEngine.Events.UnityEvent" ||
                callGroup.Get("m_PersistentCalls") is not { } persistence ||
                persistence.String("$type") != "UnityEngine.Events.PersistentCallGroup") yield break;
            foreach (var call in persistence.List("m_Calls"))
                if (call.String("$type") == "UnityEngine.Events.PersistentCall" &&
                    call.String("m_CallState") is "RuntimeOnly" or "EditorAndRuntime" &&
                    call.Get("m_Target")?.Reference() is { } target && call.String("m_MethodName") is { Length: > 0 } method &&
                    call.String("m_Mode") is { Length: > 0 } mode)
                    yield return new(target, method, mode, call.Get("m_Arguments"));
        }

        private bool ClearsTerrain(SceneDumpObject owner, CheckFsm fsm, CheckState state) =>
            state.Actions.Any(a =>
                a.Kind is ("SetCollider" or "ActivateGameObject") &&
                ActionTarget(owner, fsm, a.Get<FsmOwner>("gameObject")) is { } target &&
                LocalDescendant(target, owner) && a.IsFalse("resetOnExit") &&
                (a.Kind == "SetCollider"
                    ? Terrain(target) && IsFalse(fsm, a, "active")
                    : OwnedTerrain(target) && IsFalse(fsm, a, "activate") && a.IsFalse("everyFrame")));

        private static bool IsFalse(CheckFsm fsm, CheckAction action, string field) => action.IsFalse(field) ||
            action.Get<FsmValue<bool?>>(field) is { Variable: true, Name: { } slot } &&
            !fsm.Variables.UnreadableCheckTables.Contains("boolVariables") &&
            SingleCheck(fsm.Variables.CheckBooleans.Where(v => v is null || v.Name == slot)) is { Value: false };

        private void ReadBlockade(SceneDumpObject node)
        {
            if (Native(node, "Breakable") is { } breaking && breaking.Get("hitsToBreak")?.Integer is > 0 &&
                breaking.List("wholeParts").Any(r => GameObject(r.Reference()) is { } part && LocalDescendant(part, node) && Terrain(part)))
                Add(node, breaking.Get("ignorePersistence")?.Flag is false && IsSaving(node) &&
                    ComponentOwner(breaking.Get("persistent")?.Reference(), "PersistentBoolItem") == node
                    ? "Breaking this wall clears the passage and saves the change."
                    : "Breaking this wall clears the passage.");

            if (Terrain(node) && Fsm(node, "breakable_wall_v2") is { } wall &&
                wall.ValidStates.Where(hit => hit.One("ReceivedDamage")?.Get<FsmOwner>("Target") is { UseOwner: true })
                    .SelectMany(hit => new[] { wall.Next(hit, "QUICK BREAK"), wall.Next(hit, "BREAK") })
                    .OfType<CheckState>().Any(opened => ClearsTerrain(node, wall, opened)))
                Add(node, "Breaking this wall clears the passage.");

            if (Native(node, "Gate") is { } gate && TerrainGate(node, gate))
                Add(node, "Blocks the passage until the gate opens.");

            if (Native(node, "BellShrineGateLock") is { } shrineLock)
            {
                var inputs = shrineLock.List("bellLocks");
                var locks = inputs
                    .Where(x => x.String("$type") == "BellShrineGateLock+BellLock" &&
                        GameObject(x.Get("Root")?.Reference()) is { } bell && Parent(bell) == node)
                    .Select(x => x.String("PdBool")).OfType<string>().Where(ReadableIdentity).ToHashSet(StringComparer.Ordinal);
                // This typed lock is inside the mechanism carrying the
                // collider. Do not match a lock to a nearby unrelated gate.
                if (locks.Count > 0 && Ancestors(node).FirstOrDefault(n => OwnComponent(n, "UnityEngine.Animator") is not null)
                    is { } barrier && (Terrain(barrier) || barrier.Children.Any(Terrain)))
                    Add(barrier, locks.Count == inputs.Count
                        ? $"Blocks passage until its {locks.Count} bell shrine requirements are met."
                        : "Blocks passage with bell shrine requirements.");
            }
        }

        private bool TerrainGate(SceneDumpObject node, CheckFields gate) =>
            (gate.Get("deactivateIfOpened")?.Flag is true && OwnedTerrain(node) ||
             Callbacks(gate, "onOpened").Concat(Callbacks(gate, "onOpen")).Any(call =>
                call is { Method: "SetActive", Mode: "Bool" } && call.Argument?.Get("m_BoolArgument")?.Flag is false &&
                GameObject(call.Target) is { } target && LocalDescendant(target, node) && Terrain(target)));

        private void ReadControls()
        {
            foreach (var node in nodes)
            {
                if (Native(node, "ItemReceptacle") is { } key && key.Get("requiredItem")?.Reference() is { } item && PickupType(item) &&
                    key.Get("requiredItemCount")?.Integer is > 0)
                {
                    var gate = ComponentOwner(key.Get("unlock")?.Reference(), "Gate");
                    var opensGate = gate is not null && Native(gate, "Gate") is { } gateData &&
                        (TerrainGate(gate, gateData) ||
                         Callbacks(key, "onStartUnlocked").Any(OpensTransition) &&
                         IsSaving(ComponentOwner(key.Get("persistent")?.Reference(), "PersistentBoolItem")));
                    var unlocksLift = nodes.Any(lift => Native(lift, "LiftControl") is { } control &&
                        ComponentOwner(control.Get("unlockReceptacle")?.Reference(), "ItemReceptacle") == node &&
                        key.Get("persistent")?.Reference() is { Type: "PersistentBoolItem" } save &&
                        IsSaving(ComponentOwner(save, "PersistentBoolItem")));
                    var opensTransition = Callbacks(key, "onUnlock").Any(call => OpensTransition(call) &&
                        Callbacks(key, "onStartUnlocked").Any(start => start.Target == call.Target && OpensTransition(start)));
                    Add(node, $"Requires {item.Name}.", opensGate || unlocksLift || opensTransition);
                }

                if (Native(node, "LiftControl") is { } liftControl && IsSaving(ComponentOwner(
                    liftControl.Get("persistentUnlocked")?.Reference(), "PersistentBoolItem")))
                {
                    foreach (var stop in liftControl.List("stops").Where(s => s.String("$type") == "LiftControl+LiftStop" &&
                        s.Get("CallPlateUnlocks")?.Flag is true))
                    {
                        var plates = stop.List("CallPlates").Select(p => p.Reference()).Append(stop.Get("CallPlate")?.Reference());
                        foreach (var reference in plates)
                            if (reference is { Type: "TempPressurePlate" or "PersistentPressurePlate" } &&
                                ComponentOwner(reference, reference.Type) is { } plate && HasCollider(plate))
                            {
                                Add(plate, "Pressing the plate unlocks the lift.");
                                Add(node, "The lift unlocks from its linked call plate.", false);
                            }
                    }
                }

                if (Native(node, "Lever") is { } lever && HasCollider(node))
                {
                    ReadShrineCompletion(node, lever);
                    foreach (var call in Callbacks(lever, "OnActivated"))
                    {
                        if (call.Mode != "Void" || call.Method is not ("OpenDoorPositive" or "OpenDoorNegative" or "OpenDoor") ||
                            ComponentOwner(call.Target, "Trapdoor") is not { } door || Native(door, "Trapdoor") is not { } trapdoor ||
                            !OwnedTerrain(door) || !trapdoor.List("retractLevers").Any(retract =>
                                retract.Get("Lever")?.Reference() is { } reference && GameObject(reference) == node &&
                                retract.Get("LeverControl")?.Reference() is { } control && ComponentOwner(control, "Lever") == node))
                            continue;
                        if (trapdoor.Get("stayOpen")?.Flag is false && trapdoor.Get("closeWaitTime")?.Number is > 0)
                        {
                            Add(node, "Opens the passage temporarily.", node.HasReliableActivity && node.ActiveInHierarchy is true);
                            Add(door, "Blocks passage between temporary openings.", false);
                        }
                        else if (trapdoor.Get("stayOpen")?.Flag is true)
                            Add(node, "Opens the passage.", node.HasReliableActivity && node.ActiveInHierarchy is true);
                    }
                }

                var tk2d = Native(node, "Lever_tk2d");
                var plateControl = Native(node, "PersistentPressurePlate");
                if ((tk2d is null && plateControl is null) || !HasCollider(node)) continue;
                if (tk2d?.String("fsmActivateEvent") is { Length: > 0 } evt)
                foreach (var targetRef in tk2d.List("fsmGates"))
                {
                    if (ResolveComponent(targetRef.Reference(), "PlayMakerFSM", evt) is not { } binding ||
                        fsmFacts.GetValueOrDefault(binding.Component) is not { } bound ||
                        !ReferenceEquals(Fsm(binding.Owner, bound.Name), bound) || bound.Received(evt) is not { } opening) continue;
                    var target = binding.Owner;
                    if (IsSaving(node) && LiftUnlockRestoration(target, bound, opening))
                        Add(node, "Unlocks the lift and restores access on return.");
                    else if (ClearsTerrain(target, bound, opening) &&
                        tk2d.String("setPlayerDataBool") is { Length: > 0 } flag)
                        Add(node, IsSaving(node) && bound.Received("OPEN") is { } live &&
                            CompletionPath(bound, live, 5).Any(state => ClearsTerrain(target, bound, state))
                            ? $"Opens the passage and restores access on return ({flag})."
                            : $"Opens the passage and sets {flag}.");
                    else if (CompletionPath(bound, opening, 5).Any(s => ClearsTerrain(target, bound, s)))
                        Add(node, "Opens the passage.");
                }
                foreach (var switchData in new[] { tk2d, plateControl }.OfType<CheckFields>())
                foreach (var reference in switchData.List("connectedGates").Concat(switchData.List("unlockables")))
                {
                    if (ComponentOwner(reference.Reference(), "Gate") is { } gate && Native(gate, "Gate") is { } data &&
                        TerrainGate(gate, data))
                        Add(node, "Opens the passage gate.");
                    if (ReferenceEquals(plateControl, switchData) && ComponentOwner(reference.Reference(), "CogEnergyTimeline") is { } timeline &&
                        Native(timeline, "CogEnergyTimeline") is { } sequence &&
                        GameObject(sequence.Get("activateObj")?.Reference()) is { } shown && pickupNames.TryGetValue(shown, out var revealedItem))
                    {
                        Add(node, $"Pressing the plate reveals the {revealedItem} pickup.");
                        Add(timeline, $"Makes the {revealedItem} pickup available.", false);
                    }
                }
            }
        }

        private void ReadShrineCompletion(SceneDumpObject lever, CheckFields control)
        {
            foreach (var step in Callbacks(control, "OnActivated"))
            {
                if (step is not ({ Method: "SetState", Mode: "Int" } or { Method: "SetIsCompleteBool", Mode: "Void" })) continue;
                if (ComponentOwner(step.Target, "StateChangeSequence") is not { } sequence || !LocalDescendant(lever, sequence) ||
                    Native(sequence, "StateChangeSequence") is not { } data ||
                    data.String("isCompleteBool") is not { } completion || !ReadableIdentity(completion) ||
                    ComponentOwner(data.Get("persistent")?.Reference(), "PersistentIntItem") != sequence) continue;
                if (step.Method == "SetIsCompleteBool")
                    Add(lever, $"Operating the lever sets the completion flag {completion}.",
                        completion.StartsWith("bellShrine", StringComparison.Ordinal));
                else if (step.Argument?.Get("m_IntArgument")?.Integer is int stage && stage >= 0 &&
                    stage < data.List("states").Count && data.List("states")[stage].String("$type") == "StateChangeSequence+State")
                    Add(sequence, "The local lever changes the saved sequence stage.", false);
            }
        }

        private bool OpensTransition(Callback call) =>
            (call is { Method: "Activate", Mode: "Void" } ||
             call is { Method: "SetIsInactive", Mode: "Bool" } && call.Argument?.Get("m_BoolArgument")?.Flag is false ||
             call is { Method: "SetActive", Mode: "Bool" } && call.Argument?.Get("m_BoolArgument")?.Flag is true) &&
            (GameObject(call.Target) is { } obj && Has(obj, "TransitionPoint") ||
             ComponentOwner(call.Target, "TransitionPoint") is not null);

        private bool LiftUnlockRestoration(SceneDumpObject node, CheckFsm driver, CheckState restoredEntry)
        {
            if (driver.Received("OPEN") is not { } liveEntry || liveEntry == restoredEntry) return false;
            CheckAction? Send(CheckState entry) => SingleCheck(CompletionPath(driver, entry, 8).SelectMany(s => s.Actions)
                .Where(a => a.Kind is "SendEventByName" or "SendEventByNameV2"));
            if (Send(liveEntry) is not { } live || Send(restoredEntry) is not { } restore ||
                live.Get<CheckEventTarget>("eventTarget") is not { Kind: "GameObjectFSM", Fsm.Length: > 0 } liveTarget ||
                restore.Get<CheckEventTarget>("eventTarget") is not { Kind: "GameObjectFSM", Fsm.Length: > 0 } restoreTarget ||
                liveTarget.Fsm != restoreTarget.Fsm || ActionTarget(node, driver, liveTarget.Owner) is not { } lift ||
                !Has(lift, "LiftPlatform") || ActionTarget(node, driver, restoreTarget.Owner) != lift ||
                Fsm(lift, liveTarget.Fsm) is not { } movement || movement.State(movement.Start) is not { } locked ||
                live.Text("sendEvent") is not { Length: > 0 } liveEvent ||
                restore.Text("sendEvent") is not { Length: > 0 } restoreEvent || restoreEvent == liveEvent ||
                movement.Next(locked, liveEvent) is not { } first || movement.Next(locked, restoreEvent) is not { } restored)
                return false;
            SceneDumpObject? Plate(CheckState state, string method, bool argument) =>
                SingleCheck(CompletionPath(movement, state, 8).SelectMany(s => s.Actions).Where(a =>
                    a.Kind == "CallMethodProper" && a.Text("behaviour") == "SimpleButton" &&
                    a.Text("methodName") == method && a.IsFalse("EveryFrame"))
                    .Select(a => !argument || a.Operands.GetValueOrDefault("firstBool") is false
                        ? ActionTarget(lift, movement, a.Get<FsmOwner>("gameObject")) : null))
                is { } plate && LocalDescendant(plate, lift) && OwnComponent(plate, "SimpleButton") is not null ? plate : null;
            return Plate(first, "UnlockActivate", false) is { } control && Plate(restored, "SetLocked", true) == control;
        }
    }
}
