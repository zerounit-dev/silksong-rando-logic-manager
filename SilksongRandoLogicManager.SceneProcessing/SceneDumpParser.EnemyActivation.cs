namespace Silksong_Rando_Logic_Manager.Services;

public sealed partial class SceneDumpParser
{
    private sealed record FsmValue<T>(bool Variable, string? Name, bool Exposed, T Value);
    private sealed record FsmOwner(bool UseOwner, FsmValue<SceneWorldReference>? Object);
    private sealed record FsmEventTarget(string Kind, FsmOwner Owner);
    private sealed record FsmToggle(FsmOwner Owner, bool Enable, int EnabledIndex);
    private sealed record FsmCounter(string Name, int Value);
    private sealed record FsmThreshold(string Name, int Value, string? Equal, string? Less, string? Greater);

    private sealed class ActivationState
    {
        public string Name = "";
        public bool Valid, TransitionsValid, EffectsValid = true;
        public List<string> Kinds = [];
        public Dictionary<string, string> Transitions = new(StringComparer.Ordinal);
        public CheckEdges? CheckTransitions;
        public bool ValidCheckActions;
        public IReadOnlyList<string?> CheckActionTypes = [];
        public List<(string? Variable, string Event)> NullEvents = [];
        public List<FsmToggle> Toggles = [];
        public HashSet<string> DirectObjectUses = new(StringComparer.Ordinal);
        public List<FsmOwner> RequireUnbound = [];
        public List<FsmOwner> MoveTargets = [];
        public List<(int Index, SceneLiteralString Field)> PlayerDataWrites = [];
        public string? DamageOutput;
        public string? HeavyDamageEvent, NextFrameEvent;
        public FsmCounter? Set, Add;
        public FsmThreshold? Compare;
    }

    private sealed class ActivationVariables
    {
        public FishingVariables? Fishing;
        public bool Valid;
        public List<FsmValue<SceneWorldReference>?> Objects = [];
        public List<FsmValue<int?>?> Integers = [];
        public List<FsmValue<string?>?> Strings = [];
        public PlacementDeclarations? PlacementObjects;
        public List<FsmValue<SceneWorldReference>?> CheckItems = [];
        public List<CheckEnum?> CheckEnums = [];
        public List<FsmValue<bool?>?> CheckBooleans = [];
        public HashSet<string> UnreadableCheckTables = new(StringComparer.Ordinal);
    }

    private sealed class ActivationPools
    {
        public WorldDataEvidence Shape = new();
        public List<FsmOwner?> Owners = [];
        public List<FsmValue<SceneWorldReference>?> Objects = [];
        public List<FsmValue<bool?>?> Booleans = [];
        public List<FsmValue<int?>?> Integers = [];
        public List<FsmValue<double?>?> Floats = [];
        public List<FsmEventTarget?> EventTargets = [];
        public List<CheckEventTarget?> CheckTargets = [];
        public List<int?> Bytes = [], Sizes = [];
        public List<bool> FleaOwners = [], FleaAmounts = [];
    }

    private FsmEventTarget? ReadActivationEventTarget(List<CheckEventTarget?>? check = null)
    {
        var shape = new WorldDataEvidence();
        string? kind = null;
        FsmOwner? owner = null;
        string? addressedFsm = null;
        bool excludeSelf = true, sendToChildren = true, nullComponent = false, noFsmName = false;
        var fields = WorldMembers(shape, property =>
        {
            switch (property)
            {
                case "$type": WorldType(shape, "HutongGames.PlayMaker.FsmEventTarget"); break;
                case "target": kind = WorldText(shape); break;
                case "gameObject": owner = ReadActivationOwner(); break;
                case "excludeSelf": excludeSelf = ReadActivationValue("FsmBool", WorldBoolean) is not { Variable: false, Value: false }; break;
                case "sendToChildren": sendToChildren = ReadActivationValue("FsmBool", WorldBoolean) is not { Variable: false, Value: false }; break;
                case "fsmComponent": nullComponent = ReadExplicitNull(shape); break;
                case "fsmName":
                    if (ReadActivationValue("FsmString", value => WorldText(value, allowEmpty: true))
                        is { Variable: false, Value: { } literal }) addressedFsm = literal;
                    noFsmName = addressedFsm == "";
                    break;
                default: shape.Invalid = true; WorldSkip(shape); break;
            }
        });
        check?.Add(!shape.Invalid && !shape.HasExportError && fields.Contains("$type") && owner is not null &&
            !excludeSelf && !sendToChildren && nullComponent &&
            (kind is "Self" or "GameObject" && noFsmName || kind == "GameObjectFSM" && addressedFsm is { Length: > 0 })
             ? new(kind!, owner, addressedFsm) : null);
        return !shape.Invalid && !shape.HasExportError && fields.Contains("$type") && kind is ("Self" or "GameObject") &&
            owner is not null && !excludeSelf && !sendToChildren && nullComponent && noFsmName ? new(kind, owner) : null;
    }

