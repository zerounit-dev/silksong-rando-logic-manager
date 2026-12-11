namespace Silksong_Rando_Logic_Manager.Services;

public sealed partial class SceneDumpParser
{
    private sealed partial class CheckReview
    {
        private void ReadRestTravelAndLore()
        {
            foreach (var node in nodes)
            {
                if (Native(node, "RestBench") is not null)
                {
                    foreach (var bench in Fsms(node))
                    {
                        if (BenchSitEntry(bench) is not { } sit) continue;
                        var mode = CompletionPath(bench, sit, 8)
                            .FirstOrDefault(s => BenchChoice(s, "z_FakeBench").Any());
                        if (mode is null || SelectBenchChoice(bench, mode, "z_FakeBench") is not { } selected ||
                            !BenchPathReachesEffect(node, bench, selected.Selected, selected.Value))
                            Add(node, "Starts a bench sit interaction.", false);
                        else if (selected.Value)
                            Add(node, "The bench sit action can trigger a collapsing trap.");
                        else
                            Add(node, "Sit here to rest.");
                    }
                }

                if (Native(node, "BellBench") is { } bell && GameObject(bell.Get("tollMachine")?.Reference()) is { } toll &&
                    LocalDescendant(toll, node) &&
                    PlayerInteractions(toll).Any(binding => PaidToll(binding.Fsm, binding.Event) is { } payment &&
                        CompletionPath(binding.Fsm, payment.Paid, 6).Any(s => WritesBool(s, "hasActivatedBellBench"))))
                    Add(toll, "Pays the toll to unlock the rest bench.");

                if (Native(node, "BasicNPC") is { } reader && reader.String("interactLabel") == "Inspect" &&
                    reader.Get("giveOnFirstTalk")?.Null is true && reader.List("giveOnFirstTalkItems").Count == 0)
                    foreach (var text in reader.List("talkText"))
                        if (LoreKey(text) is { } key) Add(node, $"Reads {key}.", false);

                if (Native(node, "InteractEvents") is { } action && action.String("interactLabel") == "Inspect" &&
                    action.Get("targetFSM")?.Null is true && action.Get("inspectText") is { } textData &&
                    action.Get("yesNoPrompt")?.String("Key") == "" && LoreKey(textData) is { } readKey)
                    Add(node, $"Reads {readKey}.", false);

                foreach (var (fsm, evt) in PlayerInteractions(node).Distinct())
                {
                    if (PaidToll(fsm, evt) is { } payment)
                    {
                        var afterPayment = CompletionPath(fsm, payment.Paid, 6).ToArray();
                        if (afterPayment.Any(s => s.One("SetPlayerDataBool") is { } write &&
                            TravelUnlock(fsm, write) && HasTravelActivation(fsm, payment, evt, write)))
                            Add(node, "Pays to unlock fast travel at this station.");
                        else if (!afterPayment.Any(s => WritesBool(s, "hasActivatedBellBench")))
                            Add(node, "Offers a priced toll.", false);
                    }
                    // Busy/sleeping branches can also claim INTERACT; only the
                    // operating idle route owns the destination selector.
                    if (fsm.ValidStates.Any(entry => fsm.Next(entry, evt) is { } map &&
                        map.One("OpenFastTravelUI") is { } open && open.Get<string>("ClosedEvent") is { } closed &&
                        open.Get<CheckEnum>("StoreLocation") is { Variable: true } selected &&
                        fsm.Next(map, closed)?.One("GetFastTravelScene")?.Get<CheckEnum>("Location") is { Variable: true } destination &&
                        destination.Name == selected.Name && destination.EnumType == selected.EnumType))
                        Add(node, "Opens fast travel and selects the destination.", false);

                }

                foreach (var (fsm, evt) in PlayerInteractions(node, inspectOnly: true).Distinct())
                    if (fsm.Received(evt) is { } entry && entry.One("RunDialogue") is { } dialogue &&
                        !CuePath(fsm, entry, "FINISHED", "CONVO_END").Any(s => s.Actions.Any(a =>
                            a.Kind is "SavedItemGet" or "SavedItemGetV2" or "TakeCurrency" or "DialogueYesNo" or "DialogueYesNoItemV3" or "DialogueYesNoV2" ||
                            a.Kind == "RunFSM" && a.Get<CheckTemplate>("fsmTemplateControl") is { Cost: not null })) &&
                        ReadableText(StringSlot(fsm, dialogue.Get<SceneLiteralString>("Sheet")),
                            StringSlot(fsm, dialogue.Get<SceneLiteralString>("Key"))) is { } inspect)
                        Add(node, $"Reads {inspect}.", false);
            }
        }

