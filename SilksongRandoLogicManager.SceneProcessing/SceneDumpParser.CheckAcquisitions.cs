namespace Silksong_Rando_Logic_Manager.Services;

public sealed partial class SceneDumpParser
{
    private sealed partial class CheckReview
    {
        private readonly Dictionary<SceneDumpObject, string> pickupNames = new(ReferenceEqualityComparer.Instance);

        private SceneWorldReference? Item(CheckFsm fsm, CheckAction action, string field = "Item")
        {
            if (action.Get<FsmValue<SceneWorldReference>>(field) is not { } operand) return null;
            if (!operand.Variable) return operand.Value.IsNull ? null : operand.Value;
            if (fsm.Variables.UnreadableCheckTables.Contains("objectVariables")) return null;
            var claims = fsm.Variables.CheckItems.Where(item => item is null || item.Name == operand.Name);
            return SingleCheck(claims) is { Value.IsNull: false } binding &&
                (operand.Value.IsNull || operand.Value == binding.Value) ? binding.Value : null;
        }

        private static string? StringSlot(CheckFsm fsm, SceneLiteralString? value)
        {
            if (value is { Valid: true, IsVariable: false }) return value.Value;
            if (value is not { Valid: true, IsVariable: true, VariableName.Length: > 0 }) return null;
            if (fsm.Variables.UnreadableCheckTables.Contains("stringVariables")) return null;
            return SingleCheck(fsm.Variables.Strings.Where(v => v is null || v.Name == value.VariableName))?.Value;
        }

        private static IEnumerable<CheckState> CompletionPath(CheckFsm fsm, CheckState? start, int max)
        {
            var state = start;
            while (state is not null && max-- > 0)
            {
                yield return state;
                if (!state.Transitions.Only("FINISHED")) yield break;
                state = fsm.Next(state, "FINISHED");
            }
        }

        // This reads an explicit continuation, not which action fires next.
        // Other exits may exist; callers only assert the supported route.
        private static IEnumerable<CheckState> Along(CheckFsm fsm, CheckState? state, string evt, int budget)
        {
            var seen = new HashSet<CheckState>(ReferenceEqualityComparer.Instance);
            while (state is not null && budget-- > 0 && seen.Add(state))
            {
                yield return state;
                state = fsm.Next(state, evt);
            }
        }

        // Follow only the named continuation signals for a known mechanic.
        // The bound limits source inspection; neither route length nor every
        // presentation outcome is part of the proof.
        private static IEnumerable<CheckState> CuePath(CheckFsm fsm, CheckState? start, params string[] cues)
        {
            if (start is null) yield break;
            var pending = new Queue<CheckState>();
            var seen = new HashSet<CheckState>(ReferenceEqualityComparer.Instance) { start };
            pending.Enqueue(start);
            for (var budget = 64; budget > 0 && pending.TryDequeue(out var state); budget--)
            {
                yield return state;
                foreach (var cue in cues)
                    if (fsm.Next(state, cue) is { } next && seen.Add(next)) pending.Enqueue(next);
            }
        }

        private IEnumerable<(CheckFsm Fsm, string Event)> PlayerInteractions(SceneDumpObject node, bool inspectOnly = false)
        {
            foreach (var prompt in node.Children.Prepend(node))
            {
                foreach (var (type, field) in new[] { ("PlayMakerNPC", "dialogueFsm"), ("InteractEvents", "targetFSM") })
                {
                    if (Native(prompt, type) is not { } data || inspectOnly && data.String("interactLabel") != "Inspect" ||
                        data.String("interactEvent") is not { Length: > 0 } evt ||
                        ResolveComponent(data.Get(field)?.Reference(), "PlayMakerFSM", evt) is not { } binding || binding.Owner != node ||
                        fsmFacts.GetValueOrDefault(binding.Component) is not { } selected ||
                        !ReferenceEquals(Fsm(node, selected.Name), selected)) continue;
                    yield return (selected, evt);
                }
            }
        }

