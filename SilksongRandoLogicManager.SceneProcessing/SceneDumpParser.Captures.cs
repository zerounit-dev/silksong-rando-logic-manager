using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace Silksong_Rando_Logic_Manager.Services;

public sealed partial class SceneDumpParser
{
    private const string LoadStage = "sceneLoad";
    private const string ReadyStage = "sceneReady";

    private PriorCaptureHierarchy? priorSpawnerHierarchy;

    // The workbench already owns these bounded raw buffers. The scan and working
    // reader share them without copying documents or keeping a second object tree.
    public SceneDumpReview ParseWorkbenchSelection(ArraySegment<byte> first, ArraySegment<byte>? second, bool readFishing = false)
    {
        priorSpawnerHierarchy = null;
        if (first.Count + (long)(second?.Count ?? 0) > MaximumBytes)
            throw new SceneDumpTooLargeException(MaximumBytes);

        if (second is null && !StartsWithCombinedMember(first))
        {
            using var stream = Open(first);
            return ParseCore(stream, readPlacement: true, readFishing: readFishing);
        }

        try
        {
            CaptureSnapshot load;
            CaptureSnapshot? ready;
            if (second is { } other)
            {
                var a = ReadSeparate(first);
                var b = ReadSeparate(other);
                (load, ready) = (a.Stage, b.Stage) switch
                {
                    (LoadStage, ReadyStage) => (a, b),
                    (ReadyStage, LoadStage) => (b, a),
                    _ => throw InvalidCapture("Select one legacy sceneLoad and one legacy sceneReady snapshot.")
                };
            }
            else
            {
                (load, ready) = ReadCombined(first);
            }

            ValidateSameLoad(load, ready, separatelySelected: second is not null);
            using var stream = Open((ready ?? load).Bytes);
            var review = ParseCore(stream, readPlacement: true, captureSyntaxValidated: true, readFishing: readFishing);
            if (ready is not null)
            {
                var prior = Correlate(load, ready);
                // Keep only the ID override on working objects, regardless of
                // current classification: any row may be promoted in Explore.
                foreach (var node in SceneTransport.Flatten(review.RootObjects))
                    if (prior.Find(node) is { Path: var path } && path != node.EnemyIdentityPath)
                        node.PairedEnemyIdentityPath = path;
                priorSpawnerHierarchy = prior;
            }
            return review;
        }
        catch (JsonException)
        {
            throw InvalidCapture("The paired capture contains malformed JSON.");
        }
        catch (InsufficientExecutionStackException)
        {
            throw InvalidCapture("The paired capture hierarchy is too deeply nested to read.");
        }
    }

    private static MemoryStream Open(ArraySegment<byte> bytes) =>
        new(bytes.Array ?? [], bytes.Offset, bytes.Count, writable: false);

    private static bool StartsWithCombinedMember(ArraySegment<byte> bytes)
    {
        using var stream = Open(bytes);
        using var text = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var header = new SceneJsonReader(text);
        header.Expect('{');
        return header.Peek() == '"' && header.ReadPropertyName() is LoadStage or ReadyStage;
    }

    private static ArraySegment<byte> WithoutBom(ArraySegment<byte> bytes) =>
        bytes.AsSpan().StartsWith("\uFEFF"u8) ? bytes.Slice(3) : bytes;

    // Skip unrelated component JSON lexically, not by building a DOM. The
    // capture format does not impose a fixed hierarchy depth.
    private static Utf8JsonReader CaptureReader(ArraySegment<byte> bytes) =>
        new(bytes.AsSpan(), new JsonReaderOptions { MaxDepth = int.MaxValue });

    private static CaptureSnapshot ReadSeparate(ArraySegment<byte> bytes)
    {
        bytes = WithoutBom(bytes);
        var reader = CaptureReader(bytes);
        reader.Read();
        var snapshot = ReadSnapshot(ref reader, bytes);
        if (reader.Read()) throw InvalidCapture("Unexpected content after the scene snapshot.");
        return snapshot;
    }

