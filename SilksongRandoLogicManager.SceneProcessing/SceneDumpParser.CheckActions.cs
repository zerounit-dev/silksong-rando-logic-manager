namespace Silksong_Rando_Logic_Manager.Services;

public sealed partial class SceneDumpParser
{
    private Dictionary<SceneDumpComponent, CheckFsm>? checkFsms;
    private sealed record CheckEnum(string Name, string EnumType, int Value, bool Variable);
    private sealed record CheckEventTarget(string Kind, FsmOwner Owner, string? Fsm);
    private sealed record CheckTemplate(string Name, string? Cost, SceneWorldReference? Reward);
    private sealed record CheckPayoutPrefabs(bool Rosaries, bool Shards);
    private sealed record TrackerEnumBranch(string Event, CheckEnum Selector);
    private sealed record CheckAction(int Order, string Kind, Dictionary<string, object> Operands)
    {
        public TrackerSlot[]? TrackerWrites { get; init; }
        public T? Get<T>(string field) where T : class => Operands.GetValueOrDefault(field) as T;
        public string? Text(string field) => Get<SceneLiteralString>(field) is { IsVariable: false } value ? value.Value : null;
        public string? TrackerEvent(string field) => Get<string>("tracker:" + field);
        public bool IsFalse(string field) => Operands.GetValueOrDefault(field) is 0 ||
            Get<FsmValue<bool?>>(field) is { Variable: false, Value: false };
    }
    // A malformed endpoint still claims its readable event. A nameless entry
    // might compete for any event. Neither is equivalent to an absent edge.
    private sealed class CheckEdges
    {
        private readonly Dictionary<string, string?> claims = new(StringComparer.Ordinal);
        public bool Unknown { get; set; }
        public bool Empty => !Unknown && claims.Count == 0;
        public bool Only(string evt) => !Unknown && claims.Count == 1 && Destination(evt) is not null;
        public bool Claims(string evt) => Unknown || claims.ContainsKey(evt);
        public IEnumerable<string> ReadableEvents => Unknown ? [] : claims.Keys;
        public string? Destination(string evt) => Unknown ? null : claims.GetValueOrDefault(evt);
        public void Add(string evt, string? target)
        {
            if (!claims.TryAdd(evt, target)) claims[evt] = null;
        }
    }

    private sealed record CheckState(string Name, CheckEdges Transitions, IReadOnlyList<CheckAction> Actions,
        IReadOnlyList<string?> ActionTypes, bool Valid)
    {
        public CheckAction? One(string action) => SingleCheck(Actions.Where(a => a.Kind == action));
    }
    private sealed record CheckFsm(string Name, string Start, CheckEdges Global,
        Dictionary<string, CheckState?> States, List<CheckState> StateClaims, bool UnknownStateName, ActivationVariables Variables)
    {
        public CheckState? State(string name) => !UnknownStateName && States.GetValueOrDefault(name) is { Valid: true } state ? state : null;
        public IEnumerable<CheckState> ValidStates => States.Values.OfType<CheckState>().Where(s => State(s.Name) == s);
        public bool Claims(string evt) => Global.Claims(evt) || StateClaims.Any(s => s.Transitions.Claims(evt));
        public CheckState? GlobalEntry(string evt) => Global.Destination(evt) is { } target ? State(target) : null;
        public bool HasEntry(CheckState state) => state.Name == Start ||
            Global.ReadableEvents.Any(evt => GlobalEntry(evt) == state) ||
            ValidStates.Any(source => source != state &&
                source.Transitions.ReadableEvents.Any(evt => Next(source, evt) == state));
        public CheckState? Next(CheckState state, string evt) => State(state.Name) == state &&
            state.Transitions.Destination(evt) is { } next &&
            (!Global.Claims(evt) || Global.Destination(evt) == next) ? State(next) : null;
        public CheckState? Received(string evt)
        {
            // Include invalid state claims before asking for a usable endpoint.
            var local = StateClaims.Where(s => s.Transitions.Claims(evt)).Take(2).ToArray();
            if (Global.Claims(evt))
            {
                var target = GlobalEntry(evt);
                return target is not null && (local.Length == 0 ||
                    local.Length == 1 && State(local[0].Name) == local[0] && Next(local[0], evt) == target) ? target : null;
            }
            return local.Length == 1 && State(local[0].Name) == local[0] ? Next(local[0], evt) : null;
        }
    }