        private void ReadGrant(SceneDumpObject node)
        {
            foreach (var (fsm, evt) in PlayerInteractions(node).Distinct())
            {
                if (ProvesAbilityShrine(fsm, evt))
                    Add(node, "Grants an ability.");
                foreach (var state in fsm.ValidStates)
                    if (ReturnedQuestInState(fsm, state) is { } quest && fsm.HasEntry(state))
                        Add(node, $"Has a scripted reward for the {quest} quest.", false);
                var interaction = fsm.Received(evt);
                if (interaction is null) continue;
                // The recognized version routes inspection and its affirmative
                // choice separately from the owner action that actually grants.
                IEnumerable<CheckState> rewardPath = [];
                bool purchase = false;
                if (interaction.One("RunDialogue") is not null)
                {
                    var prompt = GrantPrompt(fsm, fsm.Next(interaction, "CONVO_END"));
                    if (prompt?.Actions.Any(a => a.Kind is "DialogueYesNo" or "DialogueYesNoV2" or "DialogueYesNoItemV3") is true)
                        rewardPath = CompletionPath(fsm, fsm.Next(prompt, "YES"), 12);
                    else if (prompt?.One("RunFSM")?.Get<CheckTemplate>("fsmTemplateControl") is
                        { Name: "toll_dish_sub", Cost: not null } && fsm.Next(prompt, "CANCEL") is not null)
                    {
                        rewardPath = CompletionPath(fsm, fsm.Next(prompt, "FINISHED"), 12);
                        purchase = true;
                    }
                }
                ReadFirstLiquidTool(node, fsm, interaction);
                foreach (var state in CompletionPath(fsm, interaction, 10).Concat(rewardPath).Distinct())
                {
                    foreach (var action in state.Actions)
                    {
                        if (action.Kind is "SavedItemGet" or "SavedItemGetV2" && Item(fsm, action) is { } item && PickupType(item))
                            Add(node, purchase && rewardPath.Contains(state) ? $"Pays to acquire {item.Name}." : $"Grants {item.Name}.");
                        if (action.Kind == "UnlockCrest" && Item(fsm, action, "Crest") is { Type: "Crest" } crest)
                            Add(node, $"Unlocks {crest.Name}.");
                    }
                    if (ReturnedQuestInState(fsm, state) is { } reachedQuest)
                        Add(node, $"Awards the {reachedQuest} quest reward.");
                }
            }

            foreach (var fsm in Fsms(node))
            {
                if (node.Classification == SceneDumpClassification.Enemy)
                    ReadEnemyGrantContext(node, fsm);
                ReadSilkUpgrade(node, fsm);
                if (node.Classification == SceneDumpClassification.Enemy &&
                    fsm.GlobalEntry("ZERO HP") is { } defeat &&
                    CuePath(fsm, defeat, "FINISHED").Any(input => OwnInput(input, "ListenForCast", "BIND") &&
                        CuePath(fsm, fsm.Next(input, "BIND"), "FINISHED", "SHIFT").Any(result =>
                            WritesBool(result, "spinnerDefeated") && WritesBool(result, "hasNeedolin"))))
                    Add(node, "Grants Needolin during the defeat sequence.", false);
                ReadNeedolinUpgrade(node, fsm);
                ReadBarrelRescue(node, fsm);
                ReadCreatedPickup(node, fsm);
                if (IsSaving(node) && fsm.ValidStates.Any(entry =>
                    fsm.Next(entry, "LEVER HIT") is { } stage &&
                    stage.One("CallMethodProper") is { } save && save.Text("methodName") == "SaveState" &&
                    save.Text("behaviour") == "PersistentBoolItem" && save.Get<FsmOwner>("gameObject") is { UseOwner: true } &&
                    save.IsFalse("EveryFrame") && CompletionPath(fsm, stage, 5).Any(step =>
                        step.Actions.Any(a => a.Kind == "SendEventToRegister" && a.Text("eventName") == "POWER CHAMBER UNLOCK"))))
                    Add(node, "Processes lever hits and signals the power chamber unlock.");
                foreach (var state in fsm.ValidStates)
                    if (state.One("RunFSM")?.Get<CheckTemplate>("fsmTemplateControl") is
                        { Name: "needolin_play_melody_unprompted", Reward: { Type: "SubQuest" } quest } &&
                        fsm.ValidStates.Any(entry => fsm.Next(entry, "GET MELODY") == state))
                        Add(node, $"Starts the melody reward sequence for {quest.Name}.", false);
            }
        }

        private static CheckState? GrantPrompt(CheckFsm fsm, CheckState? entry)
        {
            static bool Offer(CheckState state) => state.Actions.Any(a =>
                a.Kind is "DialogueYesNo" or "DialogueYesNoV2" or "DialogueYesNoItemV3" or "RunFSM");
            foreach (var state in CompletionPath(fsm, entry, 12))
            {
                if (Offer(state)) return state;
                if (state.Transitions.Only("FINISHED")) continue;
                // A configured Boolean can select the offer before the player
                // decides. Never use the normal offer when its selector is bad.
                if (state.One("BoolTest") is not { } selector || !selector.IsFalse("everyFrame") ||
                    selector.Get<FsmValue<bool?>>("boolVariable") is not { } input) return null;
                var selected = input.Variable
                    ? fsm.Variables.UnreadableCheckTables.Contains("boolVariables") ? null :
                        SingleCheck(fsm.Variables.CheckBooleans.Where(v => v is null || v.Name == input.Name))?.Value
                    : input.Value;
                if (selected is not bool value || selector.Get<string>(value ? "isTrue" : "isFalse") is not { Length: > 0 } evt)
                    return null;
                return CompletionPath(fsm, fsm.Next(state, evt), 12).FirstOrDefault(Offer);
            }
            return null;
        }