    private static (CaptureSnapshot Load, CaptureSnapshot? Ready) ReadCombined(ArraySegment<byte> bytes)
    {
        bytes = WithoutBom(bytes);
        var reader = CaptureReader(bytes);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            throw InvalidCapture("Expected a combined scene capture object.");
        CaptureSnapshot? load = null, ready = null;
        var seenReady = false;
        while (ReadMember(ref reader, out var property))
        {
            switch (property)
            {
                case LoadStage when load is null:
                    load = ReadSnapshot(ref reader, bytes);
                    break;
                case ReadyStage when !seenReady:
                    seenReady = true;
                    if (reader.TokenType != JsonTokenType.Null)
                        ready = ReadSnapshot(ref reader, bytes);
                    break;
                default:
                    throw InvalidCapture("A combined capture must contain exactly one sceneLoad and one sceneReady, with no other top-level fields.");
            }
        }
        if (reader.Read() || load is null || !seenReady)
            throw InvalidCapture("A combined capture requires a sceneLoad snapshot and an explicit sceneReady snapshot or null.");
        if (load.Stage != LoadStage || ready is not null && ready.Stage != ReadyStage)
            throw InvalidCapture("Combined capture snapshots must declare their respective sceneLoad and sceneReady stages.");
        return (load, ready);
    }