    private static T? SingleCheck<T>(IEnumerable<T?> matches) where T : class
    {
        using var it = matches.GetEnumerator();
        if (!it.MoveNext()) return null;
        var one = it.Current;
        return it.MoveNext() ? null : one;
    }

    // Finite fields used by the workbench proofs, not a PlayMaker value model.
    private static readonly Dictionary<string, string[]> CheckActionFields = new(StringComparer.Ordinal)
    {
        ["ActivateGameObject"] = ["gameObject", "activate", "everyFrame", "resetOnExit"],
        ["SetCollider"] = ["gameObject", "active", "resetOnExit"],
        ["SetGameObjectSelf"] = ["storeGameObject", "gameObject"],
        ["GetOwner"] = ["storeGameObject"],
        ["FindNamedChild"] = ["gameObject", "childName", "storeResult"],
        ["FindChild"] = ["gameObject", "childName", "storeResult"],
        ["SetGameObject"] = ["variable", "gameObject", "everyFrame"],
        ["FlingObjectsFromGlobalPool"] = ["gameObject", "spawnPoint", "spawnMin", "spawnMax"],
        ["FlingObjectsFromGlobalPoolV3"] = ["GameObjects", "SpawnPoint", "SpawnMax"],
        ["ActivateAllChildren"] = ["gameObject", "activate"],
        ["SavedItemGet"] = ["Item", "Amount"],
        ["SavedItemGetV2"] = ["Item", "Amount"],
        ["CollectableItemCollect"] = ["Item", "Amount"],
        ["UnlockCrest"] = ["Crest"],
        ["SetPlayerDataBool"] = ["boolName", "value"],
        ["SetPlayerDataVariable"] = ["VariableName", "SetValue"],
        ["SetStringValue"] = ["stringVariable", "stringValue", "everyFrame"],
        ["EnumCompare"] = ["enumVariable", "compareTo", "equalEvent", "notEqualEvent", "everyFrame"],
        ["BoolTest"] = ["boolVariable", "isTrue", "isFalse", "everyFrame"],
        ["StringCompare"] = ["stringVariable", "compareTo", "equalEvent", "notEqualEvent", "everyFrame"],
        ["GameObjectIsNull"] = ["gameObject", "isNull", "isNotNull", "everyFrame"],
        ["EnumSwitch"] = [],
        ["NextFrameEvent"] = ["sendEvent"],
        ["WaitForHeroInPosition"] = ["sendEvent", "skipIfAlreadyPositioned"],
        ["SetParent"] = ["gameObject", "parent"],
        ["GetPosition"] = ["everyFrame"],
        ["SetIntValue"] = ["everyFrame"],
        ["PreBuildTK2DSprites"] = ["gameObject"],
        ["FadeNestedFadeGroup"] = ["Target"],
        ["PlayAudioEvent"] = [],
        ["DoCameraShake"] = ["Delay"],
        ["Tk2dPlayFrame"] = [],
        ["SetPositionToObject"] = ["gameObject", "targetObject", "everyFrame"],
        ["PlayParticleEmitterChildren"] = [],
        ["SendMessage"] = ["gameObject"],
        ["SpawnObjectFromGlobalPool"] = ["gameObject", "spawnPoint"],
        ["PlayRandomAudioClipTableV2"] = [],
        ["IntCompare"] = ["integer1", "integer2", "lessThan", "equal", "greaterThan", "everyFrame"],
        ["IntAdd"] = ["intVariable", "add", "everyFrame"],
        ["AddTreasureTrackerItemProxy"] = ["Target"],
        ["DisableTreasureTrackerItemProxy"] = ["Target"],
        ["Wait"] = ["finishEvent"],
        ["PlayerDataBoolTest"] = ["boolName", "isTrue", "isFalse"],
        ["ListenForCast"] = ["eventTarget", "wasPressed"],
        ["SetBoolValue"] = ["boolVariable", "boolValue", "everyFrame"],
        ["CheckHeroPerformanceRegion"] = ["Target", "None", "ActiveInner", "ActiveOuter"],
        ["CheckAlertRangeByName"] = ["sendEvent", "outOfRangeEvent", "eventTarget", "alertRangeName", "everyFrame"],
        ["PlayerDataVariableTest"] = ["VariableName", "ExpectedValue", "IsExpectedEvent", "IsNotExpectedEvent"],
        ["SetCollectablePickupItem"] = ["Target", "Item"],
        ["SavedItemCanGetMore"] = ["Item", "CanGet", "CannotGet"],
        ["GetQuestReward"] = ["Quest", "StoreReward"],
        ["SetToolUnlocked"] = ["Tool", "Unlocked"],
        ["GetToolEquipInfo"] = ["Tool", "StoreIsUnlocked"],
        ["SetPersistentBool"] = ["Value"],
        ["PersistentBoolItemSet"] = ["Value"],
        ["RunDialogue"] = ["Sheet", "Key"],
        ["DialogueYesNoItemV3"] = [],
        ["DialogueYesNoV2"] = [],
        ["DialogueYesNo"] = [],
        ["SendEventByName"] = ["eventTarget", "sendEvent", "delay", "everyFrame"],
        ["SendEventByNameV2"] = ["eventTarget", "sendEvent", "delay", "everyFrame"],
        ["SendEventByNameUpwards"] = ["Target", "EventName"],
        ["SendEventToRegister"] = ["eventName", "EventName"],
        ["SetFsmBool"] = ["gameObject", "fsmName", "variableName", "setValue", "everyFrame"],
        ["SetPositionToObject2D"] = ["gameObject", "targetObject", "everyFrame"],
        ["RestBenchHelperState"] = ["Target"],
        ["OpenFastTravelUI"] = ["ClosedEvent", "StoreLocation"],
        ["GetFastTravelScene"] = ["Location", "StoreSceneName"],
        ["BeginSceneTransition"] = [],
        ["TakeGeo"] = ["amount", "Amount"],
        ["TakeGeoV2"] = ["amount", "Amount"],
        ["TakeCurrency"] = ["Amount", "CurrencyType"],
        ["Trigger2dEventLayer"] = ["trigger", "collideLayer", "sendEvent"],
        ["CreateObject"] = ["gameObject", "spawnPoint", "storeObject"],
        ["CallMethodProper"] = ["gameObject", "behaviour", "methodName", "EveryFrame"],
        ["ReceivedDamage"] = ["Target", "sendEvent", "ignoreNail", "collideTag"],
        ["HitEvent"] = [],
        ["CheckDamage"] = [],
        ["CheckDamageV2"] = [],
        ["Trigger2dEvent"] = ["collideTag", "sendEvent"],
        ["RunFSM"] = ["fsmTemplateControl", "finishEvent", "everyFrame"],
    };