    private FsmValue<T>? ReadActivationValue<T>(string type, Func<WorldDataEvidence, T> read, Action<string?>? claimName = null,
        Action<T, bool>? observeFleaLiteral = null)
    {
        var shape = new WorldDataEvidence();
        string? name = null;
        bool? variable = null, exposed = null;
        T value = default!;
        string? wrapper = null;
        var flea = observeFleaLiteral is null ? null : new FleaFields("$type", "useVariable", "value");
        var expected = "HutongGames.PlayMaker." + type;
        var fields = WorldMembers(shape, property =>
        {
            flea?.Observe(property);
            switch (property)
            {
                case "$type":
                    wrapper = WorldText(shape);
                    if (wrapper != expected) shape.Invalid = true;
                    break;
                case "name": name = WorldText(shape, allowEmpty: true); claimName?.Invoke(name); break;
                case "useVariable": variable = WorldBoolean(shape); break;
                case "showInInspector": exposed = WorldBoolean(shape); break;
                case "value": value = read(shape); break;
                default: WorldSkip(shape); break;
            }
        });
        observeFleaLiteral?.Invoke(value, flea is { Invalid: false } && flea.Has("value") &&
            wrapper == expected && variable is false);
        return !shape.Invalid && !shape.HasExportError && fields.Contains("$type") && fields.Contains("value") &&
            variable.HasValue && name is not null ? new(variable.Value, name, exposed == true, value) : null;
    }

    private FsmOwner? ReadActivationOwner(Action<bool>? observeFleaOwner = null)
    {
        var shape = new WorldDataEvidence();
        string? option = null;
        FsmValue<SceneWorldReference>? target = null;
        string? wrapper = null;
        var flea = observeFleaOwner is null ? null : new FleaFields("$type", "ownerOption", "gameObject");
        bool literalNullFallback = false;
        var fields = WorldMembers(shape, property =>
        {
            flea?.Observe(property);
            switch (property)
            {
                case "$type":
                    wrapper = WorldText(shape);
                    if (wrapper != "HutongGames.PlayMaker.FsmOwnerDefault") shape.Invalid = true;
                    break;
                case "ownerOption": option = WorldText(shape); break;
                case "gameObject":
                    target = ReadActivationValue("FsmGameObject", ParseWorldReference, observeFleaLiteral:
                        flea is null ? null : (reference, literal) => literalNullFallback = literal && reference.IsNull);
                    break;
                default: WorldSkip(shape); break;
            }
        });
        observeFleaOwner?.Invoke(flea is { Invalid: false } && wrapper == "HutongGames.PlayMaker.FsmOwnerDefault" &&
            option == "UseOwner" && literalNullFallback);
        return !shape.Invalid && !shape.HasExportError && fields.Contains("$type") && target is not null &&
            option is "UseOwner" or "SpecifyGameObject" ? new(option == "UseOwner", target) : null;
    }