    private static CaptureSnapshot ReadSnapshot(ref Utf8JsonReader reader, ArraySegment<byte> document)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
            throw InvalidCapture("Expected a scene snapshot object, not a map manifest or other JSON value.");
        var start = (int)reader.TokenStartIndex;
        var snapshot = new CaptureSnapshot();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (ReadMember(ref reader, out var property))
        {
            if (property is LoadStage or ReadyStage)
                throw InvalidCapture("Select a combined capture by itself, or select two legacy snapshots without a wrapper.");
            if (!seen.Add(property))
                throw InvalidCapture($"The scene snapshot repeats its '{property}' field.");
            switch (property)
            {
                case "name": snapshot.Name = CaptureString(ref reader); break;
                case "path": snapshot.AssetPath = CaptureString(ref reader); break;
                case "dumpStage": snapshot.Stage = CaptureString(ref reader); break;
                case "rootObjects" when reader.TokenType == JsonTokenType.StartArray:
                    ReadCaptureNodes(ref reader, snapshot, -1);
                    break;
                case "rootObjects":
                    throw InvalidCapture("A scene snapshot requires a rootObjects array.");
                default: reader.Skip(); break;
            }
        }
        if (!seen.Contains("rootObjects") || !ReadableCaptureName(snapshot.Name))
            throw InvalidCapture("Each paired scene snapshot requires a scene name and a rootObjects array.");
        snapshot.ResolveHierarchy();
        snapshot.Bytes = document.Slice(start, (int)reader.BytesConsumed - start);
        return snapshot;
    }

    private static void ReadCaptureNodes(ref Utf8JsonReader reader, CaptureSnapshot snapshot, int parent)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType != JsonTokenType.StartObject)
            {
                reader.Skip(); // The working reader owns malformed-object warnings.
                continue;
            }

            var index = snapshot.Nodes.Count;
            var node = new CaptureNode(parent);
            snapshot.Nodes.Add(node);
            bool sawName = false, sawId = false, sawChildren = false, sawScene = false;
            while (ReadMember(ref reader, out var property))
            {
                switch (property)
                {
                    case "name":
                        node.AmbiguousName |= sawName;
                        sawName = true;
                        node.Name = CaptureString(ref reader);
                        if (ReadableCaptureName(node.Name))
                            snapshot.NameClaims[node.Name!] = snapshot.NameClaims.GetValueOrDefault(node.Name!) + 1;
                        break;
                    case "instanceId":
                        node.AmbiguousId |= sawId;
                        sawId = true;
                        node.Id = CaptureInt(ref reader);
                        // A non-integer token cannot prove identity. If the legacy
                        // working reader could read it as an ID, it can still
                        // block that ID from being considered unique.
                        var claim = node.Id ?? LegacyIdClaim(ref reader);
                        if (claim is int id and not 0 && !snapshot.IdClaims.TryAdd(id, index))
                            snapshot.IdClaims[id] = -1;
                        break;
                    case "children":
                        node.AmbiguousChildren |= sawChildren || reader.TokenType != JsonTokenType.StartArray;
                        sawChildren = true;
                        if (reader.TokenType == JsonTokenType.StartArray)
                            ReadCaptureNodes(ref reader, snapshot, index);
                        else
                            reader.Skip();
                        break;
                    case "scene":
                        node.ConflictingScene |= sawScene;
                        sawScene = true;
                        ReadObjectScene(ref reader, node);
                        break;
                    case "error":
                        node.ExportError = true;
                        reader.Skip();
                        break;
                    default: reader.Skip(); break;
                }
            }
        }
        if (reader.TokenType != JsonTokenType.EndArray)
            throw InvalidCapture("Unexpected end of the scene object array.");
    }

    private static void ReadObjectScene(ref Utf8JsonReader reader, CaptureNode node)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            reader.Skip();
            return;
        }
        var seenName = false;
        var seenHandle = false;
        while (ReadMember(ref reader, out var property))
        {
            if (property == "handle")
            {
                node.ConflictingScene |= seenHandle;
                seenHandle = true;
                if (CaptureInt(ref reader) is int handle and not 0)
                    node.SceneHandle = handle;
            }
            else if (property == "name")
            {
                node.ConflictingScene |= seenName;
                seenName = true;
                if (CaptureString(ref reader) is { } scene && ReadableCaptureName(scene))
                    node.SceneName = scene;
            }
            else reader.Skip();
        }
    }

    private static bool ReadMember(ref Utf8JsonReader reader, out string property)
    {
        if (reader.Read() && reader.TokenType == JsonTokenType.EndObject)
        {
            property = "";
            return false;
        }
        if (reader.TokenType != JsonTokenType.PropertyName)
            throw InvalidCapture("Expected a scene capture property.");
        property = CaptureTokenText(ref reader);
        if (!reader.Read()) throw InvalidCapture("Missing scene capture property value.");
        return true;
    }

    private static string? CaptureString(ref Utf8JsonReader reader)
    {
        if (reader.TokenType == JsonTokenType.String) return CaptureTokenText(ref reader);
        reader.Skip();
        return null;
    }

    private static string CaptureTokenText(ref Utf8JsonReader reader)
    {
        try { return reader.GetString()!; }
        catch (InvalidOperationException)
        {
            throw InvalidCapture("The paired capture contains invalid JSON text.");
        }
    }

    private static int? CaptureInt(ref Utf8JsonReader reader)
    {
        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var value))
            return value;
        reader.Skip();
        return null;
    }

    private static int? LegacyIdClaim(ref Utf8JsonReader reader) =>
        reader.TokenType == JsonTokenType.Number && reader.TryGetDouble(out var value)
            ? SceneJsonReader.LegacyInt(value) : null;

    private static bool ReadableCaptureName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && !IsMissingEvidence(name);

    private static void ValidateSameLoad(CaptureSnapshot load, CaptureSnapshot? ready, bool separatelySelected)
    {
        if (load.HasSceneConflict || ready?.HasSceneConflict == true)
            throw InvalidCapture("The snapshots contain contradictory scene names or handles.");
        if (ready is null) return;
        if (load.Name != ready.Name ||
            !string.IsNullOrWhiteSpace(load.AssetPath) && !string.IsNullOrWhiteSpace(ready.AssetPath) && load.AssetPath != ready.AssetPath)
            throw InvalidCapture("The selected snapshots are from different scenes.");
        if (load.Handle is int handle && ready.Handle is int otherHandle && handle != otherHandle)
            throw InvalidCapture("The scene handles differ; select snapshots from the same scene load.");
        if (!separatelySelected) return; // The F5 wrapper itself supplies one-load provenance.
        if (load.Handle is null || ready.Handle is null || !load.IdClaims.Any(claim =>
            MatchingPoint(load, ready, claim.Key, claim.Value) is { Name: { } name } &&
            load.NameClaims.GetValueOrDefault(name) == 1 && ready.NameClaims.GetValueOrDefault(name) == 1))
            throw InvalidCapture("Could not corroborate the legacy pair. It needs a shared scene handle and a common uniquely named object with the same unique instance ID.");
    }

    private static CaptureNode? MatchingPoint(CaptureSnapshot load, CaptureSnapshot ready, int id, int loadIndex)
    {
        if (loadIndex < 0 || !ready.IdClaims.TryGetValue(id, out var readyIndex) || readyIndex < 0)
            return null;
        var earlier = load.Nodes[loadIndex];
        var working = ready.Nodes[readyIndex];
        return earlier.HasPath && working.HasPath && earlier.Id == id && working.Id == id &&
            earlier.Name == working.Name ? earlier : null;
    }

    private static PriorCaptureHierarchy Correlate(CaptureSnapshot load, CaptureSnapshot ready)
    {
        var occurrences = new Dictionary<(int Parent, string Name), int>();
        var positions = new Dictionary<int, int>();
        for (var i = 0; i < load.Nodes.Count; i++)
        {
            var node = load.Nodes[i];
            // Every captured sibling contributes to the existing exact-name
            // occurrence convention, irrespective of eligibility.
            var key = (node.Parent, node.Name ?? "");
            node.Occurrence = occurrences.GetValueOrDefault(key);
            occurrences[key] = node.Occurrence + 1;
            if (node.Id is int id && load.IdClaims.GetValueOrDefault(id, -1) == i &&
                MatchingPoint(load, ready, id, i) is not null)
                positions.Add(id, i);
        }
        return new(load.Nodes, positions);
    }

    private sealed class PriorCaptureHierarchy(List<CaptureNode> nodes, Dictionary<int, int> positions)
    {
        public (int Order, string Path)? Find(SceneDumpObject node)
        {
            if (node.CaptureInstanceId is not int id || !positions.TryGetValue(id, out var index) ||
                nodes[index].Name != node.Name) return null;

            var segments = new Stack<string>();
            for (var current = index; current >= 0; current = nodes[current].Parent)
            {
                var ancestor = nodes[current];
                segments.Push(IdentitySegment(ancestor.Name!, ancestor.Occurrence));
            }
            return (index, string.Join("/", segments));
        }
    }

    private static SceneDumpParseException InvalidCapture(string message) => new(message);

    private sealed class CaptureSnapshot
    {
        public ArraySegment<byte> Bytes;
        public string? Name, Stage, AssetPath, ObjectScene;
        public int? Handle;
        public bool ConflictingScene;
        public bool HasSceneConflict => ConflictingScene || ObjectScene is not null && ObjectScene != Name;
        public List<CaptureNode> Nodes { get; } = [];
        public Dictionary<int, int> IdClaims { get; } = [];
        public Dictionary<string, int> NameClaims { get; } = new(StringComparer.Ordinal);

        public void ResolveHierarchy()
        {
            // Preorder guarantees the parent's complete structural facts are
            // available, even if its repeated children fields appeared later.
            // All declarations remain in IdClaims; only reliable branches can
            // provide positive path or same-load evidence.
            foreach (var node in Nodes)
            {
                node.HasPath = ReadableCaptureName(node.Name) && !node.AmbiguousName &&
                    !node.AmbiguousId && !node.AmbiguousChildren && !node.ExportError &&
                    (node.Parent < 0 || Nodes[node.Parent].HasPath);
                if (!node.HasPath) continue;
                ConflictingScene |= node.ConflictingScene;
                if (node.SceneHandle is int handle)
                {
                    ConflictingScene |= Handle is int prior && prior != handle;
                    Handle ??= handle;
                }
                if (node.SceneName is { } scene)
                {
                    ConflictingScene |= ObjectScene is { } prior && prior != scene;
                    ObjectScene ??= scene;
                }
            }
        }
    }

    private sealed class CaptureNode(int parent)
    {
        public int Parent { get; } = parent;
        public string? Name, SceneName;
        public int? Id, SceneHandle;
        public bool AmbiguousName, AmbiguousId, AmbiguousChildren, ExportError, HasPath, ConflictingScene;
        public int Occurrence;
    }
}
