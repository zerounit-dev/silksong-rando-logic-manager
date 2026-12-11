namespace Silksong_Rando_Logic_Manager.Services;

public sealed partial class SceneDumpParser
{
    private const string FleaFsmName = "Call Out", FleaSleepingState = "Sleeping", FleaRewardState = "Rescue 1";
    private const string FleaTouchEvent = "TOUCH", FleaVariable = "Quest Target", FleaItemType = "QuestTargetPlayerDataBools";
    private const string FleaItemName = "FleasCollected Target";

    private enum FleaClaim { Different, Possible, Matching }

    // Earlier matching fields still claim the name. Only one readable,
    // nonmatching value is sufficient to rule out an entry by this field.
    private struct FleaIdentity
    {
        private int count;
        private bool readable;
        public bool Matched { get; private set; }
        public bool Exact => count == 1 && Matched;
        public FleaClaim Claim => Matched ? FleaClaim.Matching :
            count == 1 && readable ? FleaClaim.Different : FleaClaim.Possible;

        public void Observe(string? value, string expected)
        {
            count++;
            readable = !string.IsNullOrWhiteSpace(value) && !IsMissingEvidence(value);
            Matched |= value == expected;
        }
    }

    private struct FleaClaimSet
    {
        private int candidates;
        private bool proved;
        public readonly bool UniqueProof => candidates == 1 && proved;
        public readonly bool NoCompetitor => candidates == 0;
        public void Observe(FleaClaim claim, bool eligible)
        {
            if (claim == FleaClaim.Different) return;
            candidates++;
            proved |= claim == FleaClaim.Matching && eligible;
        }
    }

    private sealed class FleaFsmIdentity
    {
        public FleaIdentity Wrapper, Name;
        public bool ExportError;
    }

    private sealed class FleaComponentData
    {
        public FleaIdentity Type;
        public bool ExportError;
        public List<FleaFsmIdentity> Fsms { get; } = [];

        public FleaClaim Claim(FleaIdentity outer)
        {
            var typedComponent = outer.Matched || Type.Matched;
            var otherComponent = outer.Claim == FleaClaim.Different || Type.Claim == FleaClaim.Different;
            if (Fsms.Count == 0)
                return !typedComponent && otherComponent ? FleaClaim.Different : FleaClaim.Possible;

            var result = FleaClaim.Different;
            foreach (var fsm in Fsms)
            {
                // Independent inner evidence survives a wrong outer component type.
                if (!typedComponent && !fsm.Wrapper.Matched &&
                    (otherComponent || fsm.Wrapper.Claim == FleaClaim.Different)) continue;
                if (fsm.Name.Matched) return FleaClaim.Matching;
                if (fsm.Name.Claim == FleaClaim.Possible || fsm.ExportError || ExportError)
                    result = FleaClaim.Possible;
            }
            return result;
        }
    }

    // These observers only join the corroborated sleeping rescue. They don't
    // retain the FSM or use an instance ID to identify the actor or reward.
    private sealed class FleaRescuePath
    {
        private readonly FleaFields fields = new("$type", "name", "activeStateName", "states", "variables",
            "globalTransitions", "handleTriggerEnter2D");
        private FleaClaimSet sleeping, reward, binding;
        private readonly FleaFields declarations = new("$type", "objectVariables");
        public bool Invalid, HandlesTrigger;
        public FleaTouchTransition GlobalTouch { get; } = new();
        public bool Complete => !fields.Invalid && !declarations.Invalid && declarations.Has("$type") && HandlesTrigger &&
            GlobalTouch is { Arrays: 1, Invalid: false, Events.NoCompetitor: true } &&
            sleeping.UniqueProof && reward.UniqueProof && binding.UniqueProof;

        public void ObserveFsmField(string field)
        {
            fields.Observe(field);
            if (field == "globalTransitions") GlobalTouch.Arrays++;
        }

        public void ObserveVariableWrapper(string? wrapper)
        {
            declarations.Observe("$type");
            Invalid |= wrapper != "HutongGames.PlayMaker.FsmVariables";
        }

        public void ObserveDeclarationsArray() => declarations.Observe("objectVariables");
        public void ObserveDeclaration(FleaItemBinding entry, SceneReference reference) =>
            binding.Observe(entry.DeclarationClaim, entry.Verified(reference));