    private ActivationVariables ReadActivationVariables(FleaRescuePath? flea, bool readFishing)
    {
        var shape = new WorldDataEvidence();
        var result = new ActivationVariables();
        var placementTable = placement is null ? null : new PlacementDeclarations();
        HashSet<string>? checkTables = checkFsms is null ? null : new(StringComparer.Ordinal);
        bool declaredObjects = false, validPlacementWrapper = false, seenWrapper = false;
        var fishing = readFishing ? new FishingVariables() : null;
        var fields = WorldMembers(shape, property =>
        {
            if (checkTables is not null && property is ("intVariables" or "stringVariables" or "objectVariables" or "enumVariables" or "boolVariables") &&
                (!checkTables.Add(property) || json.Peek() != '['))
                result.UnreadableCheckTables.Add(property);
            switch (property)
            {
                case "$type":
                    var wrapper = WorldText(shape);
                    flea?.ObserveVariableWrapper(wrapper);
                    if (wrapper != "HutongGames.PlayMaker.FsmVariables") shape.Invalid = true;
                    validPlacementWrapper = !seenWrapper && wrapper == "HutongGames.PlayMaker.FsmVariables";
                    seenWrapper = true;
                    break;
                case "gameObjectVariables":
                    if (placementTable is null) result.Objects = WorldValues(shape, () => ReadActivationValue("FsmGameObject", ParseWorldReference));
                    else
                    {
                        placementTable.Invalid |= declaredObjects || json.Peek() != '[';
                        declaredObjects = true;
                        result.Objects = WorldValues(shape, () =>
                        {
                            var names = new List<string?>();
                            var value = ReadActivationValue("FsmGameObject", ParseWorldReference, names.Add);
                            placementTable.Add(names, value);
                            fishing?.Region.Observe(names, value);
                            return value;
                        });
                    }
                    break;
                case "floatVariables" when fishing is not null:
                    fishing.FloatsInvalid |= fishing.HasFloats || json.Peek() != '[';
                    fishing.HasFloats = true;
                    WorldArray(new WorldDataEvidence(), () =>
                    {
                        var names = new List<string?>();
                        var value = ReadActivationValue("FsmFloat", WorldNumber, names.Add);
                        fishing.MinX.Observe(names, value);
                        fishing.MaxX.Observe(names, value);
                        fishing.Y.Observe(names, value);
                    });
                    break;
                case "intVariables": result.Integers = WorldValues(shape, () => ReadActivationValue("FsmInt", WorldInteger)); break;
                case "stringVariables": result.Strings = WorldValues(shape, () =>
                    ReadActivationValue("FsmString", value => WorldText(value, allowEmpty: true))); break;
                case "objectVariables" when flea is not null: ReadFleaDeclarations(flea, checkFsms is null ? null : result.CheckItems); break;
                case "enumVariables" when checkFsms is not null:
                    result.CheckEnums = WorldValues(new WorldDataEvidence(), ReadCheckEnum); break;
                case "boolVariables" when checkFsms is not null:
                    result.CheckBooleans = WorldValues(new WorldDataEvidence(), () => ReadActivationValue("FsmBool", WorldBoolean)); break;
                case "error" when flea is not null: flea.Invalid = true; json.SkipValue(); break;
                default: json.SkipValue(); break;
            }
        });
        result.Valid = !shape.Invalid && !shape.HasExportError && fields.Contains("$type") &&
            fields.Contains("gameObjectVariables") && fields.Contains("intVariables");
        if (checkTables is not null && (!validPlacementWrapper || fields.Contains("error")))
            result.UnreadableCheckTables.UnionWith(checkTables);
        if (placementTable is not null)
        {
            placementTable.Invalid |= !validPlacementWrapper || !declaredObjects || fields.Contains("error");
            result.PlacementObjects = placementTable;
            if (fishing is not null && validPlacementWrapper && !fields.Contains("error"))
            {
                fishing.RegionInvalid = placementTable.Invalid;
                result.Fishing = fishing;
            }
        }
        return result;
    }

    private bool ReadActivationPool(string property, ActivationPools pools, bool readFlea)
    {
        switch (property)
        {
            case "fsmOwnerDefaultParams":
                pools.FleaOwners.Clear();
                pools.Owners = WorldValues(pools.Shape, () => ReadActivationOwner(readFlea ? pools.FleaOwners.Add : null));
                break;
            case "fsmGameObjectParams": pools.Objects = WorldValues(pools.Shape, () => ReadActivationValue("FsmGameObject", ParseWorldReference)); break;
            case "fsmBoolParams": pools.Booleans = WorldValues(pools.Shape, () => ReadActivationValue("FsmBool", WorldBoolean)); break;
            case "fsmIntParams":
                pools.FleaAmounts.Clear();
                pools.Integers = WorldValues(pools.Shape, () => ReadActivationValue("FsmInt", WorldInteger,
                    observeFleaLiteral: readFlea ? (value, literal) => pools.FleaAmounts.Add(literal && value == 1) : null));
                break;
            case "fsmFloatParams": pools.Floats = WorldValues(pools.Shape, () => ReadActivationValue("FsmFloat", WorldNumber)); break;
            case "fsmEventTargetParams":
                pools.CheckTargets.Clear();
                pools.EventTargets = WorldValues(pools.Shape, () => ReadActivationEventTarget(readFlea ? pools.CheckTargets : null));
                break;
            case "byteData": pools.Bytes = WorldValues(pools.Shape, () => WorldIndex(pools.Shape)); break;
            case "paramByteDataSize": pools.Sizes = WorldValues(pools.Shape, () => WorldIndex(pools.Shape)); break;
            default: return false;
        }
        return true;
    }