    private CheckEnum? ReadCheckEnum()
    {
        var shape = new WorldDataEvidence();
        bool? variable = null;
        int? value = null;
        string? name = null, kind = null;
        var fields = WorldMembers(shape, field =>
        {
            switch (field)
            {
                case "$type": WorldType(shape, "HutongGames.PlayMaker.FsmEnum"); break;
                case "name": name = WorldText(shape, allowEmpty: true); break;
                case "enumName": kind = WorldText(shape); break;
                case "intValue": value = WorldInteger(shape); break;
                case "useVariable": variable = WorldBoolean(shape); break;
                default: json.SkipValue(); break;
            }
        });
        return !shape.Invalid && !shape.HasExportError && fields.Contains("$type") &&
            name is not null && kind is not null && value is int number && variable is bool uses ? new(name, kind, number, uses) : null;
    }

    private CheckTemplate? ReadCheckTemplate()
    {
        var shape = new WorldDataEvidence();
        string? targetType = null;
        SceneWorldReference? target = null, reward = null, cost = null;
        var fields = WorldMembers(shape, field =>
        {
            switch (field)
            {
                case "$type": WorldType(shape, "HutongGames.PlayMaker.FsmTemplateControl"); break;
                case "targetType": targetType = WorldText(shape); break;
                case "target": target = ReadCheckTypedReference(); break;
                case "inputVariables":
                    var named = new HashSet<string>(StringComparer.Ordinal);
                    WorldArray(shape, () =>
                    {
                        var input = new WorldDataEvidence();
                        string? slot = null, kind = null;
                        SceneWorldReference? operand = null;
                        var outer = WorldMembers(input, member =>
                        {
                            if (member == "$type") WorldType(input, "HutongGames.PlayMaker.FsmVarOverride");
                            else if (member == "fsmVar")
                            {
                                var inner = WorldMembers(input, property =>
                                {
                                    switch (property)
                                    {
                                        case "$type": WorldType(input, "HutongGames.PlayMaker.FsmVar"); break;
                                        case "variableName": slot = WorldText(input, allowEmpty: true); break;
                                        case "type": kind = WorldText(input); break;
                                        case "objectReference": operand = ReadCheckTypedReference(); break;
                                        default: json.SkipValue(); break;
                                    }
                                });
                                if (!inner.Contains("$type")) input.Invalid = true;
                            }
                            else json.SkipValue();
                        });
                        if (slot is not ("Cost Reference" or "Give Item")) return;
                        if (!outer.Contains("$type") || !named.Add(slot) || kind != "Object" || input.Invalid) shape.Invalid = true;
                        else if (slot == "Cost Reference") cost = operand;
                        else reward = operand;
                    });
                    break;
                default: json.SkipValue(); break;
            }
        });
        return fields.Contains("$type") && !shape.Invalid && targetType == "FsmTemplate" &&
            target is { Valid: true, Type: "FsmTemplate", Name: { } name } ?
            new(name, cost is { Valid: true, Type: "CostReference" } ? cost.Name : null, reward is { Valid: true } ? reward : null) : null;
    }