        private void ReadFirstLiquidTool(SceneDumpObject node, CheckFsm fsm, CheckState entry)
        {
            foreach (var state in CompletionPath(fsm, entry, 8))
            {
                if (state.One("GetToolEquipInfo") is not { } info ||
                    Item(fsm, info, "Tool") is not { Type: "ToolItemStatesLiquid" } tool ||
                    info.Get<FsmValue<bool?>>("StoreIsUnlocked") is not { Variable: true, Name.Length: > 0 } slot ||
                    SingleCheck(state.Actions.Where(a => a.Kind == "BoolTest" &&
                        (a.Get<FsmValue<bool?>>("boolVariable") is not { } test || test.Name == slot.Name))) is not { } check ||
                    check.Order <= info.Order || !check.IsFalse("everyFrame") ||
                    check.Get<FsmValue<bool?>>("boolVariable") is not { Variable: true } ||
                    check.Get<string>("isFalse") is not { Length: > 0 } absent ||
                    fsm.Next(state, absent) is not { } unowned) continue;
                if (CuePath(fsm, unowned, "FINISHED", "CONVO_END").Any(s =>
                    s.One("SetToolUnlocked") is { } grant && Item(fsm, grant, "Tool") == tool))
                    Add(node, $"Grants {ItemDisplay(tool)} on the first acquisition.");
            }
        }

        private void ReadSilkUpgrade(SceneDumpObject node, CheckFsm fsm)
        {
            if (Native(node, "SavedItemTrackerMarker") is not { } marker ||
                !marker.List("items").Any(i => i.Reference() is { Type: "PlayerDataCollectable", Name: "Silk Heart" })) return;
            if (fsm.ValidStates.Any(s => s.One("Trigger2dEvent")?.Get<string>("sendEvent") is { Length: > 0 } touch &&
                CuePath(fsm, fsm.Next(s, touch), "L", "R", "FINISHED").Any(result =>
                    result.Actions.Any(a => a.Kind == "CallMethodProper" && a.Text("behaviour") == "HeroController" &&
                        a.Text("methodName") == "AddToMaxSilkRegen" && a.IsFalse("EveryFrame") &&
                        a.Get<FsmOwner>("gameObject")?.Object is { Value: { Valid: true, Type: "UnityEngine.GameObject" } }))))
                Add(node, "Collects a Silk Heart and increases maximum silk regeneration.");
        }

        private static string ItemDisplay(SceneWorldReference item) =>
            item is { Type: "CollectableItemMemento", Name: "Hunter Heart" } ? "Hunter's Heart" : item.Name!;

        private static bool OwnInput(CheckState state, string kind, string evt) =>
            state.One(kind) is { } input && input.Get<string>("wasPressed") == evt &&
            input.Get<CheckEventTarget>("eventTarget") is { Kind: "Self", Owner.UseOwner: true, Fsm: "" };

        private void ReadEnemyGrantContext(SceneDumpObject node, CheckFsm fsm)
        {
            foreach (var state in fsm.ValidStates)
            {
                // The direct actor FSM owns this action. An incoming edge
                // corroborates its local role, not when the actor awards it.
                if (state.One("CollectableItemCollect") is { } collect &&
                    collect.Get<FsmValue<int?>>("Amount") is { Variable: false, Value: > 0 } &&
                    Item(fsm, collect) is { } item && PickupType(item) && fsm.HasEntry(state))
                    Add(node, $"This script has a grant action for {ItemDisplay(item)}.", false);
            }
        }

        private void ReadCreatedPickup(SceneDumpObject node, CheckFsm fsm)
        {
            foreach (var state in fsm.ValidStates)
            {
                var created = state.One("CreateObject");
                if (created?.Get<FsmValue<SceneWorldReference>>("gameObject") is not
                        { Variable: false, Value: { Valid: true, Type: "UnityEngine.GameObject", IsNull: false } } ||
                    created.Get<FsmValue<SceneWorldReference>>("storeObject") is not { Variable: true, Name.Length: > 0 } slot ||
                    state.One("SetCollectablePickupItem") is not { } assign || assign.Order <= created.Order ||
                    assign.Get<FsmOwner>("Target")?.Object is not { Variable: true } operand || operand.Name != slot.Name ||
                    Item(fsm, assign) is not { } item || !PickupType(item) || !fsm.HasEntry(state)) continue;
                // The created object's placement and entry condition need
                // their own proofs; this is an owner-local assignment only.
                Add(node, $"Scripted creation of the {ItemDisplay(item)} pickup.", false);
            }
        }