        private static bool BenchSignal(CheckState state, string signal) =>
            state.Actions.Any(a => a.Kind == "SendEventByName" && a.Text("sendEvent") == signal);

        private static CheckState? BenchSitEntry(CheckFsm bench)
        {
            // The inactive bench also receives UP PRESSED. Its response
            // is not the sit protocol and must not provide a replacement path.
            var entry = SingleCheck(bench.StateClaims.Where(s => s.Transitions.Claims("UP PRESSED") &&
                (BenchSignal(s, "HERO SIT END") ||
                 bench.Next(s, "UP PRESSED") is { } next && BenchSignal(next, "BENCHREST START"))));
            return entry is not null && bench.Next(entry, "UP PRESSED") is { } sit &&
                BenchSignal(sit, "BENCHREST START") ? sit : null;
        }

        private static IEnumerable<CheckAction> BenchChoice(CheckState state, string name) =>
            state.Actions.Where(a => a.Kind == "BoolTest" &&
                (a.Get<FsmValue<bool?>>("boolVariable") is not { } operand || operand.Variable && operand.Name == name));

        private static (bool Value, CheckState Selected)? SelectBenchChoice(CheckFsm bench, CheckState state, string slot)
        {
            if (SingleCheck(BenchChoice(state, slot)) is not { } check || !check.IsFalse("everyFrame") ||
                check.Get<FsmValue<bool?>>("boolVariable") is not { Variable: true } ||
                check.Get<string>("isTrue") != (slot == "z_FakeBench" ? "FAKE" : "NO TWEEN") ||
                bench.Variables.UnreadableCheckTables.Contains("boolVariables") ||
                SingleCheck(bench.Variables.CheckBooleans.Where(v => v is null || v.Name == slot))?.Value is not bool value ||
                bench.StateClaims.SelectMany(s => s.Actions).Any(a => a.Kind == "SetBoolValue" &&
                    a.Get<FsmValue<bool?>>("boolVariable")?.Name == slot) ||
                check.Get<string>(value ? "isTrue" : "isFalse") is not { } evt) return null;
            if (evt.Length == 0 && slot == "No Sit Tween")
                evt = SingleCheck(state.Actions.Where(a => a.Kind == "Wait" && a.Get<string>("finishEvent") == "WAIT"))
                    is not null ? "WAIT" : "";
            return bench.Next(state, evt.Length == 0 ? "FINISHED" : evt) is { } selected ? (value, selected) : null;
        }

        private bool BenchPathReachesEffect(SceneDumpObject node, CheckFsm bench, CheckState start, bool fake)
        {
            var results = new Dictionary<CheckState, bool>(ReferenceEqualityComparer.Instance);
            var budget = 64;
            bool Reaches(CheckState state)
            {
                if (results.TryGetValue(state, out var cached)) return cached;
                if (budget <= 0) return false;
                budget--;
                results[state] = false; // A cycle is not proof of completing the sit.
                bool Next(string evt) => bench.Next(state, evt) is { } target && Reaches(target);
                var cues = state.Transitions.ReadableEvents.ToHashSet(StringComparer.Ordinal);
                bool reached;
                if (!fake && state.Actions.Any(a => a.Kind == "RestBenchHelperState"))
                    reached = state.One("RestBenchHelperState") is { } rest &&
                        DirectActionTarget(node, rest.Get<FsmOwner>("Target")) == node;
                else if (fake && IsTrapBench(node, state))
                    reached = true;
                else if (cues.Contains("FAKE"))
                    reached = SelectBenchChoice(bench, state, "z_FakeBench") is { } selected &&
                        selected.Value == fake && Reaches(selected.Selected);
                else if (cues.Contains("NO TWEEN"))
                    reached = SelectBenchChoice(bench, state, "No Sit Tween") is { } selected && Reaches(selected.Selected);
                else if (cues.SetEquals(["CURRENT", "OVERRIDE", "CANCEL"]) ||
                         !fake && (cues.SetEquals(["FINISHED", "NO MAP"]) || cues.SetEquals(["FINISHED", "CANCEL"])))
                    // The respawn/map/Summons alternatives are only incidental
                    // when every captured route still yields the same sit effect.
                    reached = cues.All(Next);
                else
                    reached = state.Transitions.Only("FINISHED") && Next("FINISHED") ||
                        state.Transitions.Only("WAIT") && state.One("Wait")?.Get<string>("finishEvent") == "WAIT" && Next("WAIT");
                return results[state] = reached;
            }
            return Reaches(start);
        }