    private Dictionary<string, string>? ReadActivationTransitions(ActivationState state, FleaTouchTransition? touch = null,
        bool projectPlacement = false)
    {
        var shape = new WorldDataEvidence();
        var hasEmptyDestination = false;
        var checkEdges = checkFsms is null ? null : new CheckEdges { Unknown = json.Peek() != '[' || state.CheckTransitions is not null };
        if (touch is not null) touch.Invalid |= json.Peek() != '[';
        WorldArray(shape, () =>
        {
            var entry = touch is null ? shape : new WorldDataEvidence();
            int eventWrappers = 0;
            var fleaEdge = touch is null ? null : new FleaFields("$type", "toState");
            var fleaEvent = touch is null ? null : new FleaFields("$type", "name");
            string? transitionType = null;
            var fleaEventType = new FleaIdentity();
            var fleaEventName = new FleaIdentity();
            string? eventName = null, target = null;
            List<string?>? checkNames = checkEdges is null ? null : [];
            var fields = WorldMembers(entry, property =>
            {
                fleaEdge?.Observe(property);
                switch (property)
                {
                    case "$type":
                        transitionType = WorldText(entry);
                        if (transitionType != "HutongGames.PlayMaker.FsmTransition") entry.Invalid = true;
                        break;
                    case "toState":
                        target = WorldText(entry, allowEmpty: projectPlacement);
                        if (projectPlacement)
                        {
                            hasEmptyDestination |= target == "";
                            if (target is { Length: > 0 } && string.IsNullOrWhiteSpace(target)) entry.Invalid = true;
                        }
                        break;
                    case "fsmEvent":
                        eventWrappers++;
                        var wrapper = WorldMembers(entry, field =>
                        {
                            fleaEvent?.Observe(field);
                            if (field == "$type")
                            {
                                var eventType = WorldText(entry);
                                fleaEventType.Observe(eventType, "HutongGames.PlayMaker.FsmEvent");
                                if (eventType != "HutongGames.PlayMaker.FsmEvent") entry.Invalid = true;
                            }
                            else if (field == "name")
                            {
                                eventName = WorldText(entry);
                                fleaEventName.Observe(eventName, FleaTouchEvent);
                                checkNames?.Add(eventName);
                            }
                            else WorldSkip(entry);
                        });
                        if (!wrapper.Contains("name")) checkNames?.Add(null);
                        if (!wrapper.Contains("$type")) entry.Invalid = true;
                        break;
                    default: WorldSkip(entry); break;
                }
            });
            if (checkEdges is not null)
            {
                var names = checkNames!;
                checkEdges.Unknown |= names.Count == 0 || names.Any(n => !ReadableIdentity(n));
                bool validEdge = names.Count == 1 && eventWrappers == 1 && !entry.Invalid && !entry.HasExportError &&
                    transitionType == "HutongGames.PlayMaker.FsmTransition" && fleaEdge is { Invalid: false } &&
                    fleaEvent is { Invalid: false } && fleaEventType.Exact && !string.IsNullOrWhiteSpace(target) && !IsMissingEvidence(target);
                foreach (var name in names.OfType<string>().Where(ReadableIdentity))
                    checkEdges.Add(name, validEdge ? target : null);
            }
            if (!fields.Contains("$type") || eventName is null || target is null || !state.Transitions.TryAdd(eventName, target))
                entry.Invalid = true;
            if (touch is not null)
            {
                // Unknown event identity can hide another TOUCH. Once an event
                // is definitely different, its destination/metadata is irrelevant.
                var identified = eventWrappers == 1 && fleaEvent is { Invalid: false } && fleaEventType.Exact;
                var claim = fleaEventName.Matched ? FleaClaim.Matching :
                    identified && fleaEventName.Claim == FleaClaim.Different ? FleaClaim.Different : FleaClaim.Possible;
                touch.Events.Observe(claim, identified && fleaEventName.Exact && fleaEdge is { Invalid: false } &&
                    transitionType == "HutongGames.PlayMaker.FsmTransition" && target == FleaRewardState);
            }
            shape.Invalid |= entry.Invalid;
            shape.HasExportError |= entry.HasExportError;
        });
        if (checkEdges is not null) state.CheckTransitions = checkEdges;
        var validShape = !shape.Invalid && !shape.HasExportError;
        state.TransitionsValid = validShape && !hasEmptyDestination;
        if (!projectPlacement || !validShape) return null;

        // Count all event claims in the existing map before omitting empty
        // destinations. An empty claim cannot supply an edge or hide a duplicate.
        return hasEmptyDestination
            ? state.Transitions.Where(edge => edge.Value.Length != 0).ToDictionary(edge => edge.Key, edge => edge.Value, StringComparer.Ordinal)
            : state.Transitions;
    }