        private string? ReturnedQuestInState(CheckFsm fsm, CheckState state)
        {
            return state.One("GetQuestReward") is { } get && Item(fsm, get, "Quest") is { Type: "Quest" } quest &&
                get.Get<FsmValue<SceneWorldReference>>("StoreReward") is { Variable: true, Name.Length: > 0 } destination &&
                state.One("SetToolUnlocked") is { } give && give.Order > get.Order &&
                give.Get<FsmValue<SceneWorldReference>>("Tool") is { Variable: true } slot && slot.Name == destination.Name ? quest.Name : null;
        }

        private void ReadNeedolinUpgrade(SceneDumpObject node, CheckFsm fsm)
        {
            const string flag = "hasDoubleJump";
            foreach (var region in fsm.ValidStates)
            {
                if (region.One("CheckHeroPerformanceRegion") is not { } input || input.Get<FsmOwner>("Target") is not { UseOwner: true } ||
                    input.Get<string>("ActiveOuter") is not { Length: > 0 } playing || fsm.Next(region, playing) is not { } playingState ||
                    !Along(fsm, playingState, "FINISHED", 16).Any(s => WritesBool(s, flag))) continue;
                var guarded = CompletionPath(fsm, fsm.State(fsm.Start), 8).Any(state =>
                    state.One("PlayerDataVariableTest") is { } check && check.Text("VariableName") == flag &&
                    check.Operands.GetValueOrDefault("ExpectedValue") is true &&
                    check.Get<string>("IsExpectedEvent") is { Length: > 0 } yes &&
                    check.Get<string>("IsNotExpectedEvent") is { Length: > 0 } no &&
                    fsm.Next(state, yes) is { } acquired && fsm.Next(state, no) is { } unowned && acquired != unowned &&
                    Along(fsm, unowned, "FINISHED", 5).Any(s => fsm.Next(s, "ENTER") == region));
                Add(node, guarded ? "Grants Faydown Cloak through the unowned Needolin route." :
                    "A Needolin response leads to the Faydown Cloak unlock action.", guarded);
            }
        }

        private void ReadBarrelRescue(SceneDumpObject node, CheckFsm fsm)
        {
            if (!HasCollider(node)) return;
            foreach (var entry in fsm.ValidStates)
            {
                if (entry.One("ReceivedDamage") is not { } damage || damage.Get<FsmOwner>("Target") is not { UseOwner: true } ||
                    damage.Get<string>("sendEvent") is not { Length: > 0 } hit ||
                    fsm.Next(entry, hit) is not { } range || range.One("CheckAlertRangeByName") is not { } check ||
                    check.Get<CheckEventTarget>("eventTarget") is not { Kind: "Self", Owner.UseOwner: true, Fsm: "" } ||
                    check.Text("sendEvent") is not { Length: > 0 } rescue || fsm.Next(range, rescue) is not { } release) continue;
                // Inspect the immediate release outcomes and their short local
                // continuations. Don't infer an interpreter for the range or
                // direction selection (and don't use unrelated states).
                var outcomes = release.Actions.Any(a => a.Kind == "ActivateGameObject")
                    ? new CheckState?[] { release }
                    : release.Transitions.ReadableEvents.Select(evt => fsm.Next(release, evt)).ToArray();
                var actors = outcomes.Select(outcome => SingleCheck(Along(fsm, outcome, "FINISHED", 4)
                    .Select(s => s.One("ActivateGameObject")).OfType<CheckAction>()
                    .Where(a => a.IsFalse("everyFrame") && a.IsFalse("resetOnExit") &&
                        a.Get<FsmValue<bool?>>("activate") is { Variable: false, Value: true })
                    .Select(a => ActionTarget(node, fsm, a.Get<FsmOwner>("gameObject"))))).ToArray();
                foreach (var actor in actors.OfType<SceneDumpObject>().Distinct())
                {
                    if (actor == node || !LocalDescendant(actor, node) || !Fsms(actor).Any(control =>
                        Along(control, control.State(control.Start), "FINISHED", 5).Any(s =>
                            s.One("SavedItemGetV2") is { } give && give.Get<FsmValue<int?>>("Amount") is { Variable: false, Value: > 0 } &&
                            Item(control, give) is { Type: "QuestTargetPlayerDataBools", Name: "FleasCollected Target" }))) continue;
                    Add(node, "In-range damage releases a Lost Flea rescue actor.", actors.All(a => a == actor));
                    Add(actor, "Has the Lost Flea rescue grant.", false);
                }
            }
        }