        public void ObserveState(FleaStateClaims claims, FleaTouchTransition touch, FleaActions actions)
        {
            sleeping.Observe(claims.Claim(claims.Sleeping), claims.Valid && actions.TriggersTouch &&
                touch is { Arrays: 1, Invalid: false, Events.UniqueProof: true });
            reward.Observe(claims.Claim(claims.Reward), claims.Valid && actions.GrantsFlea);
        }
    }

    private sealed class FleaStateClaims
    {
        private readonly FleaFields fields = new("$type", "name", "actionData");
        public FleaIdentity Sleeping, Reward, Wrapper;
        public bool Valid => Wrapper.Exact && !fields.Invalid && fields.Has("actionData");
        public void ObserveField(string field) => fields.Observe(field);
        public FleaClaim Claim(FleaIdentity name) => name.Matched ? FleaClaim.Matching :
            name.Claim == FleaClaim.Different && !fields.ExportError || Wrapper.Claim == FleaClaim.Different
                ? FleaClaim.Different : FleaClaim.Possible;

        public void ObserveName(string? name)
        {
            Sleeping.Observe(name, FleaSleepingState);
            Reward.Observe(name, FleaRewardState);
        }
    }

    private sealed class FleaTouchTransition
    {
        public int Arrays;
        public bool Invalid;
        public FleaClaimSet Events;
    }

    private sealed class FleaFields(params string[] relevant)
    {
        private readonly HashSet<string> seen = new(StringComparer.Ordinal);
        public bool Invalid { get; private set; }
        public bool ExportError { get; private set; }
        public bool Has(string field) => seen.Contains(field);
        public void Observe(string field)
        {
            ExportError |= field == "error";
            Invalid |= field == "error" || relevant.Contains(field, StringComparer.Ordinal) && !seen.Add(field);
        }
    }

    private sealed class FleaItemBinding
    {
        public FleaFields Fields { get; } = new("$type", "typeName", "name", "useVariable", "value");
        public FleaFields ReferenceFields { get; } = new("type", "name");
        public string? Wrapper, ItemType, Variable;
        public bool? UseVariable;
        public int Values;
        public FleaIdentity WrapperIdentity, VariableIdentity, ItemTypeIdentity, ReferenceType, ReferenceName;
        public FleaClaim DeclarationClaim
        {
            get
            {
                if (VariableIdentity.Matched) return FleaClaim.Matching;
                if (VariableIdentity.Claim == FleaClaim.Different && !Fields.ExportError) return FleaClaim.Different;
                var rewardReference = ReferenceType.Matched && ReferenceName.Matched;
                if (!rewardReference && (WrapperIdentity.Claim == FleaClaim.Different ||
                    ItemTypeIdentity.Claim == FleaClaim.Different && !ReferenceType.Matched ||
                    Values == 1 && !ReferenceFields.Invalid && (ReferenceType.Claim == FleaClaim.Different ||
                        ReferenceType.Exact && ReferenceName.Claim == FleaClaim.Different)))
                    return FleaClaim.Different;
                return FleaClaim.Possible;
            }
        }
        public bool Verified(SceneReference value) => !Fields.Invalid && !ReferenceFields.Invalid &&
            Wrapper == "HutongGames.PlayMaker.FsmObject" && ItemType == FleaItemType && Variable == FleaVariable &&
            UseVariable is true && value is { Type: FleaItemType, Name: FleaItemName };
    }

    private void ReadFleaBindingMember(FleaItemBinding binding, string property)
    {
        var shape = new WorldDataEvidence();
        switch (property)
        {
            case "$type":
                binding.Wrapper = WorldText(shape);
                binding.WrapperIdentity.Observe(binding.Wrapper, "HutongGames.PlayMaker.FsmObject");
                break;
            case "typeName":
                binding.ItemType = WorldText(shape);
                binding.ItemTypeIdentity.Observe(binding.ItemType, FleaItemType);
                break;
            case "name":
                binding.Variable = WorldText(shape, allowEmpty: true);
                binding.VariableIdentity.Observe(binding.Variable, FleaVariable);
                break;
            case "useVariable": binding.UseVariable = WorldBoolean(shape); break;
            default: json.SkipValue(); break;
        }
    }