    private static void DecodeActivationActions(ActivationState state, ActivationPools pools, HashSet<string> fields,
        List<string?> actions, List<bool?> enabled, List<int?> starts, List<string?> names, List<string?> types,
        List<int?> positions, List<SceneLiteralString> strings, List<string?> events)
    {
        if (pools.Shape.Invalid || pools.Shape.HasExportError ||
            !new[] { "$type", "actionNames", "actionEnabled", "actionStartIndex", "paramName", "paramDataType", "paramDataPos",
                "paramByteDataSize", "byteData", "stringParams" }.All(fields.Contains) ||
            actions.Count != enabled.Count || actions.Count != starts.Count || names.Count != types.Count ||
            names.Count != positions.Count || names.Count != pools.Sizes.Count ||
            starts.Count > 0 && starts[0] != 0 ||
            starts.Any(start => start is null || start < 0 || start > names.Count) ||
            starts.Zip(starts.Skip(1)).Any(pair => pair.First > pair.Second)) return;
        state.DirectObjectUses.UnionWith(pools.Objects.Where(value => value is { Variable: true, Name.Length: > 0 }).Select(value => value!.Name!));
        for (var i = 0; i < actions.Count; i++)
        {
            if (enabled[i] is null || actions[i] is not { Length: > 0 } name) return;
            if (enabled[i] is false) continue;
            const string prefix = "HutongGames.PlayMaker.Actions.";
            var kind = name.StartsWith(prefix, StringComparison.Ordinal) ? name[prefix.Length..] : name;
            state.Kinds.Add(kind);
            var start = starts[i]!.Value;
            var end = i + 1 < starts.Count ? starts[i + 1]!.Value : names.Count;

            int Param(string key, string type, int count, int size = 0)
            {
                var found = -1;
                for (var j = start; j < end; j++)
                {
                    if (names[j] != key) continue;
                    if (found >= 0 || types[j] != type || pools.Sizes[j] != size || positions[j] is not int index ||
                        index < 0 || index >= count) return -1;
                    found = index;
                }
                return found;
            }
            T? Value<T>(string key, string type, List<T?> values) where T : class =>
                Param(key, type, values.Count) is var index && index >= 0 ? values[index] : null;
            bool ByteFalse(string key) => Param(key, "Boolean", pools.Bytes.Count, 1) is var index && index >= 0 && pools.Bytes[index] == 0;
            string? Event(string key) => Value(key, "FsmEvent", events);
            FsmOwner? Owner(string key) => Value(key, "FsmOwnerDefault", pools.Owners);
            FsmValue<int?>? Int(string key) => Value(key, "FsmInt", pools.Integers);
            SceneLiteralString? Text(string key) =>
                Param(key, "FsmString", strings.Count) is var index && index >= 0 ? strings[index] : null;
            FsmValue<SceneWorldReference>? Object(string key) => Value(key, "FsmGameObject", pools.Objects);
            FsmEventTarget? EventTarget() => Value("eventTarget", "FsmEventTarget", pools.EventTargets);
            bool IgnoredOutput(string key) => Object(key) is { Name: "", Value.IsNull: true };
            bool ObjectMessageDelivery() =>
                Param("delivery", "Enum", Math.Max(0, pools.Bytes.Count - 3), 4) is var index && index >= 0 &&
                pools.Bytes[index] is >= 0 and <= 2 && pools.Bytes[index + 1] == 0 && pools.Bytes[index + 2] == 0 && pools.Bytes[index + 3] == 0;

            switch (kind)
            {
                case "ActivateGameObject":
                    if (end - start != 5 || Owner("gameObject") is not { } owner ||
                        Value("activate", "FsmBool", pools.Booleans) is not { Variable: false, Value: bool enable } ||
                        Value("recursive", "FsmBool", pools.Booleans) is not { Variable: false, Value: false } ||
                        !ByteFalse("resetOnExit") || !ByteFalse("everyFrame")) return;
                    state.Toggles.Add(new(owner, enable, state.Kinds.Count - 1));
                    break;
                case "ReceivedDamage" when Owner("Target") is { UseOwner: true } &&
                    Event("sendEventHeavy") is { Length: > 0 } heavy && Object("storeGameObject") is { } output:
                    state.HeavyDamageEvent = heavy;
                    state.DamageOutput = output.Variable ? output.Name : null;
                    break;
                case "GameObjectIsNull" when state.Kinds.Count == 1 && ByteFalse("everyFrame") &&
                    Value("gameObject", "FsmGameObject", pools.Objects) is { Value.IsNull: true } input &&
                    Event("isNull") is { Length: > 0 } whenNull:
                    state.NullEvents.Add((input.Variable ? input.Name : null, whenNull));
                    break;
                case "CheckAlertRangeByName":
                    // Only the fallback after the synchronous first-action null event is supported.
                    state.EffectsValid &= EventTarget() is { Kind: "Self", Owner.UseOwner: true } &&
                        Text("sendEvent") is { Valid: true, Value.Length: > 0 } &&
                        Text("outOfRangeEvent") is { Valid: true, Value.Length: > 0 } && ByteFalse("everyFrame");
                    break;
                case "SendEventByName":
                    // Only proven unbound single-object delivery can be ignored. A self, broadcast,
                    // nonnull or indeterminate receiver can divert this FSM or call back into it.
                    if (EventTarget() is { Kind: "GameObject", Owner: { UseOwner: false } receiver } &&
                        Text("sendEvent") is { Valid: true, Value.Length: > 0 } &&
                        Value("delay", "FsmFloat", pools.Floats) is { Variable: false, Value: 0 } && ByteFalse("everyFrame"))
                        state.RequireUnbound.Add(receiver);
                    else state.EffectsValid = false;
                    break;
                case "SendMessage":
                    if (ObjectMessageDelivery() && Owner("gameObject") is { UseOwner: false } messageOwner)
                        state.RequireUnbound.Add(messageOwner);
                    else state.EffectsValid = false;
                    break;
                case "FadeNestedFadeGroup":
                    if (Owner("Target") is { UseOwner: false } fadeOwner) state.RequireUnbound.Add(fadeOwner);
                    else state.EffectsValid = false;
                    break;
                case "PlayAudioEvent":
                    state.EffectsValid &= IgnoredOutput("SpawnedPlayerRef");
                    break;
                case "SpawnObjectFromGlobalPool":
                    state.EffectsValid &= IgnoredOutput("storeObject");
                    break;
                case "SetBoolValue":
                    state.EffectsValid &= Value("boolVariable", "FsmBool", pools.Booleans) is not null &&
                        Value("boolValue", "FsmBool", pools.Booleans) is { Variable: false } && ByteFalse("everyFrame");
                    break;
                case "SetPositionToObject":
                    if (Owner("gameObject") is { UseOwner: false } moving && ByteFalse("everyFrame"))
                        state.MoveTargets.Add(moving);
                    else state.EffectsValid = false;
                    break;
                case "SetPlayerDataBool":
                    if (Text("boolName") is { } field) state.PlayerDataWrites.Add((state.Kinds.Count - 1, field));
                    else state.PlayerDataWrites.Add((state.Kinds.Count - 1, new(null, false, null, false)));
                    break;
                case "SetIntValue" when ByteFalse("everyFrame") && Int("intVariable") is { Variable: true, Name.Length: > 0 } counter &&
                    Int("intValue") is { Variable: false, Value: int initial }:
                    state.Set = new(counter.Name!, initial);
                    break;
                case "NextFrameEvent" when Event("sendEvent") is { Length: > 0 } next:
                    state.NextFrameEvent = next;
                    break;
                case "IntAdd" when state.Add is null && ByteFalse("everyFrame") &&
                    Int("intVariable") is { Variable: true, Name.Length: > 0 } incremented &&
                    Int("add") is { Variable: false, Value: int amount }:
                    state.Add = new(incremented.Name!, amount);
                    break;
                case "IntCompare" when state.Add is not null && ByteFalse("everyFrame") &&
                    Int("integer1") is { Variable: true, Name.Length: > 0 } compared &&
                    Int("integer2") is { Variable: false, Value: int threshold }:
                    state.Compare = new(compared.Name!, threshold, Event("equal"), Event("lessThan"), Event("greaterThan"));
                    break;
            }
        }
        state.Valid = true;
    }

