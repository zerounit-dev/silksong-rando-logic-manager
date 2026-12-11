namespace Silksong_Rando_Logic_Manager.Services;

public sealed partial class SceneDumpParser
{
    // Only requested by the client workbench. These facts never leave this parser
    // instance; review retains the proven points, not an action graph.
    private Dictionary<SceneDumpComponent, PlacementFsm>? placement;
    private PlacementIdentityEvidence? placementIdentities;

    private sealed class PlacementIdentityEvidence
    {
        public Dictionary<int, int> CaptureClaims { get; } = [];
        public Dictionary<Guid, PlacementObjectShape> Objects { get; } = [];
        public Dictionary<SceneDumpComponent, PlacementFsmClaims> Fsms { get; } = new(ReferenceEqualityComparer.Instance);
    }
    private sealed record PlacementObjectShape(bool Structural, bool Point);
    private sealed record PlacementFsmClaims(List<string?> Names, bool Unknown);

    private sealed class PlacementDeclarations
    {
        private readonly Dictionary<string, FsmValue<SceneWorldReference>?> claims = new(StringComparer.Ordinal);
        public bool Invalid { get; set; }
        public void Add(List<string?> names, FsmValue<SceneWorldReference>? usable)
        {
            // A malformed but named entry still occupies its name. An unnamed
            // malformed participant cannot rule out an alias for any declaration.
            Invalid |= names.Count == 0 || names.Any(string.IsNullOrWhiteSpace);
            foreach (var name in names.OfType<string>())
                if (!claims.TryAdd(name, names.Count == 1 && usable is { Variable: true } ? usable : null))
                    claims[name] = null;
        }
        public FsmValue<SceneWorldReference>? Find(string? name) =>
            !Invalid && name is { Length: > 0 } ? claims.GetValueOrDefault(name) : null;
    }

    private sealed record PlacementFsm(string Name, string Start, Dictionary<string, string> Global,
        List<PlacementState> States, PlacementDeclarations? Objects)
    {
        public PlacementState? State(string? name) => States.Find(s => s.Name == name);
        public FsmValue<SceneWorldReference>? Declared(string? variable) => Objects?.Find(variable);
        public bool HasObjectSlots(params string[] variables) => variables.All(variable => Declared(variable) is not null);

        // Structural reachability only. We do not execute a transition or evaluate
        // conditions; the recognizers separately prove the required event producers.
        public IEnumerable<PlacementState> Reachable()
        {
            if (State(Start) is null) yield break;
            var remaining = new Stack<string>();
            remaining.Push(Start);
            foreach (var target in Global.Values) remaining.Push(target);
            var visited = new HashSet<string>(StringComparer.Ordinal);
            while (remaining.TryPop(out var name))
            {
                if (!visited.Add(name) || State(name) is not { } state) continue;
                yield return state;
                foreach (var target in state.Transitions.Values) remaining.Push(target);
            }
        }
    }

    private sealed record PlacementState(string Name, Dictionary<string, string> Transitions, PlacementAction[] Actions)
    {
        public PlacementAction? At(int index) => Actions.FirstOrDefault(a => a.Order == index);
        public bool EndsAt(int index) => At(index)?.Kind == "End";
        public PlacementState? Next(PlacementFsm fsm, string? @event) =>
            @event is { Length: > 0 } ? fsm.State(Transitions.GetValueOrDefault(@event)) : null;
    }

    private sealed record PlacementAction(int Order, string Kind)
    {
        public FsmOwner? Owner { get; init; }
        public FsmValue<SceneWorldReference>? Input { get; init; }
        public string? Output { get; init; }
        public string? Fsm { get; init; }
        public string? Variable { get; init; }
        public string? Event { get; init; }
        public string? OtherEvent { get; init; }
        public string? OuterEvent { get; init; }
        public string? Lookup { get; init; }
        public string? Vector { get; init; }
        public string? X { get; init; }
        public string? Y { get; init; }
        public bool? Local { get; init; }
        public bool Valid { get; init; }
        public string[] ObjectMentions { get; init; } = [];
        public bool UnreadableObjectWrite { get; init; }
    }

    private bool ReadPlacementVector(WorldDataEvidence shape, bool three)
    {
        var xyz = new WorldDataEvidence();
        double? x = null, y = null, z = null;
        WorldMembers(xyz, property =>
        {
            switch (property)
            {
                case "x": x = WorldNumber(xyz); break;
                case "y": y = WorldNumber(xyz); break;
                case "z" when three: z = WorldNumber(xyz); break;
                default: xyz.Invalid = true; WorldSkip(xyz); break;
            }
        });
        if (xyz.Invalid || xyz.HasExportError || x is null || y is null || three && z is null) shape.Invalid = true;
        return x == 0 && y == 0 && (!three || z == 0);
    }

