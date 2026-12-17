namespace Silksong_Rando_Logic_Manager.Services;

public sealed partial class SceneDumpParser
{
    private readonly record struct TrackerSlot(string Type, string Name);

    // Native local-variable writes of the actions already admitted by the
    // two Trextant proofs. This is not an action evaluator. Unreadable output
    // operands make the footprint unavailable, not empty.
    private static (string Field, string Type)[]? TrackerOutputs(string kind) => kind switch
    {
        "GetOwner" => [("storeGameObject", "FsmGameObject")],
        "FindChild" or "FindNamedChild" => [("storeResult", "FsmGameObject")],
        "SetGameObject" => [("variable", "FsmGameObject")],
        "GetPosition" => [("vector", "FsmVector3"), ("x", "FsmFloat"), ("y", "FsmFloat"), ("z", "FsmFloat")],
        "SetIntValue" or "IntAdd" => [("intVariable", "FsmInt")],
        "SetBoolValue" => [("boolVariable", "FsmBool")],
        "StringCompare" or "GameObjectIsNull" or "CheckAlertRangeByName" => [("storeResult", "FsmBool")],
        "ReceivedDamage" => [("storeGameObject", "FsmGameObject"), ("storeDamageDealt", "FsmInt"),
            ("storeDirection", "FsmFloat"), ("storeMagnitudeMultiplier", "FsmFloat")],
        "PlayAudioEvent" => [("SpawnedPlayerRef", "FsmGameObject")],
        "SpawnObjectFromGlobalPool" => [("storeObject", "FsmGameObject")],
        "SetParent" or "ActivateAllChildren" or "ActivateGameObject" or "PreBuildTK2DSprites" or "NextFrameEvent" or
            "WaitForHeroInPosition" or "EnumSwitch" or "BoolTest" or "PlayerDataBoolTest" or "FadeNestedFadeGroup" or
            "SendEventByName" or "DoCameraShake" or "Tk2dPlayFrame" or "SetPositionToObject" or
            "PlayParticleEmitterChildren" or "SendMessage" or "IntCompare" or "PlayRandomAudioClipTableV2" or
            "SetPolygonCollider" or "AddTreasureTrackerItemProxy" => [],
        _ => null
    };

    private static TrackerSlot[]? ReadTrackerWrites(string kind, int from, int end, Func<string, bool> present,
        IReadOnlyList<string?> fields, IReadOnlyList<string?> types, IReadOnlyList<int?> positions, ActivationPools pools)
    {
        if (TrackerOutputs(kind) is not { } outputs) return null;
        var writes = new List<TrackerSlot>();
        foreach (var (field, type) in outputs)
        {
            var index = -1;
            for (var p = from; p < end; p++)
            {
                if (fields[p] != field) continue;
                if (index != -1) return null;
                index = p;
            }
            if (index < 0 || types[index] != type || positions[index] is not int pos || pos < 0 ||
                pools.Sizes[index] is not int size || size < 0) return null;
            string? slot = null;
            if (size == 0)
            {
                // Empty variable name is PlayMaker's explicit unbound output.
                // A missing entry, even for an optional field, is not proof.
                slot = type switch
                {
                    "FsmGameObject" => Pooled("fsmGameObjectParams", pools.Objects),
                    "FsmBool" => Pooled("fsmBoolParams", pools.Booleans),
                    "FsmInt" => Pooled("fsmIntParams", pools.Integers),
                    "FsmFloat" => Pooled("fsmFloatParams", pools.Floats),
                    _ => null
                };
            }
            else if (type is "FsmBool" or "FsmInt" or "FsmFloat" or "FsmVector3")
            {
                var valueBytes = type == "FsmBool" ? 1 : type == "FsmVector3" ? 12 : 4;
                if (!present("byteData") || size <= valueBytes || size > valueBytes + 513 ||
                    pos > pools.Bytes.Count - size ||
                    !pools.Bytes.Skip(pos).Take(valueBytes).All(value => value is >= 0 and <= 255) ||
                    type == "FsmBool" && pools.Bytes[pos] is not (0 or 1)) return null;
                var variable = pools.Bytes[pos + valueBytes];
                var nameLength = size - valueBytes - 1;
                if (variable == 0 && nameLength == 0) slot = "";
                else if (variable == 1 && pools.Bytes.Skip(pos + valueBytes + 1).Take(nameLength)
                    .All(value => value is >= 32 and <= 126))
                    slot = new string(pools.Bytes.Skip(pos + valueBytes + 1).Take(nameLength)
                        .Select(value => (char)value!.Value).ToArray());
            }
            if (slot is null || slot != "" && !ReadableIdentity(slot)) return null;
            if (slot.Length != 0) writes.Add(new(type, slot));

            string? Pooled<T>(string pool, IReadOnlyList<FsmValue<T>?> data) =>
                present(pool) && pos < data.Count && data[pos] is { Name: { } name } value
                    ? value.Variable ? name : name.Length == 0 ? "" : null
                    : null;
        }
        return writes.ToArray();
    }
}