    private SceneWorldReference? ReadCheckTypedReference()
    {
        var shape = new WorldDataEvidence();
        if (json.Peek() == 'n') { json.SkipValue(); return null; }
        string? type = null, name = null;
        int? id = null;
        WorldMembers(shape, field =>
        {
            switch (field)
            {
                case "type": type = WorldText(shape); break;
                case "name": name = WorldText(shape); break;
                case "instanceId": id = WorldInteger(shape); break;
                default: json.SkipValue(); break;
            }
        });
        return !shape.Invalid && !shape.HasExportError && type is not null && name is not null &&
            id is int and not 0 ? new(type, name, id, false, true) : null;
    }

    private CheckPayoutPrefabs? ReadCheckPayoutPrefabs()
    {
        var shape = new WorldDataEvidence();
        bool rosaries = false, shards = false;
        string? valueType = null, objectType = null;
        bool? variable = null;
        var fields = WorldMembers(shape, field =>
        {
            switch (field)
            {
                case "$type": WorldType(shape, "HutongGames.PlayMaker.FsmArray"); break;
                case "type": valueType = WorldText(shape); break;
                case "objectTypeName": objectType = WorldText(shape); break;
                case "useVariable": variable = WorldBoolean(shape); break;
                case "objectReferences":
                    WorldArray(shape, () =>
                    {
                        var reference = ParseWorldReference(new WorldDataEvidence());
                        rosaries |= reference is { Valid: true, Type: "UnityEngine.GameObject", Name: "Geo Small" or "Geo Med" or "Geo Large" };
                        shards |= reference is { Valid: true, Type: "UnityEngine.GameObject",
                            Name: "Shell Shard 01" or "Shell Shard 02" or "Shell Shard 03" };
                    });
                    break;
                default: json.SkipValue(); break;
            }
        });
        return !shape.Invalid && fields.Contains("$type") && valueType == "GameObject" && objectType == "UnityEngine.GameObject" &&
            variable is false && (rosaries || shards) ? new(rosaries, shards) : null;
    }