        private static bool WritesBool(CheckState state, string field) => state.Actions.Any(a =>
            a.Kind == "SetPlayerDataBool" && a.Text("boolName") == field &&
                a.Get<FsmValue<bool?>>("value") is { Variable: false, Value: true } ||
            a.Kind == "SetPlayerDataVariable" && a.Text("VariableName") == field && a.Operands.GetValueOrDefault("SetValue") is true);

        private static bool ProvesAbilityShrine(CheckFsm fsm, string evt)
        {
            const string abilityEnum = "GlobalEnums.WeaverSpireAbility";
            if (fsm.Variables.UnreadableCheckTables.Contains("enumVariables") ||
                fsm.Received(evt) is not { } interaction) return false;
            foreach (var check in CompletionPath(fsm, fsm.State(fsm.Start), 8))
            {
                var candidates = check.Actions.Where(a => a.Kind == "EnumCompare").Where(a =>
                {
                    var input = a.Get<CheckEnum>("enumVariable");
                    var literal = a.Get<CheckEnum>("compareTo");
                    if (input is not null && input.EnumType != abilityEnum || literal is not null && literal.EnumType != abilityEnum)
                        return false;
                    return input is null || literal is null || literal.Variable ||
                        SingleCheck(fsm.Variables.CheckEnums.Where(v => v is null || v.Name == input.Name)) is not { } selected ||
                        selected.Value == literal.Value;
                });
                if (SingleCheck(candidates) is not { } branch ||
                    branch.Get<CheckEnum>("enumVariable") is not { Variable: true, EnumType: abilityEnum } slot ||
                    branch.Get<CheckEnum>("compareTo") is not { Variable: false, EnumType: abilityEnum } operand ||
                    SingleCheck(fsm.Variables.CheckEnums.Where(v => v is null || v.Name == slot.Name)) is not
                        { Variable: true, EnumType: abilityEnum } chosen || chosen.Value != operand.Value ||
                    branch.Get<string>("equalEvent") is not { Length: > 0 } selectedEvent ||
                    fsm.Next(check, selectedEvent) is not { } selectedState) continue;

                foreach (var guard in CompletionPath(fsm, selectedState, 8))
                {
                    if (guard.One("PlayerDataBoolTest") is not { } test ||
                        test.Get<SceneLiteralString>("boolName") is not { IsVariable: true, VariableName.Length: > 0 } flag ||
                        SingleCheck(selectedState.Actions.Where(a => a.Kind == "SetStringValue" &&
                            (a.Get<SceneLiteralString>("stringVariable") is not { } destination || destination.VariableName == flag.VariableName)))
                            is not { } assignment || !assignment.IsFalse("everyFrame") ||
                        assignment.Get<SceneLiteralString>("stringVariable") is not { IsVariable: true } ||
                        assignment.Text("stringValue") is not { } field || !ReadableIdentity(field) ||
                        test.Get<string>("isTrue") is not { Length: > 0 } collected ||
                        fsm.Next(guard, collected) is not { } owned ||
                        test.Get<string>("isFalse") is not { } unownedEvent ||
                        fsm.Next(guard, unownedEvent.Length == 0 ? "FINISHED" : unownedEvent) is not { } ready ||
                        ready == owned || !CompletionPath(fsm, ready, 8).Any(s => fsm.Next(s, evt) == interaction)) continue;
                    if (CuePath(fsm, interaction, "FINISHED", "CONVO_END").Any(bind =>
                        OwnInput(bind, "ListenForCast", "BIND") &&
                        CuePath(fsm, fsm.Next(bind, "BIND"), "FINISHED", "NEXT", "ITEM", "SKILL", "POWERUP", "GET ITEM MSG END")
                            .Any(s => SingleCheck(s.Actions.Where(a => a.Kind == "SetPlayerDataBool" &&
                                    (a.Get<SceneLiteralString>("boolName") is not { } target ||
                                     target.IsVariable && target.VariableName == flag.VariableName ||
                                     !target.IsVariable && target.Value == field))) is { } write &&
                                write.Get<SceneLiteralString>("boolName") is { IsVariable: true } output &&
                                output.VariableName == flag.VariableName &&
                                write.Get<FsmValue<bool?>>("value") is { Variable: false, Value: true })))
                        return true;
                }
            }
            return false;
        }

