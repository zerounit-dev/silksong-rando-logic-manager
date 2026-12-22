namespace Silksong_Rando_Logic_Manager.Services;

public sealed partial class SceneDumpParser
{
    // Selected native operands, not serialized components. Observe them during
    // the ordinary recursive scan so legacy ID and AP readers see the same tokens.
    private Dictionary<SceneDumpComponent, CheckFields>? checkComponents;
    private Dictionary<SceneDumpComponent, CheckComponentClaim>? checkComponentClaims;
    private Dictionary<SceneDumpObject, CheckOwnerClaim>? checkOwnerClaims;

    private static bool ReadableIdentity(string? value) => !string.IsNullOrWhiteSpace(value) && !IsMissingEvidence(value);

    private sealed record CheckComponentClaim(List<string?> Outer, List<string?> Inner, bool EnvelopeValid,
        List<string?> FsmNames, bool UnreadableFsm)
    {
        public bool Claims(string kind) => Outer.Contains(kind) || Inner.Contains(kind) ||
            // Independent readable inner type can rule out an otherwise unknown
            // envelope. With no such information it could claim any role.
            (!Outer.Any(ReadableIdentity) && !Inner.Any(ReadableIdentity)) ||
            (Outer.Any(t => !ReadableIdentity(t)) && !Inner.Any(ReadableIdentity));

        public bool Proves(string kind) => EnvelopeValid && Outer.Count == 1 && Outer[0] == kind &&
            Inner.Count == 1 && Inner[0] == kind;

        public bool ClaimsFsmName(string name) => UnreadableFsm || FsmNames.Count == 0 ||
            FsmNames.Any(n => !ReadableIdentity(n) || n == name);
    }

    private sealed record CheckOwnerClaim(List<string> Names, List<int?> Locators, List<SceneDumpComponent> Components,
        bool UnreadableComponents, bool UniqueComponentArray, bool EnvelopeValid, string? Scene, bool ReadableSaltsporeOwner)
    {
        public bool Claims(string member) => Names.Contains(member) || Names.Count == 0 || Names.Any(n => !ReadableIdentity(n));
        public bool Proves(string member) => EnvelopeValid && Names.Count == 1 && Names[0] == member;
        public bool UnknownLocator => Locators.Count == 0 || Locators.Any(id => id is null or 0);
        public bool ProvesLocator(int id, string name) => Proves(name) && Locators.Count == 1 && Locators[0] == id;
    }