    private static string? ObjectVariable(FsmValue<SceneWorldReference>? value) =>
        value is { Variable: true, Name.Length: > 0, Value.Valid: true } ? value.Name : null;
    private static string? OwnerVariable(FsmOwner? value) => value is { UseOwner: false } ? ObjectVariable(value.Object) : null;
    private static bool LiteralNull(FsmValue<SceneWorldReference>? value) =>
        value is { Variable: false, Name: "", Value: { IsNull: true, Valid: true } };

    private static void DecodePlacementActions(List<PlacementAction> result, ActivationPools pools, HashSet<string> badPools,
        List<string?> actions, List<bool?> enabled, List<int?> starts,
        List<string?> names, List<string?> types, List<int?> positions, List<SceneLiteralString> strings, List<string?> events,
        List<FsmValue<bool>?> vectors, List<FsmValue<bool>?> vectors3, List<int?> arraySizes, List<string?> arrayTypes)
    {
        if (actions.Count != enabled.Count || actions.Count != starts.Count ||
            starts.Count > 0 && starts[0] != 0 || names.Count != types.Count || names.Count != positions.Count ||
            names.Count != pools.Sizes.Count || enabled.Any(v => v is null) ||
            starts.Any(v => v is null || v < 0 || v > names.Count) ||
            starts.Zip(starts.Skip(1)).Any(v => v.First > v.Second)) return;

        var order = -1;
        for (var i = 0; i < actions.Count; i++)
        {
            if (enabled[i] is not true) continue;
            order++;
            const string prefix = "HutongGames.PlayMaker.Actions.";
            var full = actions[i] ?? "";
            var kind = full.StartsWith(prefix, StringComparison.Ordinal) ? full[prefix.Length..]
                : full == "CheckAlertRangeByName" ? full : "";
            var begin = starts[i]!.Value;
            var end = i + 1 < starts.Count ? starts[i + 1]!.Value : names.Count;
            var a = new PlacementAction(order, kind);

            int Find(string field)
            {
                var found = -1;
                for (var j = begin; j < end; j++)
                    if (names[j] == field) { if (found != -1) return -2; found = j; }
                return found;
            }

            int Index(int j, string type, int count, int size = 0)
            {
                var pool = type switch
                {
                    "FsmOwnerDefault" => "fsmOwnerDefaultParams", "FsmGameObject" => "fsmGameObjectParams",
                    "FsmEventTarget" => "fsmEventTargetParams", "FsmBool" => "fsmBoolParams",
                    "FsmFloat" => "fsmFloatParams", "FsmString" => "fsmStringParams",
                    "FsmVector2" => "fsmVector2Params", "FsmVector3" => "fsmVector3Params",
                    "String" or "FsmEvent" => "stringParams", "Boolean" or "Enum" => "byteData",
                    "Array" => "arrayParamSizes", _ => ""
                };
                return !badPools.Contains(pool) && j >= begin && j < end && types[j] == type &&
                    pools.Sizes[j] == size && positions[j] is int p && p >= 0 && p <= count - Math.Max(1, size) ? p : -1;
            }
            T? Value<T>(string field, string type, IReadOnlyList<T?> values) where T : class =>
                Index(Find(field), type, values.Count) is var p && p >= 0 ? values[p] : null;
            FsmOwner? Owner(string field = "gameObject") => Value(field, "FsmOwnerDefault", pools.Owners);
            FsmValue<SceneWorldReference>? Obj(string field) => Value(field, "FsmGameObject", pools.Objects);
            string? Var(string field) => ObjectVariable(Obj(field));
            string? Literal(string field) => Value(field, "FsmString", strings) is { Valid: true, IsVariable: false } s ? s.Value : null;
            string? Text(string field) => Literal(field) is { Length: > 0 } value ? value : null;
            string? Event(string field) => Value(field, "FsmEvent", events);
            bool ByteFalse(string field) => Index(Find(field), "Boolean", pools.Bytes.Count, 1) is var p && p >= 0 && pools.Bytes[p] == 0;
            bool BoolFalse(string field) => Value(field, "FsmBool", pools.Booleans) is { Variable: false, Value: false };
            bool Zero(string field) => Value(field, "FsmFloat", pools.Floats) is { Variable: false, Value: 0 };
            string? FloatVar(string field) => Value(field, "FsmFloat", pools.Floats) is { Variable: true, Name.Length: > 0 } f ? f.Name : null;
            bool FloatOutput(string field) => Value(field, "FsmFloat", pools.Floats) is { Variable: true };
            string? Vector(string field) => Value(field, "FsmVector2", vectors) is { Variable: true, Name.Length: > 0 } v ? v.Name : null;
            bool Unbound3(string field) => Value(field, "FsmVector3", vectors3) is { Variable: true, Name: "", Value: true };
            bool? Local(string field)
            {
                var p = Index(Find(field), "Enum", pools.Bytes.Count, 4);
                return p >= 0 && pools.Bytes[p + 1] == 0 && pools.Bytes[p + 2] == 0 && pools.Bytes[p + 3] == 0
                    ? pools.Bytes[p] switch { 0 => false, 1 => true, _ => null } : null;
            }
            string? RandomFinish()
            {
                var e = Find("events"); var w = Find("weights");
                var ei = Index(e, "Array", arraySizes.Count); var wi = Index(w, "Array", arraySizes.Count);
                if (badPools.Contains("arrayParamTypes") || ei < 0 || wi < 0 || ei >= arrayTypes.Count || wi >= arrayTypes.Count ||
                    arraySizes[ei] != 2 || arraySizes[wi] != 2 || arrayTypes[ei] != "HutongGames.PlayMaker.FsmEvent" ||
                    arrayTypes[wi] != "HutongGames.PlayMaker.FsmFloat" || w != e + 3 || !Zero("delay")) return null;
                var first = Index(e + 1, "FsmEvent", events.Count); var second = Index(e + 2, "FsmEvent", events.Count);
                var wa = Index(w + 1, "FsmFloat", pools.Floats.Count); var wb = Index(w + 2, "FsmFloat", pools.Floats.Count);
                return first >= 0 && second >= 0 && wa >= 0 && wb >= 0 && names[e + 1] == "" && names[e + 2] == "" &&
                    names[w + 1] == "" && names[w + 2] == "" && events[first] is { Length: > 0 } finish && events[second] == "" &&
                    pools.Floats[wa] is { Variable: false, Value: > 0 } && pools.Floats[wb] is { Variable: false, Value: > 0 }
                    ? finish : null;
            }

            var mentions = new HashSet<string>(StringComparer.Ordinal);
            for (var j = begin; j < end; j++)
            {
                if (Index(j, "FsmGameObject", pools.Objects.Count) is var obj && obj >= 0 &&
                    ObjectVariable(pools.Objects[obj]) is { } objectVar) mentions.Add(objectVar);
                if (Index(j, "FsmOwnerDefault", pools.Owners.Count) is var owner && owner >= 0 &&
                    OwnerVariable(pools.Owners[owner]) is { } ownerVar) mentions.Add(ownerVar);
                if (Index(j, "FsmString", strings.Count) is var str && str >= 0 &&
                    strings[str] is { Valid: true, Value.Length: > 0 } literal) mentions.Add(literal.Value);
            }
            var destinationParameter = kind switch
            {
                "GetOwner" => "storeGameObject", "GetEventSender" => "sentByGameObject",
                "FindNamedChild" or "GetParent" or "GetRandomChild" => "storeResult",
                "GetRandomChildSceneSeed" => "StoreResult", "CreateObject" => "storeObject",
                "SetGameObject" => "variable", _ => null
            };
            a = a with { ObjectMentions = mentions.ToArray(),
                UnreadableObjectWrite = destinationParameter is not null && Obj(destinationParameter) is null };
            if (names.Skip(begin).Take(end - begin).Any(n => n is null))
            {
                result.Add(a with { Kind = "" });
                continue;
            }
            PlacementAction? fact = kind switch
            {
                "GetOwner" => a with { Output = Var("storeGameObject"), Valid = true },
                "GetEventSender" => a with { Output = Var("sentByGameObject"), Valid = true },
                "GetParent" or "GetRandomChild" => a with { Owner = Owner(), Output = Var("storeResult"), Valid = true },
                "GetRandomChildSceneSeed" => a with { Owner = Owner("Parent"), Output = Var("StoreResult"), Valid = true },
                "FindNamedChild" => a with { Owner = Owner(), Output = Var("storeResult"), Lookup = Text("childName"),
                    Valid = Find("childName") == -1 ? end - begin == 2 : Text("childName") is not null },
                "SetGameObject" => a with { Input = Obj("gameObject"), Output = Var("variable"), Valid = ByteFalse("everyFrame") },
                "SetFsmGameObject" => a with { Owner = Owner(), Input = Obj("setValue"), Fsm = Text("fsmName"),
                    Variable = Text("variableName"), Valid = ByteFalse("everyFrame") },
                "SetFsmBool" => a with { Owner = Owner(), Fsm = Text("fsmName"), Variable = Text("variableName"),
                    Valid = Value("setValue", "FsmBool", pools.Booleans) is not null && ByteFalse("everyFrame") },
                "SendEventByName" => a with { Owner = Value("eventTarget", "FsmEventTarget", pools.EventTargets)
                    is { Kind: "GameObject" } target ? target.Owner : null, Event = Text("sendEvent"), Valid = Zero("delay") && ByteFalse("everyFrame") },
                "SetParent" => a with { Owner = Owner(), Input = Obj("parent"),
                    Valid = BoolFalse("resetLocalPosition") && BoolFalse("resetLocalRotation") },
                "SendRandomEvent" => a with { Event = RandomFinish(), Valid = true },
                "GetPosition2D" => a with { Owner = Owner(), Vector = Vector("vector"), X = FloatVar("x"), Y = FloatVar("y"),
                    Local = Local("space"), Valid = FloatOutput("x") && FloatOutput("y") && ByteFalse("everyFrame") },
                "SetPosition2D" => a with { Owner = Owner("GameObject"), Vector = Vector("Vector"), Local = Local("Space"),
                    Valid = Zero("X") && Zero("Y") && ByteFalse("EveryFrame") },
                "SetPosition" => a with { Owner = Owner(), X = FloatVar("x"), Y = FloatVar("y"), Local = Local("space"),
                    Valid = Unbound3("vector") && ByteFalse("everyFrame") && ByteFalse("lateUpdate") },
                "GetFsmFloat" => a with { Owner = Owner(), Fsm = Text("fsmName"), Variable = Text("variableName"),
                    Output = FloatVar("storeValue"), Valid = ByteFalse("everyFrame") },
                "FloatAdd" => a with { Output = FloatVar("floatVariable"), Valid = ByteFalse("everyFrame") && ByteFalse("perSecond") },
                "RandomFloat" => a with { X = FloatVar("min"), Y = FloatVar("max"), Output = FloatVar("storeResult"), Valid = true },
                "CreateObject" => a with { Input = Obj("gameObject"), Variable = Var("spawnPoint"), Output = Var("storeObject"),
                    Valid = Unbound3("position") && Unbound3("rotation") },
                "DestroyObject" => a with { Input = Obj("gameObject"), Valid = Zero("delay") && BoolFalse("detachChildren") },
                "Wait" or "WaitRandom" => a with { Event = Event("finishEvent"), Valid = ByteFalse("realTime") &&
                    (kind == "Wait" ? Value("time", "FsmFloat", pools.Floats) is not null :
                        Value("timeMin", "FsmFloat", pools.Floats) is not null && Value("timeMax", "FsmFloat", pools.Floats) is not null) },
                "AddEventRegister" => a with { Owner = Owner("target"), Event = Text("eventName"), Valid = true },
                "CheckAlertRangeByName" => a with { Event = Literal("sendEvent"), OtherEvent = Literal("outOfRangeEvent"),
                    Lookup = Value("alertRangeName", "String", events),
                    Valid = Value("eventTarget", "FsmEventTarget", pools.EventTargets) is { Kind: "Self", Owner.UseOwner: true } &&
                        Value("storeResult", "FsmBool", pools.Booleans) is not null },
                "CheckHeroPerformanceRegion" => a with { Owner = Owner("Target"), Event = Event("None"),
                    OtherEvent = Event("ActiveInner"), OuterEvent = Event("ActiveOuter"), Valid = true },
                "NextFrameEvent" => a with { Event = Event("sendEvent"), Valid = true },
                "ActivateGameObject" => a with { Owner = Owner(), Valid = BoolFalse("activate") && BoolFalse("recursive") &&
                    ByteFalse("resetOnExit") && ByteFalse("everyFrame") },
                "Comment" => a with { Valid = end - begin == 1 && Value("comment", "String", events) is not null },
                _ => null
            };
            result.Add(fact is { Valid: true } ? fact : a with { Kind = "" });
        }
        result.Add(new(order + 1, "End"));
    }
}