        private void ReadReleaseAndCopies(HashSet<SceneDumpObject> marked)
        {
            var native = nodes.Select(n => (Node: n, Item: Native(n, "CollectableItemPickup")?.Get("item")?.Reference()))
                .Where(pair => PickupType(pair.Item)).ToArray();
            var items = native.ToDictionary(p => p.Node, p => p.Item!);
            var replacements = ReadPickupReplacements(items);
            var markedCopies = MarkedPickupCopies(marked, items);
            foreach (var (node, item) in native)
            {
                pickupNames[node] = item!.Name!;
                if (replacements.Contains(node)) continue;
                var battle = Ancestors(node).FirstOrDefault(n => Has(n, "BattleScene"));
                var alternatives = native.Any(peer => peer.Item == item && peer.Node != node &&
                    (RelatedBattlePickup(node, battle, peer.Node) || RelatedReleaseVariants(node, peer.Node)));
                if (ReturnSurface(node, item) is { } returnEvidence)
                    Add(node, returnEvidence, false);
                else if (item.Type == "Quest")
                    Add(node, $"Collects {item.Name} from a quest pickup.", false);
                else if (AfterDefeatSurface(node) && Parent(node) is { } owner &&
                    native.Any(peer => peer.Item == item && peer.Node != node && LocalDescendant(peer.Node, owner) &&
                        !AfterDefeatSurface(peer.Node)))
                    Add(node, $"Collects {item.Name} on the post-defeat return surface.", false);
                else if (alternatives)
                    Add(node, $"Collects {item.Name} on this encounter or return surface.", false);
                else if (markedCopies.Contains(node))
                    Add(node, $"Collects {item.Name} on a mutually exclusive presentation of the same pickup.", false);
                else
                    Add(node, $"Collects {item.Name}.");
            }
            foreach (var node in nodes)
            {
                var claims = new List<SceneWorldReference?>();
                foreach (var fsm in Fsms(node))
                {
                    if (!fsm.ValidStates.Any(state => state.Actions.Any(a => a.Kind == "CollectableItemCollect"))) continue;
                    foreach (var entry in fsm.ValidStates)
                    {
                        var possible = entry.Actions.Where(a => a.Kind == "Trigger2dEventLayer" &&
                            a.Get<FsmValue<int?>>("collideLayer") is not { Variable: false, Value: int and not 20 })
                            .Where(a => a.Get<string>("sendEvent") is not { Length: > 0 } evt ||
                                fsm.Next(entry, evt) is not { } dest || dest.Actions.Any(d => d.Kind == "CollectableItemCollect"))
                            .Take(2).ToArray();
                        if (possible.Length == 0) continue;
                        var collection = possible.Length == 1 &&
                            possible[0].Get<FsmValue<int?>>("collideLayer") is { Variable: false, Value: 20 } &&
                            possible[0].Get<string>("sendEvent") is { Length: > 0 } collectEvent
                            ? fsm.Next(entry, collectEvent) : null;
                        claims.Add(collection?.One("CollectableItemCollect") is { } get &&
                            get.Get<FsmValue<int?>>("Amount") is { Variable: false, Value: > 0 } &&
                            Item(fsm, get) is { } item && PickupType(item) ? item : null);
                    }
                }
                var selected = SingleCheck(claims.Distinct());
                foreach (var item in claims.OfType<SceneWorldReference>().Distinct())
                    if (selected == item && pickupNames.TryAdd(node, item.Name!))
                        Add(node, $"Collects {item.Name}.");
                    else
                        Add(node, $"Has a collection action for {item.Name}.", false);
            }
            foreach (var owner in nodes)
            foreach (var fsm in Fsms(owner))
            foreach (var state in fsm.ValidStates)
            {
                if (state.Actions.Any(a => a.Kind == "FlingObjectsFromGlobalPoolV3") && HasCollider(owner) &&
                    fsm.ValidStates.Any(entry => CuePath(fsm, fsm.Next(entry, "NAIL HIT"), "NAIL HIT", "FINISHED").Contains(state)))
                {
                    var payout = state.Actions.Where(a => a.Kind == "FlingObjectsFromGlobalPoolV3" &&
                            a.Get<FsmValue<int?>>("SpawnMax") is { } count &&
                            (count.Variable
                                ? fsm.Variables.UnreadableCheckTables.Contains("intVariables") ? null :
                                    SingleCheck(fsm.Variables.Integers.Where(v => v is null || v.Name == count.Name))?.Value
                                : count.Value) > 0)
                        .Select(a => a.Get<CheckPayoutPrefabs>("GameObjects")).OfType<CheckPayoutPrefabs>().ToArray();
                    if (payout.Length != 0)
                        Add(owner, (payout.Any(p => p.Rosaries), payout.Any(p => p.Shards)) switch
                        {
                            (true, true) => "Opens to release rosaries and shell shards.",
                            (true, _) => "Opens to release rosaries.",
                            _ => "Opens to release shell shards."
                        }, owner.HasReliableActivity && owner.ActiveInHierarchy is true);
                }
                if (!state.Actions.Any(a => a.Kind is "ActivateAllChildren" or "ActivateGameObject") || !fsm.HasEntry(state))
                    continue;
                if (state.One("ActivateAllChildren") is { } release && release.Operands.GetValueOrDefault("activate") is 1 &&
                    release.Get<FsmValue<SceneWorldReference>>("gameObject") is { } group &&
                    ActionTarget(owner, fsm, new(false, group)) is { } holder && LocalDescendant(holder, owner))
                    foreach (var child in holder.Children)
                        if (pickupNames.TryGetValue(child, out var pickup))
                            Add(owner, $"Enables the {pickup} pickup.", false);
                foreach (var action in state.Actions)
                    if (EnabledPickupTarget(owner, fsm, action) is { } target &&
                        pickupNames.TryGetValue(target, out var item))
                    {
                        var movesPickup = state.Actions.Any(move => move.Order < action.Order && move.Kind == "SetPositionToObject2D" &&
                            ActionTarget(owner, fsm, move.Get<FsmOwner>("gameObject")) == target);
                        Add(owner, movesPickup ? $"Positions and enables the {item} pickup." : $"Enables the {item} pickup.", false);
                    }
            }
        }