    private static readonly Dictionary<string, string[]> CheckComponentFields = new(StringComparer.Ordinal)
    {
        ["CollectableItemPickup"] = ["item", "persistent", "playerDataBool", "pickupFailSendEventUp", "pickupEffect",
            "extraEffects", "spriteRenderer",
            "OnPickupStart", "OnPickup", "OnPickedUp", "OnPreviouslyPickedUp", "OnPickupEnd"],
        ["SilkGrubCocoon"] = ["dropItem", "dropItemPrefab"],
        ["RosaryCacheString"] = ["rosaryGroups"],
        ["BreakableHolder"] = ["payoutPerHit", "finalPayout", "forwardToBreakable"],
        ["GeoRock"] = ["geoRockData"],
        ["Breakable"] = ["wholeParts", "hitsToBreak", "persistent", "ignorePersistence", "onBreak"],
        ["PersistentBoolItem"] = ["itemData", "dontSave", "saveCondition"],
        ["Gate"] = ["deactivateIfOpened", "onOpen", "onOpened", "openChildren"],
        ["Trapdoor"] = ["stayOpen", "closeWaitTime", "persistent", "retractLevers", "cannotCloseTrigger"],
        ["Lever"] = ["canHitTrigger", "persistent", "unlockables", "fsmGates", "OnActivated", "OnStartActivated"],
        ["Lever_tk2d"] = ["canHitTrigger", "connectedGates", "fsmGates", "fsmActivateEvent", "setPlayerDataBool", "CustomGateOpen", "CustomGateActivated"],
        ["PersistentPressurePlate"] = ["connectedGates", "unlockables", "fsmGates", "sendEventToRegister", "OnActivated", "OnStartActivated"],
        ["CogEnergyTimeline"] = ["activateObj"],
        ["LiftControl"] = ["persistentUnlocked", "persistentStopState", "unlockReceptacle", "stops"],
        ["ItemReceptacle"] = ["requiredItem", "requiredItemCount", "persistent", "unlock", "onUnlock", "onStartUnlocked"],
        ["BellShrineGateLock"] = ["bellLocks"],
        ["RestBench"] = [],
        ["BellBench"] = ["tollMachine"],
        ["PlayMakerNPC"] = ["dialogueFsm", "interactEvent", "interactLabel"],
        ["InteractEvents"] = ["inspectText", "yesNoPrompt", "targetFSM", "interactEvent", "interactLabel"],
        ["BasicNPC"] = ["talkText", "giveOnFirstTalk", "giveOnFirstTalkItems", "interactLabel"],
        ["ShopOwner"] = ["stock"],
        ["PlayerDataTestResponse"] = ["runOn", "test", "IsFullfilled", "IsNotFulfilled"],
        ["StateChangeSequence"] = ["isCompleteBool", "states", "persistent"],
        ["EventRegister"] = ["subscribedEvent", "targetFsm"],
        ["BattleScene"] = ["waves", "openGatesOnEnd", "setPDBoolOnEnd", "setExtraPDBoolOnEnd"],
        ["SavedItemTrackerMarker"] = ["items"],
        [SaltsporeType] = ["journalRecord", "heroTrigger"],
        [TrextantProxy] = ["appearAfter"],
    };

    private const string RefShape = "reference";
    private const string EventsShape = "event";
    private const string RefListShape = "reference[]";
    private static readonly Dictionary<string, string[]> CheckChildFields = new(StringComparer.Ordinal)
    {
        [RefShape] = ["type", "name", "instanceId"],
        [SaltsporeReferenceShape] = ["type", "name", "instanceId"],
        [EventsShape] = ["$type", "m_PersistentCalls"],
        ["m_PersistentCalls"] = ["$type", "m_Calls"],
        ["m_Calls"] = ["$type", "m_Target", "m_MethodName", "m_Mode", "m_Arguments", "m_CallState"],
        ["m_Arguments"] = ["$type", "m_StringArgument", "m_BoolArgument", "m_IntArgument"],
        ["rosaryGroups"] = ["$type", "RepresentingObjects", "SpawnPrefab"],
        ["geoRockData"] = ["$type", "id", "sceneName"],
        ["itemData"] = ["$type", "ID", "IsSemiPersistent", "SceneName", "Mutator"],
        ["stops"] = ["$type", "CallPlates", "CallPlate", "CallPlateUnlocks"],
        ["retractLevers"] = ["$type", "LeverControl", "Lever"],
        ["bellLocks"] = ["$type", "Root", "PdBool"],
        ["inspectText"] = ["$type", "Sheet", "Key"],
        ["yesNoPrompt"] = ["$type", "Sheet", "Key"],
        ["talkText"] = ["$type", "Sheet", "Key"],
        ["test"] = ["$type", "TestGroups"],
        ["TestGroups"] = ["$type", "Tests"],
        ["Tests"] = ["$type", "Type", "FieldName", "BoolValue"],
        ["states"] = ["$type"],
    };