    private static bool DecodeCheckActions(List<CheckAction> result, ActivationPools pools,
        HashSet<string> fields, HashSet<string> bad, List<string?> actions, List<bool?> enabled, List<int?> starts,
        List<string?> names, List<string?> types, List<int?> positions, List<SceneLiteralString> strings,
        List<string?> events, List<FsmValue<SceneWorldReference>?> objects, List<CheckEnum?> enums, List<bool?> variables,
        List<int?> arraySizes, List<string?> arrayTypes, List<CheckTemplate?> templates, List<CheckPayoutPrefabs?> prefabs)
    {
        bool Present(string name) => fields.Contains(name) && !bad.Contains(name);
        if (!new[] { "$type", "actionNames", "actionEnabled", "actionStartIndex", "paramName", "paramDataType", "paramDataPos", "paramByteDataSize" }.All(Present) ||
            fields.Contains("error") || actions.Count != enabled.Count || actions.Count != starts.Count ||
            names.Count != types.Count || names.Count != positions.Count || names.Count != pools.Sizes.Count ||
            (starts.Count == 0 ? names.Count != 0 : starts[0] != 0) ||
            starts.Any(p => p is null or < 0 || p > names.Count) ||
            starts.Zip(starts.Skip(1)).Any(p => p.First > p.Second) ||
            enabled.Any(v => v is null) || actions.Any(n => !ReadableIdentity(n))) return false;

        for (var i = 0; i < actions.Count; i++)
        {
            const string prefix = "HutongGames.PlayMaker.Actions.";
            if (enabled[i] != true || actions[i] is not { } full) continue;
            var kind = full.StartsWith(prefix, StringComparison.Ordinal) ? full[prefix.Length..] :
                full is "SendEventToRegister" or "CheckAlertRangeByName" or "WaitForHeroInPosition" or "PlayAudioEvent" ? full :
                full == "QuestPlaymakerActions.GetQuestReward" ? "GetQuestReward" : "";
            if (!CheckActionFields.TryGetValue(kind, out var used)) continue;
            var from = starts[i]!.Value;
            var end = i + 1 == starts.Count ? names.Count : starts[i + 1]!.Value;
            var values = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (var field in used)
            {
                var found = -1;
                for (var p = from; p < end; p++)
                {
                    if (names[p] != field) continue;
                    if (found != -1) { found = -2; break; }
                    found = p;
                }
                if (found < 0 || positions[found] is not int pos || pos < 0) continue;
                T? Pool<T>(string pool, IReadOnlyList<T> data, int size = 0) =>
                    Present(pool) && pools.Sizes[found] == size && pos < data.Count ? data[pos] : default;
                var size = pools.Sizes[found];
                int? Byte(int offset) => Present("byteData") && size is int length && length > offset &&
                    pos <= pools.Bytes.Count - length && pools.Bytes[pos + offset] is >= 0 and <= 255 ? pools.Bytes[pos + offset] : null;
                string? PackedName(int start, int length)
                {
                    if (length <= 0 || length > 512) return null;
                    var text = new char[length];
                    for (var k = 0; k < text.Length; k++)
                    {
                        if (Byte(start + k) is not (>= 32 and <= 126) || Byte(start + k) is not int ascii) return null;
                        text[k] = (char)ascii;
                    }
                    return new(text);
                }
                FsmValue<bool?>? PackedBool() =>
                    Byte(0) is not (0 or 1) || size is not int boolSize ? null :
                    Byte(1) == 0 && boolSize == 2 ? new(false, "", false, Byte(0) == 1) :
                    Byte(1) == 1 && PackedName(2, boolSize - 2) is { } slot ? new(true, slot, false, null) : null;
                FsmValue<int?>? PackedInt()
                {
                    if (size is not int length || Byte(4) is not (0 or 1) || Byte(0) is not int b0 || Byte(1) is not int b1 ||
                        Byte(2) is not int b2 || Byte(3) is not int b3) return null;
                    return Byte(4) == 0 && length == 5 ? new(false, "", false, b0 | b1 << 8 | b2 << 16 | b3 << 24) :
                        Byte(4) == 1 && PackedName(5, length - 5) is { } slot ? new(true, slot, false, null) : null;
                }
                object? value = types[found] switch
                {
                    "FsmOwnerDefault" => Pool("fsmOwnerDefaultParams", pools.Owners),
                    "FsmGameObject" => Pool("fsmGameObjectParams", pools.Objects),
                    "FsmObject" => Pool("fsmObjectParams", objects),
                    "FsmString" => Pool("fsmStringParams", strings) is { Valid: true } s ? s : null,
                    "FsmEventTarget" => Pool("fsmEventTargetParams", pools.CheckTargets),
                    "FsmBool" => size == 0 ? Pool("fsmBoolParams", pools.Booleans) : PackedBool(),
                    "FsmInt" => size == 0 ? Pool("fsmIntParams", pools.Integers) : PackedInt(),
                    "FsmFloat" => Pool("fsmFloatParams", pools.Floats),
                    "FsmEnum" => Pool("fsmEnumParams", enums),
                    "FsmVar" => Pool("fsmVarParams", variables),
                    "FsmTemplateControl" => Pool("fsmTemplateControlParams", templates),
                    "FsmArray" => Pool("fsmArrayParams", prefabs),
                    "String" => Pool("stringParams", events),
                    // In compact action data the event operand is the complete
                    // name byte span; unlike FsmBool it has no trailing value.
                    "FsmEvent" => size == 0 ? Pool("stringParams", events) ??
                        // An empty compact event between adjacent byte-backed
                        // operands occupies the same offset as the next field.
                        (kind == "BoolTest" && Present("stringParams") && events.Count == 0 &&
                            Present("byteData") && found > from && found + 1 < end &&
                            (types[found - 1] is "FsmBool" or "FsmEvent") &&
                            (types[found + 1] is "FsmEvent" or "Boolean") &&
                            pools.Sizes[found - 1] is > 0 && pools.Sizes[found + 1] is > 0 &&
                            positions[found - 1] is int offset && offset == pos - pools.Sizes[found - 1] &&
                            positions[found + 1] == pos && pos <= pools.Bytes.Count - pools.Sizes[found + 1] ? "" : null) :
                        size is int length ? PackedName(0, length) : null,
                    "Boolean" => Pool("byteData", pools.Bytes, 1),
                    _ => null
                };
                if (value is not null) values.Add(field, value);

                // A separate Trextant fact; no ordinary Check reader sees a
                // newly inferred PlayerDataBoolTest event (including shrines).
                // For compact zero-width events require a neighboring complete
                // packed event in the same slice at this exact byte boundary.
                if (types[found] == "FsmEvent" && kind is "BoolTest" or "StringCompare" or "PlayerDataBoolTest" or
                    "GameObjectIsNull" or "NextFrameEvent" or "WaitForHeroInPosition" or "ReceivedDamage" or "IntCompare")
                {
                    bool PackedNeighbor(int index, bool preceding) =>
                        index >= from && index < end && types[index] == "FsmEvent" &&
                        pools.Sizes[index] is int count and > 0 and <= 512 &&
                        positions[index] is int start && start >= 0 && start <= pools.Bytes.Count - count &&
                        (preceding ? start + count == pos : start == pos) &&
                        pools.Bytes.Skip(start).Take(count).All(b => b is >= 32 and <= 126);
                    var compactBoundary = size == 0 && Present("byteData") &&
                        (PackedNeighbor(found - 1, true) || PackedNeighbor(found + 1, false));
                    var trackerEvent = size is > 0 ? value as string : compactBoundary
                        ? Present("stringParams") && events.Count == 0 ? "" : null
                        : Pool("stringParams", events);
                    if (trackerEvent is not null) values.Add("tracker:" + field, trackerEvent);
                }
            }
            // The supported setup fork has one serialized enum case and one
            // paired event. Only prove it when the whole slice has that shape.
            if (kind == "EnumSwitch" && end - from == 6 &&
                Present("arrayParamSizes") && Present("arrayParamTypes") && Present("fsmEnumParams") && Present("byteData") &&
                names[from] == "enumVariable" && types[from] == "FsmEnum" && pools.Sizes[from] == 0 &&
                positions[from] is int input && input >= 0 && input < enums.Count &&
                enums[input] is { Variable: true } selector &&
                OneElement(from + 1, "compareTo", "HutongGames.PlayMaker.FsmEnum") &&
                types[from + 2] == "FsmEnum" && pools.Sizes[from + 2] == 0 &&
                positions[from + 2] is int match && match >= 0 && match < enums.Count &&
                enums[match] is { Variable: false } option && option.EnumType == selector.EnumType &&
                OneElement(from + 3, "sendEvent", "HutongGames.PlayMaker.FsmEvent") &&
                types[from + 4] == "FsmEvent" && positions[from + 4] is int eventOffset && eventOffset >= 0 &&
                pools.Sizes[from + 4] is int eventLength and > 0 and <= 512 && eventOffset <= pools.Bytes.Count - eventLength &&
                names[from + 5] == "everyFrame" && types[from + 5] == "Boolean" && pools.Sizes[from + 5] == 1 &&
                positions[from + 5] is int flag && flag >= 0 && flag < pools.Bytes.Count && pools.Bytes[flag] == 0 &&
                pools.Bytes.Skip(eventOffset).Take(eventLength).All(b => b is >= 32 and <= 126))
                values.Add("trackerBranch", new TrackerEnumBranch(new string(
                    pools.Bytes.Skip(eventOffset).Take(eventLength).Select(b => (char)b!.Value).ToArray()), selector));

            bool OneElement(int index, string field, string elementType) =>
                names[index] == field && names[index + 1] == "" && types[index] == "Array" &&
                pools.Sizes[index] == 0 && positions[index] is int slot && slot >= 0 &&
                slot < arraySizes.Count && slot < arrayTypes.Count &&
                arraySizes[slot] == 1 && arrayTypes[slot] == elementType;

            if (kind == "CallMethodProper" && Present("fsmVarParams") && Present("arrayParamSizes") && Present("arrayParamTypes"))
            {
                var parameter = -1;
                for (var p = from; p < end; p++)
                    if (names[p] == "parameters") { if (parameter != -1) { parameter = -2; break; } parameter = p; }
                if (parameter >= 0 && parameter + 1 < end && types[parameter] == "Array" && pools.Sizes[parameter] == 0 &&
                    positions[parameter] is int array && array >= 0 && array < arraySizes.Count && array < arrayTypes.Count &&
                    arraySizes[array] == 1 && arrayTypes[array] == "HutongGames.PlayMaker.FsmVar" &&
                    names[parameter + 1] == "" && types[parameter + 1] == "FsmVar" && pools.Sizes[parameter + 1] == 0 &&
                    positions[parameter + 1] is int first && first >= 0 && first < variables.Count && variables[first] is bool argument)
                    values.Add("firstBool", argument);
            }
            result.Add(new(i, kind, values)
            {
                TrackerWrites = ReadTrackerWrites(kind, from, end, Present, names, types, positions, pools)
            });
        }
        return true;
    }
}