    private void ReadFleaDeclarations(FleaRescuePath path, List<FsmValue<SceneWorldReference>?>? check)
    {
        path.ObserveDeclarationsArray();
        var array = new WorldDataEvidence();
        WorldArray(array, () =>
        {
            var binding = new FleaItemBinding();
            SceneReference reference = new(null, null);
            var capture = check is null ? null : new CheckFields(RefShape);
            ParseMembers(property =>
            {
                if (property == "value")
                {
                    binding.Values++;
                    reference = ParseReference(binding, capture);
                }
                else ReadFleaBindingMember(binding, property);
            }, binding.Fields);
            path.ObserveDeclaration(binding, reference);
            if (check is not null)
                check.Add(binding is { Wrapper: "HutongGames.PlayMaker.FsmObject", UseVariable: true, Variable: { Length: > 0 } name, Values: 1 } &&
                    !binding.Fields.Invalid && (capture!.Reference() is not null || capture.Null)
                    ? new(true, name, false, capture.Reference() ?? new(null, null, null, true, true)) : null);
        });
        path.Invalid |= array.Invalid;
    }

    private readonly record struct FleaActions(bool TriggersTouch, bool GrantsFlea);

    private static FleaActions DecodeFleaActions(HashSet<string> fields, HashSet<string> bad, ActivationPools pools,
        List<string?> actions, List<bool?> enabled, List<int?> starts, List<string?> names, List<string?> types,
        List<int?> positions, List<SceneLiteralString> strings, List<string?> events, List<bool> objects)
    {
        bool Present(string field) => fields.Contains(field) && !bad.Contains(field);
        if (!Present("$type") ||
            !actions.Any(action => action is "HutongGames.PlayMaker.Actions.Trigger2dEvent" or "HutongGames.PlayMaker.Actions.SavedItemGetV2") ||
            !Present("actionNames") || !Present("actionEnabled") || !Present("actionStartIndex") ||
            !Present("paramName") || !Present("paramDataType") || !Present("paramDataPos") || !Present("paramByteDataSize") ||
            actions.Count != starts.Count || actions.Count != enabled.Count ||
            starts.Count == 0 || starts[0] != 0 || names.Count != types.Count || names.Count != positions.Count ||
            names.Count != pools.Sizes.Count)
            return default;
        for (var i = 0; i < starts.Count; i++)
            if (starts[i] is not int start || start < 0 || start > names.Count || i > 0 && starts[i - 1] > start)
                return default;

        const string prefix = "HutongGames.PlayMaker.Actions.";
        int UniqueEnabled(string kind)
        {
            var index = actions.IndexOf(prefix + kind);
            return index >= 0 && enabled[index] is true && actions.LastIndexOf(prefix + kind) == index ? index : -1;
        }

        int Parameter(int action, string name, string type, string pool, int count, int width = 0)
        {
            if (action < 0 || !Present(pool)) return -1;
            var end = action + 1 < starts.Count ? starts[action + 1]!.Value : names.Count;
            var index = -1;
            for (var i = starts[action]!.Value; i < end; i++)
            {
                if (names[i] != name) continue;
                if (index >= 0 || types[i] != type || pools.Sizes[i] != width ||
                    positions[i] is not int offset || offset < 0 || offset > count - Math.Max(width, 1))
                    return -1;
                index = offset;
            }
            return index;
        }

        var trigger = UniqueEnabled("Trigger2dEvent");
        var owner = Parameter(trigger, "gameObject", "FsmOwnerDefault", "fsmOwnerDefaultParams", pools.FleaOwners.Count);
        var mode = Parameter(trigger, "trigger", "Enum", "byteData", pools.Bytes.Count, 4);
        var tag = Parameter(trigger, "collideTag", "FsmString", "fsmStringParams", strings.Count);
        var send = Parameter(trigger, "sendEvent", "FsmEvent", "stringParams", events.Count);
        var touches = owner >= 0 && pools.FleaOwners[owner] &&
            mode >= 0 && pools.Bytes[mode] == 0 && pools.Bytes[mode + 1] == 0 && pools.Bytes[mode + 2] == 0 &&
            pools.Bytes[mode + 3] == 0 && tag >= 0 && strings[tag].FleaEmptyLiteral &&
            send >= 0 && events[send] == FleaTouchEvent;

        var reward = UniqueEnabled("SavedItemGetV2");
        var item = Parameter(reward, "Item", "FsmObject", "fsmObjectParams", objects.Count);
        var amount = Parameter(reward, "Amount", "FsmInt", "fsmIntParams", pools.FleaAmounts.Count);
        return new(touches, item >= 0 && objects[item] && amount >= 0 && pools.FleaAmounts[amount]);
    }
}