    private static string CheckChildShape(string field) => field switch
    {
        "journalRecord" or "heroTrigger" => SaltsporeReferenceShape,
        "item" or "dropItem" or "dropItemPrefab" or "forwardToBreakable" or "persistent" or "cannotCloseTrigger" or
        "canHitTrigger" or "persistentUnlocked" or "persistentStopState" or "unlockReceptacle" or "requiredItem" or
        "unlock" or "tollMachine" or "dialogueFsm" or "targetFSM" or "targetFsm" or
        "m_Target" or "SpawnPrefab" or "CallPlate" or "LeverControl" or "Lever" or "Root" or "giveOnFirstTalk" or "activateObj" or
        "appearAfter" or "extraEffects" or "spriteRenderer" => RefShape,
        "reelbugGroup" or "reelbugGroupPersistent" => RefShape,
        "wholeParts" or "openChildren" or "unlockables" or "connectedGates" or "fsmGates" or "waves" or
        "RepresentingObjects" or "CallPlates" or "giveOnFirstTalkItems" or "items" => RefListShape,
        "OnPickupStart" or "OnPickup" or "OnPickedUp" or "OnPreviouslyPickedUp" or "OnPickupEnd" or "onBreak" or "onOpen" or "onOpened" or "OnActivated" or
        "OnStartActivated" or "CustomGateOpen" or "CustomGateActivated" or "onUnlock" or "onStartUnlocked" or
        "IsFullfilled" or "IsNotFulfilled" => EventsShape,
        "saveCondition" => "test",
        _ => field
    };

    private sealed class CheckFields(string shape, string? componentHint = null, bool readFishing = false)
    {
        private static readonly HashSet<string> RootFields = CheckComponentFields.Values
            .SelectMany(fields => fields).ToHashSet(StringComparer.Ordinal);
        private readonly Dictionary<string, CheckFields?> fields = new(StringComparer.Ordinal);
        public bool Object { get; set; }
        public bool Array { get; set; }
        public bool Null { get; set; }
        public bool Error { get; private set; }
        public bool IsSaltsporeReference => shape == SaltsporeReferenceShape;
        public string? Text { get; set; }
        public double? Number { get; set; }
        public bool? Flag { get; set; }
        public List<CheckFields>? Entries { get; private set; }
        public int? Integer => Number is >= int.MinValue and <= int.MaxValue && Number.Value == Math.Truncate(Number.Value)
            ? (int)Number.Value : null;
        public CheckFields? Get(string field) => Object && !Error && fields.GetValueOrDefault(field) is { Error: false } value ? value : null;
        public bool ClaimsField(string field) => fields.ContainsKey(field);
        public string? String(string field) => Get(field)?.Text;
        public IReadOnlyList<CheckFields> List(string field) => Get(field)?.Entries is { } list ? list : [];

        public CheckFields? Observe(string field)
        {
            if (field == "error") { Error = true; return null; }
            var selected = shape == "component" ? field == "$type" ||
                (readFishing && ((componentHint is (null or FishingRegion or FishingLava) &&
                    field is ("reelbugGroup" or "reelbugGroupPersistent" or "reelbugGroupPersistentChance" or "rejectReelbugLure")) ||
                    (componentHint is (null or FishingLava) && field == "isLavaFall")) ||
                 (componentHint is null ? RootFields.Contains(field) :
                    CheckComponentFields.TryGetValue(componentHint, out var own) && own.Contains(field))) :
                CheckChildFields.TryGetValue(shape, out var children) && children.Contains(field);
            if (!selected) return null;
            var value = new CheckFields(CheckChildShape(field));
            // Fail this member only; a duplicate unused operand does not erase
            // a different supported proof on the same object.
            if (fields.TryAdd(field, value)) return value;
            fields[field] = null;
            return null;
        }

        public CheckFields? Element()
        {
            if (shape is not (RefListShape or "rosaryGroups" or "m_Calls" or "stops" or "retractLevers" or "bellLocks" or
                "talkText" or "TestGroups" or "Tests" or "states")) return null;
            var element = new CheckFields(shape == RefListShape ? RefShape : shape);
            (Entries ??= []).Add(element);
            return element;
        }

        public SceneWorldReference? Reference()
        {
            if (!Object || Error || String("type") is not { Length: > 0 } type || String("name") is not { Length: > 0 } name ||
                Get("instanceId")?.Integer is not int id || id == 0)
                return null;
            return new(type, name, id, false, true);
        }
    }
}