        private HashSet<SceneDumpObject> ReadPickupReplacements(Dictionary<SceneDumpObject, SceneWorldReference> items)
        {
            var replaced = new HashSet<SceneDumpObject>(ReferenceEqualityComparer.Instance);
            foreach (var breaker in nodes)
            {
                if (Native(breaker, "Breakable") is not { } breakable || breakable.Get("hitsToBreak")?.Integer is not > 0 ||
                    Parent(breaker) is not { } owner || ActiveSwitches(breakable, "onBreak") is not { } onBreak) continue;
                var pickups = onBreak.Where(s => Parent(s.Key) == owner && items.ContainsKey(s.Key)).ToArray();
                if (pickups.Length != 2 || pickups[0].Value == pickups[1].Value) continue;
                var original = pickups[0].Value ? pickups[1].Key : pickups[0].Key;
                var replacement = pickups[0].Value ? pickups[0].Key : pickups[1].Key;
                if (breaker == original || breaker == replacement || items[original] != items[replacement] ||
                    Native(original, "CollectableItemPickup") is not { } pickup ||
                    ActiveSwitches(pickup, "OnPickedUp") is not { } picked ||
                    !picked.TryGetValue(breaker, out var stillActive) || stillActive) continue;

                // The typed item corroborates the reward, not the relationship.
                // The exact reciprocal callbacks establish the two competing
                // locations; neither gets selected from this capture alone.
                var item = ItemDisplay(items[original]);
                Add(original, $"Collecting {item} here disables the breakable that switches its pickup.", false);
                Add(replacement, $"Breaking the linked object replaces the original {item} pickup with this one.", false);
                replaced.Add(original);
                replaced.Add(replacement);
            }
            return replaced;
        }

        private Dictionary<SceneDumpObject, bool>? ActiveSwitches(CheckFields data, string evt)
        {
            if (data.Get(evt) is not { } group || group.String("$type") != "UnityEngine.Events.UnityEvent" ||
                group.Get("m_PersistentCalls") is not { } persistence ||
                persistence.String("$type") != "UnityEngine.Events.PersistentCallGroup") return null;
            var targets = new Dictionary<SceneDumpObject, bool>(ReferenceEqualityComparer.Instance);
            foreach (var call in persistence.List("m_Calls"))
            {
                if (call.String("m_CallState") == "Off" ||
                    call.String("m_MethodName") is { } method && method != "SetActive") continue;
                if (call.String("$type") != "UnityEngine.Events.PersistentCall" ||
                    call.String("m_CallState") is not ("RuntimeOnly" or "EditorAndRuntime") ||
                    call.String("m_MethodName") != "SetActive" || call.String("m_Mode") != "Bool" ||
                    call.Get("m_Arguments")?.Get("m_BoolArgument")?.Flag is not bool active ||
                    GameObject(call.Get("m_Target")?.Reference()) is not { } target || !targets.TryAdd(target, active)) return null;
            }
            return targets;
        }

        private SceneDumpObject? EnabledPickupTarget(SceneDumpObject owner, CheckFsm fsm, CheckAction action) =>
            action.Kind == "ActivateGameObject" && action.Get<FsmValue<bool?>>("activate") is { Variable: false, Value: true } &&
            action.IsFalse("everyFrame") && action.IsFalse("resetOnExit") &&
            ActionTarget(owner, fsm, action.Get<FsmOwner>("gameObject")) is { } target && target != owner ? target : null;