    // Narrow damage/break recognizer. Start at the observed damage listener, not an assumed initial
    // route or an arbitrary event edge. Prove the null-gate, deterministic counter branch and
    // two finite finishing states; the rest of the FSM is never executed or sent to review.
    private static IReadOnlyList<SceneFsmBreakActivation> DecodeBreakPath(string activeState, List<ActivationState> states, ActivationVariables vars)
    {
        if (!vars.Valid || !states.Any(s => s.Toggles.Any(t => t.Enable)) ||
            states.Select(s => s.Name).Distinct(StringComparer.Ordinal).Count() != states.Count) return [];
        var byName = states.ToDictionary(s => s.Name, StringComparer.Ordinal);
        ActivationState? Next(ActivationState source, string? evt) =>
            evt is not null && source.TransitionsValid && source.Transitions.TryGetValue(evt, out var target) &&
            byName.GetValueOrDefault(target) is { Valid: true, TransitionsValid: true } destination ? destination : null;

        FsmValue<SceneWorldReference>? Definition(string? name) =>
            vars.Objects.Where(v => v is { Variable: true } && v.Name == name).Take(2).ToArray() is [var definition] ? definition : null;

        if (byName.GetValueOrDefault(activeState) is not { Valid: true } listener ||
            !listener.Kinds.SequenceEqual(["ReceivedDamage"]) ||
            Next(listener, listener.HeavyDamageEvent) is not { } gate ||
            !(gate.Kinds.SequenceEqual(["GameObjectIsNull"]) || gate.Kinds.SequenceEqual(["GameObjectIsNull", "CheckAlertRangeByName"])) ||
            gate.NullEvents is not [{ } nullRule] ||
            nullRule.Variable is { } variable && (variable.Length == 0 || Definition(variable) is not { Value.IsNull: true } ||
                variable == listener.DamageOutput) ||
            Next(gate, nullRule.Event) is not { Set: { } set } setter || !setter.Kinds.SequenceEqual(["SetIntValue"]) ||
            Next(setter, "FINISHED") is not { } hit || hit.Kinds.Count(k => k == "NextFrameEvent") != 1 ||
            hit.Kinds.Any(k => k is not ("PlayAudioEvent" or "SendEventByName" or "DoCameraShake" or "Tk2dPlayFrame" or
                "SetPositionToObject" or "PlayParticleEmitterChildren" or "SendMessage" or "NextFrameEvent")) ||
            Next(hit, hit.NextFrameEvent) is not { Add: { } add, Compare: { } compare } count ||
            !count.Kinds.SequenceEqual(["SpawnObjectFromGlobalPool", "IntAdd", "IntCompare", "PlayRandomAudioClipTableV2"]) ||
            add.Name != set.Name || compare.Name != set.Name ||
            vars.Integers.Count(v => v is { Variable: true } && v.Name == set.Name) != 1) return [];

        var result = (long)set.Value + add.Value;
        if (result is < int.MinValue or > int.MaxValue) return [];
        var eventName = result == compare.Value ? compare.Equal : result < compare.Value ? compare.Less : compare.Greater;
        if (Next(count, eventName) is not { } pause || !FiniteFinish(pause) ||
            Next(pause, "FINISHED") is not { } breaking || !FiniteFinish(breaking) ||
            Next(breaking, "FINISHED") is not { } broken ||
            new[] { listener, gate, setter, hit, count, pause, breaking, broken }.Distinct().Count() != 8) return [];

        // ReceiveDamage is the only admitted named GameObject write after the observed state.
        // Audio/pool outputs must be unused, and targeted effects must start unbound and
        // remain unbound after this write. Neither the check nor this proof executes callbacks.
        var path = new[] { listener, gate, setter, hit, count, pause, breaking };
        if (path.Any(state => !state.EffectsValid || state.RequireUnbound.Any(owner =>
            Binding(owner, false) is not { IsNull: true } || NamedDamageOutput(owner)))) return [];

        List<SceneWorldReference> disables = [];
        foreach (var toggle in pause.Toggles.Concat(breaking.Toggles).Concat(broken.Toggles).Where(t => !t.Enable))
        {
            if (toggle.Owner.UseOwner || NamedDamageOutput(toggle.Owner) || Binding(toggle.Owner, false) is not { } reference) return [];
            if (!reference.IsNull) disables.Add(reference);
        }
        // A variable-backed input must be an agreeing exposed binding, not an arbitrary
        // nonnull live value. Reject references to that variable as a direct GameObject
        // parameter (including possible writers) anywhere in this FSM.
        List<SceneWorldReference> moves = [];
        if (!ResolveEffects(path.SelectMany(s => s.MoveTargets), moves)) return [];
        List<SceneFsmBreakActivation> proofs = [];
        foreach (var toggle in broken.Toggles.Where(t => t.Enable && !t.Owner.UseOwner))
        {
            if (NamedDamageOutput(toggle.Owner) || Binding(toggle.Owner, true) is not { IsNull: false } target ||
                broken.Kinds.Take(toggle.EnabledIndex).Any(k => k is not ("SetPlayerDataBool" or "SetCollider" or "ActivateGameObject")) ||
                broken.PlayerDataWrites.Any(write => write.Index < toggle.EnabledIndex && !BlankField(write.Field))) continue;
            List<SceneWorldReference> visualEnables = [];
            var priorEnables = pause.Toggles.Concat(breaking.Toggles)
                .Concat(broken.Toggles.Where(t => t.EnabledIndex < toggle.EnabledIndex)).Where(t => t.Enable);
            if (!ResolveEffects(priorEnables.Select(t => t.Owner), visualEnables)) continue;
            proofs.Add(new(target, disables.ToArray(), moves.ToArray(), visualEnables.ToArray()));
        }
        return proofs;

        bool NamedDamageOutput(FsmOwner owner) => listener.DamageOutput is { Length: > 0 } output &&
            owner.Object is { Variable: true } input && input.Name == output;

        bool ResolveEffects(IEnumerable<FsmOwner> owners, List<SceneWorldReference> references)
        {
            foreach (var owner in owners)
            {
                if (owner.UseOwner || NamedDamageOutput(owner) || Binding(owner, false) is not { } reference) return false;
                if (!reference.IsNull) references.Add(reference);
            }
            return true;
        }

        bool BlankField(SceneLiteralString field) => field.Value == "" && (field.Valid ||
            field.IsVariable && field.VariableName is { Length: > 0 } name &&
            vars.Strings.Where(v => v is { Variable: true } && v.Name == name).Take(2).ToArray() is [{ Value: "" }]);

        SceneWorldReference? Binding(FsmOwner owner, bool positive)
        {
            if (owner.Object is not { } input) return null;
            if (!input.Variable) return input.Value;
            if (string.IsNullOrEmpty(input.Name) || Definition(input.Name) is not { } definition || input.Value != definition.Value ||
                positive && (!input.Exposed || !definition.Exposed || states.Any(s => !s.Valid || s.DirectObjectUses.Contains(input.Name))))
                return null;
            return definition.Value;
        }

        static bool FiniteFinish(ActivationState state) => state.Transitions.Count == 1 && state.Kinds.All(k =>
            k is "ActivateGameObject" or "SetPolygonCollider" or "PlayRandomAudioClipTableV2" or "PlayAudioEvent" or
                "FadeNestedFadeGroup" or "SendEventByName" or "PlayParticleEmitterChildren" or "SetBoolValue" or "SendMessage" or "DoCameraShake");
    }
}

internal sealed record SceneFsmBreakActivation(SceneWorldReference Target,
    IReadOnlyList<SceneWorldReference> DisabledAlongPath, IReadOnlyList<SceneWorldReference> MovedAlongPath,
    IReadOnlyList<SceneWorldReference> EnabledBeforeTarget);