        private sealed record TollPath(CheckState Entry, CheckState Paid);
        private static TollPath? PaidToll(CheckFsm fsm, string evt)
        {
            if (fsm.Received(evt) is not { } entry) return null;
            var prompt = entry.One("RunDialogue") is not null ? fsm.Next(entry, "CONVO_END") : entry;
            if (prompt?.One("RunFSM") is not { } pay || !pay.IsFalse("everyFrame") ||
                pay.Get<CheckTemplate>("fsmTemplateControl") is not { Name: "toll_dish_sub", Cost.Length: > 0 } ||
                pay.Get<string>("finishEvent") is not { } finished ||
                fsm.Next(prompt, finished.Length == 0 ? "FINISHED" : finished) is not { } paid ||
                fsm.Next(prompt, "CANCEL") is not { } cancel || cancel == paid ||
                Along(fsm, cancel, "FINISHED", 4).TakeWhile(s => fsm.Next(s, evt) != entry).Contains(paid)) return null;
            return new(entry, paid);
        }

        private static bool HasTravelActivation(CheckFsm fsm, TollPath payment, string evt, CheckAction write) =>
            fsm.ValidStates.Any(entry => fsm.Next(entry, evt) == payment.Entry &&
                entry.One("PlayerDataVariableTest") is { } owned &&
                owned.Operands.GetValueOrDefault("ExpectedValue") is true &&
                owned.Get<string>("IsExpectedEvent") is { Length: > 0 } activated &&
                fsm.Next(entry, activated) is { } already && already != payment.Entry &&
                StringSlot(fsm, owned.Get<SceneLiteralString>("VariableName")) ==
                StringSlot(fsm, write.Get<SceneLiteralString>("boolName")));

        private bool IsTrapBench(SceneDumpObject node, CheckState selected)
        {
            if (SingleCheck(selected.Actions.Where(a => a.Kind == "SendEventByNameUpwards" &&
                a.Text("EventName") == "FAKE BENCH SIT")) is not { } hazard ||
                hazard.Get<FsmOwner>("Target") is not { UseOwner: true } || hazard.Text("EventName") != "FAKE BENCH SIT") return false;
            return Ancestors(node).Any(owner => Fsms(owner).Any(fsm =>
                fsm.Received("FAKE BENCH SIT") is { } trigger &&
                CompletionPath(fsm, trigger, 5).Any(s => ClearsTerrain(owner, fsm, s))));
        }

        private static bool TravelUnlock(CheckFsm fsm, CheckAction write) =>
            write.Kind == "SetPlayerDataBool" &&
            write.Get<FsmValue<bool?>>("value") is { Variable: false, Value: true } &&
            StringSlot(fsm, write.Get<SceneLiteralString>("boolName")) is
                { Length: > 15 } flag && flag.StartsWith("Unlocked", StringComparison.Ordinal) &&
            flag.EndsWith("Station", StringComparison.Ordinal);

        private static string? LoreKey(CheckFields text) => text.String("$type") == "TeamCherry.Localization.LocalisedString"
            ? ReadableText(text.String("Sheet"), text.String("Key")) : null;
        private static string? ReadableText(string? sheet, string? key) => ReadableIdentity(sheet) && ReadableIdentity(key)
            ? $"{sheet}/{key}" : null;
    }
}