        private string? ReturnSurface(SceneDumpObject pickup, SceneWorldReference item)
        {
            // This proof is local to the return capture. It neither joins the
            // item to a different visit nor decides when it is first awarded.
            foreach (var parent in Ancestors(pickup))
                if (OwnComponent(parent, "TestGameObjectActivator")?.WorldEvidence is
                    { Valid: true, Test: { Value: true } test } condition &&
                    test.Field.StartsWith("defeated", StringComparison.Ordinal) &&
                    GameObject(condition.Activate) is { } returned && returned != parent &&
                    GameObject(condition.Deactivate) is { } prior && prior != returned &&
                    Parent(returned) == parent && Parent(prior) == parent && LocalDescendant(pickup, returned))
                    return $"{ItemDisplay(item)} is in the alternative group enabled by {test.Field}.";
            return null;
        }

        private bool RelatedBattlePickup(SceneDumpObject node, SceneDumpObject? battle, SceneDumpObject peer)
        {
            var other = Ancestors(peer).FirstOrDefault(n => Has(n, "BattleScene"));
            if (battle is not null && other is not null && battle != other && Parent(battle) is { } controller &&
                Parent(other) == controller && SameBattleCompletion(battle, other) && Fsm(controller, "Control") is not null)
                return true;
            var encounter = battle ?? other;
            var returnPickup = battle is not null ? peer : node;
            if (encounter is null || Parent(encounter) is not { } parent || Parent(returnPickup) is not { } returnGroup ||
                Parent(returnGroup) != parent || Fsm(parent, "Control") is not { } phase)
                return false;
            return phase.ValidStates.Any(state => phase.Next(state, "BATTLE") is not null &&
                phase.Next(state, "COMPLETED") is { } completed &&
                completed.Actions.Any(a => EnabledPickupTarget(parent, phase, a) == returnGroup));
        }

        private bool SameBattleCompletion(SceneDumpObject left, SceneDumpObject right)
        {
            static IEnumerable<string> Flags(CheckFields? battle) =>
                new[] { battle?.String("setPDBoolOnEnd"), battle?.String("setExtraPDBoolOnEnd") }
                    .OfType<string>().Where(name => name.Length != 0);
            return Flags(Native(left, "BattleScene")).Intersect(Flags(Native(right, "BattleScene")), StringComparer.Ordinal).Any();
        }

        private bool RelatedReleaseVariants(SceneDumpObject node, SceneDumpObject peer)
        {
            foreach (var controller in Ancestors(node).Where(a => IsSaving(a) && LocalDescendant(peer, a)))
            foreach (var fsm in Fsms(controller))
            {
                // Both roles must be addressed from the same saved controller:
                // a live release of one pickup and enabled return geometry for
                // the other. The item reference alone is not a grouping key.
                bool Enables(CheckState state, SceneDumpObject pickup, bool direct) => state.Actions.Any(a =>
                    EnabledPickupTarget(controller, fsm, a) is { } target &&
                    (direct ? target == pickup : target != pickup && LocalDescendant(pickup, target)));
                var release = fsm.ValidStates.Where(s => fsm.Next(s, "ITEM COLLECTED") is not null);
                var restore = CompletionPath(fsm, fsm.State(fsm.Start), 8)
                    .SelectMany(s => CompletionPath(fsm, fsm.Next(s, "ACTIVATE"), 8)).ToArray();
                if (release.Any(s => Enables(s, node, true)) && restore.Any(s => Enables(s, peer, false)) ||
                    release.Any(s => Enables(s, peer, true)) && restore.Any(s => Enables(s, node, false)))
                    return true;
            }
            return false;
        }

        private bool AfterDefeatSurface(SceneDumpObject node)
        {
            if (Native(node, "PlayerDataTestResponse") is not { } response || response.String("runOn") != "StartThenOnEnable" ||
                response.Get("test") is not { } test || test.String("$type") != "PlayerDataTest" ||
                SingleCheck(test.List("TestGroups")) is not { } group || group.String("$type") != "PlayerDataTest+TestGroup" ||
                SingleCheck(group.List("Tests")) is not { } condition || condition.String("$type") != "PlayerDataTest+Test" ||
                condition.String("Type") != "Bool" || condition.Get("BoolValue")?.Flag is not true ||
                condition.String("FieldName") is not { } field || !field.StartsWith("defeated", StringComparison.Ordinal)) return false;
            return Callbacks(response, "IsNotFulfilled").Any(c => c is { Method: "SetActive", Mode: "Bool" } &&
                c.Argument?.Get("m_BoolArgument")?.Flag is false && GameObject(c.Target) == node);
        }
    }
}
