using System.Globalization;
using System.Text;

namespace Silksong_Rando_Logic_Manager.Services;

public sealed partial class SceneDumpParser
{
    public const long MaximumBytes = 256L * 1024 * 1024;

    private readonly List<SceneDumpWarning> warnings = [];
    private SceneJsonReader json = null!;

    public Task<SceneDumpReview> ParseAsync(Stream stream, CancellationToken cancellationToken = default) =>
        Task.Run(() => Parse(new AsyncReadStream(stream)), cancellationToken);

    public SceneDumpReview Parse(Stream stream) => ParseCore(stream, false);

    public SceneDumpReview ParseForWorkbench(Stream stream) => ParseCore(stream, true);

    private SceneDumpReview ParseCore(Stream stream, bool readPlacement, bool captureSyntaxValidated = false, bool readFishing = false)
    {
        priorSpawnerHierarchy = null;
        ArgumentNullException.ThrowIfNull(stream);
        if (stream.CanSeek && stream.Length - stream.Position > MaximumBytes)
        {
            throw new SceneDumpTooLargeException(MaximumBytes);
        }

        warnings.Clear();
        placement = readPlacement ? new(ReferenceEqualityComparer.Instance) : null;
        placementIdentities = readPlacement ? new() : null;
        checkComponents = readPlacement ? new(ReferenceEqualityComparer.Instance) : null;
        checkFsms = readPlacement ? new(ReferenceEqualityComparer.Instance) : null;
        checkComponentClaims = readPlacement ? new(ReferenceEqualityComparer.Instance) : null;
        checkOwnerClaims = readPlacement ? new(ReferenceEqualityComparer.Instance) : null;
        fishingFsms = readFishing ? new(ReferenceEqualityComparer.Instance) : null;
        fishingIncompleteChildren = readFishing ? [] : null;

        using var limited = new ByteLimitedStream(stream, MaximumBytes);
        using var text = new StreamReader(limited, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 8192, leaveOpen: true);
        json = new SceneJsonReader(text, observeScopedSyntax: readPlacement && !captureSyntaxValidated);

        json.Expect('{');
        string sceneName = string.Empty;
        string? dumpStage = null;
        SceneMapContextEvidence? mapContext = null;
        var roots = new List<SceneDumpObject>();
        bool hasSceneName = false, hasRoots = false, hasCaptureArray = false, reliablePlacementRoot = true;
        bool hasDumpStage = false, hasMapContext = false, repeatedBoundsContainer = false, repeatedSceneName = false;
        var observeFishingLegacySyntax = readFishing && !captureSyntaxValidated;
        bool reliableFishingSnapshot = true;
        while (!json.TryConsume('}'))
        {
            // Read the key as a standalone string witness, including the
            // hierarchy key, before opening any value/owner scopes.
            if (observeFishingLegacySyntax) json.BeginScopedSyntax();
            var property = json.ReadPropertyName();
            if (observeFishingLegacySyntax) reliableFishingSnapshot &= json.EndScopedSyntax();
            json.Expect(':');
            // A permissive value reader can swallow a competing root member.
            // Observe every value except the hierarchy, which owns its scopes.
            var observeMember = observeFishingLegacySyntax && property != "rootObjects";
            if (observeMember) json.BeginScopedSyntax();
            switch (property)
            {
                case "name":
                    reliablePlacementRoot &= !hasSceneName;
                    repeatedSceneName |= hasSceneName;
                    hasSceneName = true;
                    sceneName = json.ReadNullableString() ?? string.Empty;
                    break;
                case "dumpStage":
                    repeatedBoundsContainer |= hasDumpStage;
                    hasDumpStage = true;
                    dumpStage = json.ReadNullableString();
                    break;
                case "rootObjects":
                    reliablePlacementRoot &= !hasRoots;
                    hasRoots = true;
                    hasCaptureArray |= json.Peek() == '[';
                    roots = ParseObjects("rootObjects", out var reliableRoots,
                        observeFishingLegacySyntax, out var reliableFishingHierarchy);
                    reliablePlacementRoot &= reliableRoots;
                    reliableFishingSnapshot &= reliableFishingHierarchy;
                    break;
                case "mapContext":
                    repeatedBoundsContainer |= hasMapContext;
                    hasMapContext = true;
                    mapContext = ParseMapContext(readFishing);
                    break;
                case "sceneLoad" or "sceneReady" when readPlacement:
                    throw new SceneDumpParseException("A combined capture cannot contain legacy snapshot fields at its top level.");
                default:
                    json.SkipValue();
                    break;
            }

            if (observeMember) reliableFishingSnapshot &= json.EndScopedSyntax();
            var separator = json.TryConsume(',');
            if (observeFishingLegacySyntax)
                reliableFishingSnapshot &= separator == (json.Peek() != '}');
        }

        json.EnsureEnd();
        if (readPlacement && !hasCaptureArray)
            throw new SceneDumpParseException("Expected a scene snapshot with a rootObjects array, not a map manifest or other JSON document.");
        var trustedPlacementRoot = reliablePlacementRoot && hasRoots && hasSceneName && ReadableIdentity(sceneName);
        if (!trustedPlacementRoot) placementIdentities = null;
        for (var index = 0; index < roots.Count; index++)
        {
            AssignContext(roots[index], null, 0, index.ToString(CultureInfo.InvariantCulture));
        }

        AssignEnemyIdentityPaths(roots, null);
        var review = new SceneDumpReview(sceneName, roots, warnings.ToArray(), VerifiedSceneUnitSize(sceneName, dumpStage, mapContext))
        {
            BoundsCandidate = readPlacement && !repeatedBoundsContainer
                ? ReadBoundsCandidate(dumpStage, mapContext, !repeatedSceneName && ReadableIdentity(sceneName) ? sceneName : null)
                : null
        };
        ScenePlacementWorldResolver.Apply(review);
        SceneEnemySpawnNotesResolver.Apply(review);
        if (readFishing) ResolveFishing(review,
            trustedPlacementRoot && reliableFishingSnapshot && !repeatedBoundsContainer ? mapContext : null);
        return review;
    }

    private SceneMapContextEvidence? ParseMapContext(bool readFishing)
    {
        if (!json.TryConsume('{'))
        {
            json.SkipValue();
            return null;
        }

        var evidence = new SceneMapContextEvidence();
        while (!json.TryConsume('}'))
        {
            var property = json.ReadPropertyName();
            json.Expect(':');
            switch (property)
            {
                case "metadata": evidence.Observe(MapField.Metadata); ParseMapMetadata(evidence, readFishing); break;
                case "gameMapCurrentSceneSize": evidence.Observe(MapField.CurrentSize); ParseMapCurrentSceneSize(evidence); break;
                case "gameMapCurrentSceneSizeValid": evidence.Observe(MapField.CurrentValid); evidence.CurrentSizeValid = json.ReadNullableBoolean(); break;
                case "mapMatchStatus": evidence.Observe(MapField.MatchStatus); evidence.MapMatchStatus = json.ReadNullableString(); break;
                case "selectedMapSceneName": evidence.Observe(MapField.SelectedName); evidence.SelectedMapSceneName = json.ReadNullableString(); break;
                case "selectedMapScene": evidence.Observe(MapField.SelectedScene); ParseSelectedMapScene(evidence, readFishing); break;
                case "mapMatchCount" when readFishing:
                    evidence.Observe(MapField.MatchCount);
                    evidence.MapMatchCount = json.ReadSkippedInt();
                    break;
                case "mapMatches" when readFishing:
                    evidence.Observe(MapField.Matches);
                    evidence.MapMatch = ParseFishingMapMatches();
                    break;
                case "selectedMapSceneInstanceId" when readFishing:
                    evidence.Observe(MapField.SelectedInstance);
                    evidence.SelectedMapSceneId = json.ReadSkippedInt();
                    break;
                case "error" when readFishing: evidence.MapZoneExportError = true; json.SkipValue(); break;
                default: json.SkipValue(); break;
            }

            json.TryConsume(',');
        }

        return evidence;
    }

    private void ParseMapMetadata(SceneMapContextEvidence evidence, bool readFishing)
    {
        if (!json.TryConsume('{'))
        {
            json.SkipValue();
            return;
        }

        while (!json.TryConsume('}'))
        {
            var property = json.ReadPropertyName();
            json.Expect(':');
            if (property == "activeSceneName")
            {
                evidence.Observe(MapField.ActiveName);
                evidence.ActiveSceneName = json.ReadNullableString();
            }
            else if (readFishing && property == "gameVersion")
            {
                evidence.Observe(MapField.GameVersion);
                evidence.GameVersion = json.ReadSkippedText();
            }
            else if (readFishing && property == "error")
            {
                evidence.MapZoneExportError = true;
                json.SkipValue();
            }
            else json.SkipValue();
            json.TryConsume(',');
        }
    }

    private void ParseMapCurrentSceneSize(SceneMapContextEvidence evidence)
    {
        if (!json.TryConsume('{'))
        {
            json.SkipValue();
            return;
        }

        double? width = null, height = null;
        bool sawX = false, sawY = false, repeatedAxis = false;
        while (!json.TryConsume('}'))
        {
            var property = json.ReadPropertyName();
            json.Expect(':');
            if (property == "x")
            {
                repeatedAxis |= sawX;
                sawX = true;
                evidence.CurrentWidth = width = json.ReadNullableDouble();
            }
            else if (property == "y")
            {
                repeatedAxis |= sawY;
                sawY = true;
                evidence.CurrentHeight = height = json.ReadNullableDouble();
            }
            else json.SkipValue();
            json.TryConsume(',');
        }

        // Keep legacy accumulation above for verified-only consumers. A Reconcile
        // candidate must obtain both axes from one size object, once per axis.
        evidence.CurrentSizePair = !repeatedAxis && width is { } x && height is { } y && SceneBounds.HasUsableScales(x, y)
            ? (x, y) : null;
    }

    private void ParseSelectedMapScene(SceneMapContextEvidence evidence, bool readFishing)
    {
        if (!json.TryConsume('{'))
        {
            json.SkipValue();
            return;
        }

        while (!json.TryConsume('}'))
        {
            var property = json.ReadPropertyName();
            json.Expect(':');
            if (property == "sceneSize")
            {
                evidence.Observe(MapField.SceneSize);
                ParseSelectedSceneSize(evidence);
            }
            else if (readFishing) ParseFishingMapMember(evidence, property);
            else json.SkipValue();
            json.TryConsume(',');
        }
    }

    private void ParseSelectedSceneSize(SceneMapContextEvidence evidence)
    {
        if (!json.TryConsume('{'))
        {
            json.SkipValue();
            return;
        }

        while (!json.TryConsume('}'))
        {
            var property = json.ReadPropertyName();
            json.Expect(':');
            if (property == "preferred")
            {
                evidence.Observe(MapField.PreferredSize);
                ParsePreferredSceneSize(evidence);
            }
            else json.SkipValue();
            json.TryConsume(',');
        }
    }

    private void ParsePreferredSceneSize(SceneMapContextEvidence evidence)
    {
        if (!json.TryConsume('{'))
        {
            json.SkipValue();
            return;
        }

        while (!json.TryConsume('}'))
        {
            var property = json.ReadPropertyName();
            json.Expect(':');
            switch (property)
            {
                case "sceneName": evidence.Observe(MapField.PreferredName); evidence.PreferredSceneName = json.ReadNullableString(); break;
                case "width": evidence.Observe(MapField.PreferredWidth); evidence.PreferredWidth = json.ReadNullableDouble(); break;
                case "height": evidence.Observe(MapField.PreferredHeight); evidence.PreferredHeight = json.ReadNullableDouble(); break;
                case "authoritativeForGameplayConversion": evidence.Observe(MapField.PreferredAuthority); evidence.PreferredAuthoritative = json.ReadNullableBoolean(); break;
                default: json.SkipValue(); break;
            }

            json.TryConsume(',');
        }
    }

    private static SceneUnitSize? VerifiedSceneUnitSize(string sceneName, string? dumpStage, SceneMapContextEvidence? evidence)
    {
        if (evidence is not { CurrentWidth: { } width, CurrentHeight: { } height, PreferredWidth: { } preferredWidth, PreferredHeight: { } preferredHeight } ||
            !string.Equals(dumpStage, "sceneReady", StringComparison.Ordinal) ||
            !string.Equals(sceneName, evidence.ActiveSceneName, StringComparison.Ordinal) ||
            !string.Equals(sceneName, evidence.SelectedMapSceneName, StringComparison.Ordinal) ||
            !string.Equals(sceneName, evidence.PreferredSceneName, StringComparison.Ordinal) ||
            evidence.CurrentSizeValid is not true ||
            !string.Equals(evidence.MapMatchStatus, "unambiguous", StringComparison.Ordinal) ||
            evidence.PreferredAuthoritative is not true ||
            !double.IsFinite(width) || !double.IsFinite(height) || width <= 0 || height <= 0 ||
            width != preferredWidth || height != preferredHeight)
        {
            return null;
        }

        return new SceneUnitSize(width, height);
    }

    private static SceneDumpBoundsCandidate? ReadBoundsCandidate(string? dumpStage, SceneMapContextEvidence? evidence, string? dumpSceneName)
    {
        if (dumpStage != ReadyStage || evidence?.CurrentSizePair is not { } pair || evidence.HasRepeated(MapField.CurrentSize))
            return null;

        const MapField preferredPath = MapField.SelectedScene | MapField.SceneSize | MapField.PreferredSize;
        var active = Identity(evidence.ActiveSceneName, MapField.Metadata | MapField.ActiveName);
        var selected = Identity(evidence.SelectedMapSceneName, MapField.SelectedName);
        var preferred = Identity(evidence.PreferredSceneName, preferredPath | MapField.PreferredName);
        var status = evidence.HasRepeated(MapField.MatchStatus) ? null : evidence.MapMatchStatus;
        var mapSize = active is not null && status == "unambiguous" && selected == active && preferred == active &&
            !evidence.HasRepeated(MapField.PreferredWidth | MapField.PreferredHeight | MapField.PreferredAuthority) && evidence.PreferredAuthoritative is true &&
            evidence is { PreferredWidth: { } mapWidth, PreferredHeight: { } mapHeight } &&
            SceneBounds.HasUsableScales(mapWidth, mapHeight)
            ? new SceneUnitSize(mapWidth, mapHeight) : null;
        return new(new(pair.Width, pair.Height), dumpSceneName, active, selected, preferred, status, mapSize,
            evidence.HasRepeated(MapField.CurrentValid) ? null : evidence.CurrentSizeValid);

        string? Identity(string? value, MapField fields) =>
            !evidence.HasRepeated(fields) && ReadableIdentity(value) ? value : null;
    }

    private List<SceneDumpObject> ParseObjects(string context, out bool reliable,
        bool observeFishingLegacySyntax, out bool reliableFishingHierarchy)
    {
        reliable = true;
        reliableFishingHierarchy = true;
        var objects = new List<SceneDumpObject>();
        if (!json.TryConsume('['))
        {
            Warn(context, "Expected an array.");
            reliable = false;
            reliableFishingHierarchy = false;
            json.SkipValue();
            return objects;
        }

        var index = 0;
        while (!json.TryConsume(']'))
        {
            if (json.Peek() != '{')
            {
                Warn($"{context}[{index}]", "Expected an object.");
                reliable = false;
                json.SkipValue();
            }
            else
            {
                objects.Add(ParseObject($"{context}[{index}]", observeFishingLegacySyntax, out var reliableOwnerHierarchy));
                reliableFishingHierarchy &= reliableOwnerHierarchy;
            }

            index++;
            var separator = json.TryConsume(',');
            // Check the array's separators without wrapping the object readers
            // in an observer that would replace their own scoped syntax proof.
            if (observeFishingLegacySyntax)
                reliableFishingHierarchy &= separator == (json.Peek() != ']');
        }

        reliableFishingHierarchy &= reliable;
        return objects;
    }

    private SceneDumpObject ParseObject(string context, bool observeFishingLegacySyntax, out bool reliableFishingHierarchy)
    {
        json.BeginScopedSyntax();
        json.Expect('{');
        var name = string.Empty;
        string? tag = null;
        int? layer = null;
        bool? activeSelf = null;
        bool? activeInHierarchy = null;
        ScenePosition? worldPosition = null;
        ScenePosition? localPosition = null;
        var components = new List<SceneDumpComponent>();
        var children = new List<SceneDumpObject>();
        bool componentsReliable = false, childrenReliable = false, exportError = false, placementPoint = false;
        bool reliableFishingChildren = true;
        bool placementObject = true, seenPlacementTransform = false;
        bool sleepingFleaRescue = false;
        var fleaActor = placement is null ? null : new FleaFields("activeSelf", "activeInHierarchy", "components");
        int? instanceId = null;
        var members = new HashSet<string>(StringComparer.Ordinal);
        List<string>? checkNames = checkOwnerClaims is null ? null : [];
        List<int?>? checkLocators = checkOwnerClaims is null ? null : [];
        List<SceneDumpComponent>? checkOwners = checkOwnerClaims is null ? null : [];
        bool checkUnknownComponents = false, validCheckOwner = true, uniqueComponentArray = true;
        string? checkScene = null;

        while (!json.TryConsume('}'))
        {
            var property = json.ReadPropertyName();
            json.Expect(':');
            fleaActor?.Observe(property);
            var firstMember = members.Add(property);
            if (!firstMember)
            {
                exportError = true;
                if (property == "components") uniqueComponentArray = false;
                if (property is "instanceId" or "name" or "components" or "children") placementObject = false;
            }
            switch (property)
            {
                case "instanceId":
                    instanceId = json.ReadNullableInt();
                    checkLocators?.Add(instanceId);
                    if (instanceId is int id and not 0 && placementIdentities is { } identities)
                        identities.CaptureClaims[id] = identities.CaptureClaims.GetValueOrDefault(id) + 1;
                    break;
                case "name":
                    name = json.ReadNullableString() ?? string.Empty;
                    checkNames?.Add(name);
                    break;
                case "tag":
                    tag = json.ReadNullableString();
                    break;
                case "layer":
                    layer = json.ReadNullableInt();
                    break;
                case "activeSelf":
                    activeSelf = json.ReadNullableBoolean();
                    break;
                case "activeInHierarchy":
                    activeInHierarchy = json.ReadNullableBoolean();
                    break;
                case "transform":
                    (worldPosition, localPosition) = ParseTransform($"{context}.transform", out var pointReliable);
                    placementPoint = !seenPlacementTransform && pointReliable;
                    seenPlacementTransform = true;
                    break;
                case "components":
                    components = ParseComponents($"{context}.components", out componentsReliable, out sleepingFleaRescue);
                    checkOwners?.AddRange(components);
                    checkUnknownComponents |= !componentsReliable;
                    break;
                case "children":
                    var childArrayOwner = json.SuspendSaltsporeChildren();
                    children = ParseObjects($"{context}.children", out childrenReliable,
                        observeFishingLegacySyntax, out var reliableChildHierarchy);
                    json.ResumeSaltsporeChildren(childArrayOwner);
                    reliableFishingChildren &= firstMember && childrenReliable && reliableChildHierarchy;
                    break;
                case "scene" when checkOwnerClaims is not null:
                    var sceneShape = new WorldDataEvidence();
                    string? scene = null;
                    WorldMembers(sceneShape, member =>
                    {
                        if (member == "name") scene = WorldText(sceneShape);
                        else json.SkipValue();
                    });
                    checkScene = firstMember && !sceneShape.Invalid && !sceneShape.HasExportError ? scene : null;
                    break;
                case "error":
                    exportError = true;
                    validCheckOwner = false;
                    placementObject = false;
                    json.SkipValue();
                    break;
                default:
                    json.SkipValue();
                    break;
            }

            json.TryConsume(',');
        }
        var readableSaltsporeOwner = json.EndScopedSyntax();
        // An observed empty children array is valid; an absent array is not
        // proof. The strict scan replaces grammar, not this hierarchy evidence.
        reliableFishingHierarchy = childrenReliable && reliableFishingChildren &&
            (!observeFishingLegacySyntax || readableSaltsporeOwner);

        if (string.IsNullOrWhiteSpace(name))
        {
            Warn(context, "Object name is missing.");
        }

        if (worldPosition is null && localPosition is null)
        {
            Warn(context, "Transform position data is missing.");
        }

        var node = new SceneDumpObject(name, tag, layer, activeSelf, activeInHierarchy, worldPosition, localPosition, components, children)
        { HasReliableFillerEvidence = componentsReliable && childrenReliable && !exportError,
          CaptureInstanceId = instanceId, HasReliableWorldIdentity = !exportError && !string.IsNullOrWhiteSpace(name),
          HasReliableWorldComponents = componentsReliable && !exportError,
          HasReliableActivity = !exportError,
          HasSleepingFleaRescue = componentsReliable && fleaActor is { Invalid: false } && activeSelf is true && activeInHierarchy is true &&
              sleepingFleaRescue };
        if (placementIdentities is { } capture)
            capture.Objects.Add(node.Id, new(placementObject && componentsReliable && childrenReliable &&
                instanceId is int and not 0 && !string.IsNullOrWhiteSpace(name) && !IsMissingEvidence(name), placementPoint));
        if (!childrenReliable) fishingIncompleteChildren?.Add(node.Id);
        if (checkOwnerClaims is not null)
            checkOwnerClaims.Add(node, new(checkNames!, checkLocators!, checkOwners!,
                checkUnknownComponents || !members.Contains("components"), uniqueComponentArray, validCheckOwner, checkScene,
                readableSaltsporeOwner));
        return node;
    }

    private (ScenePosition? World, ScenePosition? Local) ParseTransform(string context, out bool placementPoint)
    {
        placementPoint = false;
        if (!json.TryConsume('{'))
        {
            Warn(context, "Expected an object.");
            json.SkipValue();
            return (null, null);
        }

        ScenePosition? world = null;
        ScenePosition? local = null;
        bool seenWorld = false, badWorld = false;
        while (!json.TryConsume('}'))
        {
            var property = json.ReadPropertyName();
            json.Expect(':');
            if (property == "position")
            {
                badWorld |= seenWorld;
                seenWorld = true;
                world = ParsePosition($"{context}.position", out placementPoint);
            }
            else if (property == "localPosition")
            {
                local = ParsePosition($"{context}.localPosition", out _);
            }
            else
            {
                badWorld |= property == "error";
                json.SkipValue();
            }

            json.TryConsume(',');
        }

        placementPoint &= !badWorld;
        return (world, local);
    }

    private ScenePosition? ParsePosition(string context, out bool placementPoint)
    {
        placementPoint = false;
        if (!json.TryConsume('{'))
        {
            Warn(context, "Expected an object.");
            json.SkipValue();
            return null;
        }

        double? x = null;
        double? y = null;
        double? z = null;
        bool seenX = false, seenY = false, badXY = false;
        while (!json.TryConsume('}'))
        {
            var property = json.ReadPropertyName();
            json.Expect(':');
            switch (property)
            {
                case "x": badXY |= seenX; seenX = true; x = json.ReadNullableDouble(); break;
                case "y": badXY |= seenY; seenY = true; y = json.ReadNullableDouble(); break;
                case "z": z = json.ReadNullableDouble(); break;
                default: badXY |= property == "error"; json.SkipValue(); break;
            }

            json.TryConsume(',');
        }

        if (x is null && y is null && z is null)
        {
            Warn(context, "Coordinate values are missing.");
        }

        placementPoint = !badXY && x is double px && y is double py && double.IsFinite(px) && double.IsFinite(py);
        return new ScenePosition(x, y, z);
    }

    private List<SceneDumpComponent> ParseComponents(string context, out bool reliable, out bool sleepingFleaRescue)
    {
        reliable = true;
        sleepingFleaRescue = false;
        var components = new List<SceneDumpComponent>();
        if (!json.TryConsume('['))
        {
            Warn(context, "Expected an array.");
            reliable = false;
            json.SkipValue();
            return components;
        }

        var index = 0;
        var fleaClaims = new FleaClaimSet();
        while (!json.TryConsume(']'))
        {
            if (json.Peek() != '{')
            {
                Warn($"{context}[{index}]", "Expected an object.");
                reliable = false;
                json.SkipValue();
            }
            else
            {
                components.Add(ParseComponent($"{context}[{index}]", out var fleaClaim, out var provesFleaRescue));
                fleaClaims.Observe(fleaClaim, provesFleaRescue);
            }

            index++;
            json.TryConsume(',');
        }

        sleepingFleaRescue = fleaClaims.UniqueProof;
        return components;
    }

    private SceneDumpComponent ParseComponent(string context, out FleaClaim fleaClaim, out bool provesFleaRescue)
    {
        json.Expect('{');
        var type = string.Empty;
        var evidence = new SceneComponentEvidence();
        var members = new HashSet<string>(StringComparer.Ordinal);
        var fleaComponent = placement is null ? null : new FleaFields("type", "data");
        var fleaOuterType = new FleaIdentity();
        List<FleaComponentData>? fleaData = fleaComponent is null ? null : [];
        if (fleaComponent is not null) evidence.FleaData = new("$type", "fsm");
        bool seenPlayMaker = false;
        CheckFields? checkFields = null;
        List<string?>? checkTypes = checkComponentClaims is null ? null : [];
        evidence.CheckInnerTypes = checkComponentClaims is null ? null : [];
        bool ambiguousCheckOwner = false;
        while (!json.TryConsume('}'))
        {
            var property = json.ReadPropertyName();
            json.Expect(':');
            fleaComponent?.Observe(property);
            ambiguousCheckOwner |= ((property is "type" or "data") && members.Contains(property)) || property == "error";
            if (!members.Add(property)) { evidence.Filler.Invalid = true; evidence.NotesRootInvalid = true; evidence.ConditionHeaderInvalid = true; evidence.PickupInvalid = true; }
            if (property == "type")
            {
                type = json.ReadNullableString() ?? string.Empty;
                checkTypes?.Add(type);
                seenPlayMaker |= type == "PlayMakerFSM";
                if (fleaComponent is not null) fleaOuterType.Observe(type, "PlayMakerFSM");
            }
            else if (property == "data")
            {
                var dataClaim = fleaData is null ? null : new FleaComponentData();
                if (dataClaim is not null) fleaData!.Add(dataClaim);
                evidence.CheckDataObject = json.Peek() == '{';
                checkFields = checkComponents is not null && (type.Length == 0 || CheckComponentFields.ContainsKey(type) ||
                    fishingFsms is not null && type is (FishingRegion or FishingLava))
                    ? new("component", type.Length == 0 ? null : type, fishingFsms is not null) : null;
                var fsmCount = evidence.CheckFsmDeclarations;
                ScanComponentData(evidence, false, true, $"{context}.data", fleaDataClaim: dataClaim, check: checkFields);
                if (checkFsms is not null && fsmCount == evidence.CheckFsmDeclarations)
                    evidence.CheckFsmNameUnknown = true;
            }
            else
            {
                if (property == "error") { evidence.Filler.Invalid = true; evidence.NotesRootInvalid = true; evidence.ConditionHeaderInvalid = true; evidence.PickupInvalid = true; }
                json.SkipValue();
            }

            json.TryConsume(',');
        }

        if (string.IsNullOrWhiteSpace(type))
        {
            Warn(context, "Component type is missing.");
        }

        evidence.Filler.Invalid |= evidence.World.HasExportError;
        fleaClaim = FleaClaim.Different;
        if (fleaData is { Count: 0 } && fleaOuterType.Claim != FleaClaim.Different)
            fleaClaim = FleaClaim.Possible;
        if (fleaData is not null)
            foreach (var data in fleaData)
            {
                var claim = data.Claim(fleaOuterType);
                if (claim == FleaClaim.Matching) { fleaClaim = claim; break; }
                if (claim == FleaClaim.Possible) fleaClaim = claim;
            }
        provesFleaRescue = fleaClaim == FleaClaim.Matching && type == "PlayMakerFSM" && fleaComponent is { Invalid: false } &&
            evidence.FleaData is { Invalid: false } &&
            evidence.Filler.DataType == "PlayMakerFSM" && evidence.HasSleepingFleaRescue;
        var component = new SceneDumpComponent(
            type,
            type.StartsWith("Persistent", StringComparison.Ordinal) ? evidence.ItemDataId : null,
            evidence.TargetScene,
            evidence.EntryPoint,
            type == "HealthManager" && evidence.IsPartOfSendToTarget is true && evidence.DamageTargetType == "HealthManager",
            type is "EnemyDeathEffectsRegular" or "EnemyDeathEffectsNoEffect" ? evidence.DirectJournal.Names.ToArray()
                : type == "PlayMakerFSM" ? evidence.FsmJournal.Names.ToArray() : [],
            type is "EnemyDeathEffectsRegular" or "EnemyDeathEffectsNoEffect" ? evidence.DirectJournal.Malformed
                : type == "PlayMakerFSM" && evidence.FsmJournal.Malformed)
        { IsArchipelagoLocationPickup = type == "CollectableItemPickup" && evidence.PickupDataObject &&
              evidence.PickupItemObject && evidence.PickupTypeMatched && !evidence.PickupInvalid,
          HasReliableFillerEvidence = evidence.Filler.DataPresent && !evidence.Filler.Invalid,
          ConditionalFillerEligible = evidence.Filler.Eligible(type),
          WorldEvidence = FinishWorldEvidence(type, evidence),
          EnemyConditionEvidence = FinishEnemyConditionEvidence(type, evidence),
          HasPersistenceContext = type == "PersistentBoolItem" && !evidence.ConditionHeaderInvalid,
          HasIncompletePersistenceEvidence = type == "PersistentBoolItem" && !evidence.ConditionHeaderInvalid &&
              !evidence.PersistenceComplete,
          HasReliableConditionCoverage = !evidence.ConditionHeaderInvalid && !string.IsNullOrWhiteSpace(type) && !IsMissingEvidence(type),
          IsCapturedDead = type == "HealthManager" && evidence.IsDead == true,
          FsmBreakActivations = type == "PlayMakerFSM" && !evidence.NotesRootInvalid && !evidence.ConditionHeaderInvalid &&
              (evidence.Filler.DataType is null or "PlayMakerFSM") ? evidence.FsmBreakActivations : [],
          FsmBooleanNames = type == "PlayMakerFSM" && evidence.Filler.DataPresent && evidence.Filler.ObjectData &&
              !evidence.Filler.Invalid && !evidence.NotesRootInvalid && !evidence.ConditionHeaderInvalid && !evidence.World.Invalid &&
              (evidence.Filler.DataType is null or "PlayMakerFSM") ? evidence.FsmBooleanNames.ToArray() : [] };
        if (placement is not null && evidence.Placement is { } facts && type == "PlayMakerFSM" &&
            !evidence.NotesRootInvalid && !evidence.ConditionHeaderInvalid &&
            (evidence.Filler.DataType is null or "PlayMakerFSM"))
            placement.Add(component, facts);
        if (placementIdentities is { } identities && (seenPlayMaker || evidence.PlacementFsmCount != 0))
            identities.Fsms.Add(component, new(evidence.PlacementFsmNames,
                evidence.PlacementFsmNames.Count == 0 || evidence.PlacementFsmNames.Count != evidence.PlacementFsmCount ||
                evidence.PlacementFsmNames.Any(string.IsNullOrWhiteSpace)));
        if (checkComponentClaims is not null)
        {
            var claim = new CheckComponentClaim(checkTypes!, evidence.CheckInnerTypes!, evidence.CheckDataObject &&
                !ambiguousCheckOwner && !evidence.CheckInnerError, evidence.PlacementFsmNames, evidence.CheckFsmNameUnknown);
            checkComponentClaims.Add(component, claim);
            if (claim.Proves(type))
            {
                if (checkFields is { Object: true, Error: false } && checkFields.String("$type") == type)
                    checkComponents!.Add(component, checkFields);
                // Parse every declaration for its claims, but duplicated
                // data.fsm members (including malformed ones) cannot supply a fact.
                if (type == "PlayMakerFSM" && evidence.CheckFsmDeclarations == 1 && evidence.CheckFsm is { } checkFsm)
                    checkFsms!.Add(component, checkFsm);
                if (type == "PlayMakerFSM" && evidence.CheckFsmDeclarations == 1 && evidence.FishingFsm is { } fishingFsm)
                    fishingFsms!.Add(component, fishingFsm);
            }
        }
        return component;
    }

    private bool ScanComponentData(SceneComponentEvidence evidence, bool insideItemData, bool isComponentDataRoot, string context,
        FillerShape? shape = null, bool isDataType = false, PickupCaptureScope pickupScope = PickupCaptureScope.None,
         PersistenceCaptureScope persistenceScope = PersistenceCaptureScope.None, FleaComponentData? fleaDataClaim = null,
         CheckFields? check = null)
    {
        if (isDataType && json.Peek() != '"') fleaDataClaim?.Type.Observe(null, "PlayMakerFSM");
        if (isDataType && json.Peek() != '"') evidence.CheckInnerTypes?.Add(null);
        // Observe only data.item.type alongside the ordinary scan; never substitute a
        // reference parser that skips existing filler/world/Notes or identity extraction.
        if ((isComponentDataRoot || pickupScope == PickupCaptureScope.Item) && json.Peek() != '{')
            evidence.PickupInvalid = true;
        if (pickupScope == PickupCaptureScope.ItemType && json.Peek() != '"') evidence.PickupInvalid = true;
        // New documentary guards are isolated from the legacy scanner outcomes.
        if (((isComponentDataRoot || persistenceScope == PersistenceCaptureScope.ItemData) && json.Peek() != '{') ||
            ((isDataType || persistenceScope == PersistenceCaptureScope.ItemType) && json.Peek() != '"') ||
            (persistenceScope == PersistenceCaptureScope.Value && json.Peek() is not ('t' or 'f')))
            evidence.PersistenceInvalid = true;
        if (json.TryConsume('{'))
        {
            if (isComponentDataRoot) evidence.PersistenceDataObject = true;
            if (check is not null) check.Object = true;
            if (persistenceScope == PersistenceCaptureScope.ItemData) evidence.PersistenceItemObject = true;
            if (isComponentDataRoot) evidence.PickupDataObject = true;
            if (pickupScope == PickupCaptureScope.Item) evidence.PickupItemObject = true;
            if (isComponentDataRoot) { evidence.Filler.DataPresent = true; evidence.Filler.ObjectData = true; }
            var valid = shape is null || shape.Kind == FillerValueKind.Object;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            while (!json.TryConsume('}'))
            {
                var property = json.ReadPropertyName();
                json.Expect(':');
                var checkChild = check?.Observe(property);
                if (!seen.Add(property)) { valid = false; evidence.Filler.Invalid = true; if (isComponentDataRoot) evidence.NotesRootInvalid = true; if (isComponentDataRoot || pickupScope == PickupCaptureScope.Item) evidence.PickupInvalid = true; if (isComponentDataRoot || persistenceScope == PersistenceCaptureScope.ItemData) evidence.PersistenceInvalid = true; }
                if (property == "error") { evidence.Filler.Invalid = true; if (isComponentDataRoot) evidence.NotesRootInvalid = true; if (isComponentDataRoot || pickupScope == PickupCaptureScope.Item) evidence.PickupInvalid = true; }
                if (property == "error" && (isComponentDataRoot || persistenceScope == PersistenceCaptureScope.ItemData)) evidence.PersistenceInvalid = true;
                if (isComponentDataRoot && property == "error") evidence.CheckInnerError = true;
                FillerShape? childShape = null;
                if (isComponentDataRoot)
                {
                    evidence.FleaData?.Observe(property);
                    if (fleaDataClaim is not null && property == "error") fleaDataClaim.ExportError = true;
                    evidence.Filler.Fields.Add(property);
                    FillerFields.TryGetValue(property, out childShape);
                }
                else if (shape is not null && (shape.Fields is null || !shape.Fields.TryGetValue(property, out childShape))) valid = false;
                if (isComponentDataRoot && property == "journalRecord")
                {
                    if (json.Peek() == 'n') json.SkipValue();
                    else AddJournal(evidence.DirectJournal, ParseReference(capture: checkChild));
                }
                else if (isComponentDataRoot && property == "isPartOfSendToTarget")
                {
                    evidence.IsPartOfSendToTarget = json.ReadNullableBoolean();
                }
                else if (isComponentDataRoot && property == "sendDamageTo")
                {
                    evidence.DamageTargetType = ParseReference().Type;
                }
                else if (isComponentDataRoot && property == "isDead" && json.Peek() is 't' or 'f')
                {
                    evidence.IsDead = json.ReadNullableBoolean();
                }
                else if (isComponentDataRoot && property == "fsm")
                {
                    var fsmIdentity = fleaDataClaim is null ? null : new FleaFsmIdentity();
                    if (fsmIdentity is not null) fleaDataClaim!.Fsms.Add(fsmIdentity);
                    ParseFsm(evidence, fsmIdentity);
                }
                else if (isComponentDataRoot && ReadWorldField(property, evidence))
                {
                }
                else if (property == "targetScene")
                {
                    evidence.TargetScene ??= json.ReadNullableString();
                }
                else if (property == "entryPoint")
                {
                    evidence.EntryPoint ??= json.ReadNullableString();
                }
                else if (insideItemData && property == "ID")
                {
                    // Consume even when an earlier recursive ID won identity selection.
                    var id = json.ReadNullableString();
                    evidence.ItemDataId ??= id;
                    if (persistenceScope == PersistenceCaptureScope.ItemData) evidence.PersistenceId = id;
                    if (checkChild is not null && !IsMissingEvidence(id)) checkChild.Text = id;
                }
                else if (check is { IsSaltsporeReference: true } && property == "instanceId" &&
                    checkChild is not null && json.Peek() is ('-' or >= '0' and <= '9'))
                {
                    checkChild.Number = SaltsporeLocator(json.ReadSkippedScalar());
                }
                else
                {
                    var childValid = ScanComponentData(evidence, insideItemData || property == "itemData", false, $"{context}.{property}",
                        childShape, isComponentDataRoot && property == "$type",
                        isComponentDataRoot && property == "item" ? PickupCaptureScope.Item :
                            pickupScope == PickupCaptureScope.Item ? property == "type" ? PickupCaptureScope.ItemType : PickupCaptureScope.ItemField :
                            isComponentDataRoot && property == "$type" ? PickupCaptureScope.ItemField : PickupCaptureScope.None,
                        isComponentDataRoot && property == "itemData" ? PersistenceCaptureScope.ItemData :
                            persistenceScope == PersistenceCaptureScope.ItemData && property == "$type" ? PersistenceCaptureScope.ItemType :
                            persistenceScope == PersistenceCaptureScope.ItemData && property == "Value" ? PersistenceCaptureScope.Value : PersistenceCaptureScope.None,
                         isComponentDataRoot && property == "$type" ? fleaDataClaim : null, checkChild);
                    valid &= childValid;
                    // A supplied root type wrapper must be well-formed even for native data.
                    // Conditional field guards remain admission-only for their owning types.
                    if (isComponentDataRoot && property == "$type" && !childValid) { evidence.Filler.Invalid = true; evidence.NotesRootInvalid = true; }
                    if (isComponentDataRoot && childShape is not null && childValid) evidence.Filler.Valid.Add(property);
                }

                json.TryConsume(',');
            }

            return valid && (shape?.Required is null || shape.Required.All(seen.Contains));
        }

        if (json.TryConsume('['))
        {
            if (isComponentDataRoot) evidence.Filler.DataPresent = true;
            if (check is not null) check.Array = true;
            var valid = shape is null || shape.Kind == FillerValueKind.Array;
            var count = 0;
            while (!json.TryConsume(']'))
            {
                count++;
                valid &= ScanComponentData(evidence, insideItemData, false, context, shape?.Element, check: check?.Element());
                json.TryConsume(',');
            }

            return valid && (shape?.EmptyOnly is not true || count == 0);
        }

        if (isComponentDataRoot && json.Peek() != 'n')
        {
            Warn(context, "Component data is not an object, array, or null.");
        }

        if (json.Peek() == '"')
        {
            var stringValue = json.ReadNullableString();
            if (check is not null && !IsMissingEvidence(stringValue)) check.Text = stringValue;
            if (pickupScope == PickupCaptureScope.ItemType)
                evidence.PickupTypeMatched = stringValue == "SilksongRandomizer.Patches.MinorPickupPatches+ArchipelagoLocationItem";
            if ((pickupScope is PickupCaptureScope.ItemType or PickupCaptureScope.ItemField) && IsMissingEvidence(stringValue))
                evidence.PickupInvalid = true;
            if (IsMissingEvidence(stringValue)) evidence.Filler.Invalid = true;
            if (isDataType)
            {
                evidence.Filler.DataType = stringValue;
                evidence.CheckInnerTypes?.Add(stringValue);
                fleaDataClaim?.Type.Observe(stringValue, "PlayMakerFSM");
            }
            if ((isDataType && stringValue != "PersistentBoolItem") ||
                (persistenceScope == PersistenceCaptureScope.ItemType && stringValue != "PersistentBoolItem+PersistentBoolData"))
                evidence.PersistenceInvalid = true;
            return !isComponentDataRoot && (shape is null || shape.Kind == FillerValueKind.String &&
                !IsMissingEvidence(stringValue) && (shape.ExactString is null || shape.ExactString == stringValue));
        }
        if (isComponentDataRoot) evidence.Filler.Invalid = true;
        if (isDataType) evidence.PersistenceInvalid = true;
        if (persistenceScope == PersistenceCaptureScope.Value && json.Peek() is 't' or 'f')
        {
            evidence.PersistenceValue = json.ReadNullableBoolean();
            if (check is not null) check.Flag = evidence.PersistenceValue;
            return !isComponentDataRoot && shape is null;
        }
        if (shape?.Kind == FillerValueKind.Number)
        {
            var parsed = json.ReadNullableDouble();
            if (check is not null && parsed is double finite && double.IsFinite(finite)) check.Number = finite;
            return parsed is { } number && double.IsFinite(number) &&
                (!shape.IntegerOnly || number is >= int.MinValue and <= int.MaxValue && Math.Truncate(number) == number);
        }
        if (shape?.Kind == FillerValueKind.Boolean)
        {
            var parsed = json.ReadNullableBoolean();
            if (check is not null) check.Flag = parsed;
            return parsed is { } booleanValue && (shape.ExactBoolean is null || booleanValue == shape.ExactBoolean);
        }
        if (json.Peek() == 'n')
        {
            _ = json.ReadNullableString(); // Exact null token, not a missing critical field.
            if (check is not null) check.Null = true;
            return shape is null || shape.Kind == FillerValueKind.Null || shape.Nullable;
        }
        if (check is not null && json.Peek() is ('t' or 'f' or '-' or >= '0' and <= '9'))
        {
            var scalar = json.ReadSkippedScalar();
            if (scalar is "true" or "false") check.Flag = scalar == "true";
            else if (double.TryParse(scalar, NumberStyles.Float, CultureInfo.InvariantCulture, out var finite) &&
                double.IsFinite(finite)) check.Number = finite;
            return !isComponentDataRoot && shape is null;
        }
        json.SkipValue();
        return !isComponentDataRoot && shape is null;
    }

    private void AssignContext(SceneDumpObject node, Guid? parentId, int depth, string path)
    {
        node.ParentId = parentId;
        node.Depth = depth;
        node.HierarchyPath = path;
        for (var index = 0; index < node.Children.Count; index++)
        {
            var child = node.Children[index];
            AssignContext(child, node.Id, depth + 1, $"{path}/{child.Name}[{index}]");
        }
    }

    // EPN1 comparison metadata: all retained siblings, exact names and original source order.
    // Deliberately literal/opaque, not an escaped or executable address. Diagnostic paths stay separate.
    internal static void AssignEnemyIdentityPaths(IEnumerable<SceneDumpObject> siblings, string? parentPath)
    {
        // Flat HTTP captures have no hierarchy-depth limit. Keep recursive preorder
        // semantics with heap-owned sibling frames rather than the process stack.
        var stack = new Stack<(IEnumerator<SceneDumpObject> Nodes, string? ParentPath, Dictionary<string, int> Occurrences)>();
        stack.Push((siblings.GetEnumerator(), parentPath, new(StringComparer.Ordinal)));
        try
        {
            while (stack.Count > 0)
            {
                var frame = stack.Peek();
                if (!frame.Nodes.MoveNext()) { stack.Pop().Nodes.Dispose(); continue; }
                var node = frame.Nodes.Current;
                var index = frame.Occurrences.GetValueOrDefault(node.Name);
                frame.Occurrences[node.Name] = index + 1;
                var segment = IdentitySegment(node.Name, index);
                node.EnemyIdentityPath = frame.ParentPath is null ? segment : $"{frame.ParentPath}/{segment}";
                if (node.Children.Count > 0)
                    stack.Push((node.Children.GetEnumerator(), node.EnemyIdentityPath, new(StringComparer.Ordinal)));
            }
        }
        finally { while (stack.Count > 0) stack.Pop().Nodes.Dispose(); }
    }

    private static string IdentitySegment(string name, int occurrence) =>
        $"\"{name}\"[{occurrence.ToString(CultureInfo.InvariantCulture)}]";

    private void Warn(string path, string message) => warnings.Add(new SceneDumpWarning(path, message));

    private sealed class SceneComponentEvidence
    {
        public FishingFsm? FishingFsm;
        public CheckFsm? CheckFsm;
        public int CheckFsmDeclarations;
        public bool CheckFsmNameUnknown;
        public List<string?>? CheckInnerTypes;
        public bool CheckInnerError;
        public bool CheckDataObject;
        public bool PickupDataObject, PickupItemObject, PickupTypeMatched, PickupInvalid;
        public bool PersistenceDataObject, PersistenceItemObject, PersistenceInvalid;
        public string? PersistenceId;
        public bool? PersistenceValue;
        public bool PersistenceComplete => PersistenceDataObject && PersistenceItemObject && !PersistenceInvalid &&
            !string.IsNullOrWhiteSpace(PersistenceId) && !IsMissingEvidence(PersistenceId) && PersistenceValue is not null;
        public string? ItemDataId { get; set; }
        public string? TargetScene { get; set; }
        public string? EntryPoint { get; set; }
        public bool? IsPartOfSendToTarget { get; set; }
        public bool? IsDead { get; set; }
        public string? DamageTargetType { get; set; }
        public SceneJournalEvidence DirectJournal { get; } = new();
        public SceneJournalEvidence FsmJournal { get; } = new();
        public FillerDataEvidence Filler { get; } = new();
        public WorldDataEvidence World { get; } = new();
        public List<string> FsmBooleanNames { get; } = [];
        public IReadOnlyList<SceneFsmBreakActivation> FsmBreakActivations { get; set; } = [];
        public PlacementFsm? Placement { get; set; }
        public List<string?> PlacementFsmNames { get; } = [];
        public int PlacementFsmCount;
        public bool HasSleepingFleaRescue;
        public FleaFields? FleaData;
        public bool NotesRootInvalid;
        public bool ConditionHeaderInvalid;
    }

    private enum PickupCaptureScope { None, Item, ItemType, ItemField }
    private enum PersistenceCaptureScope { None, ItemData, ItemType, Value }

    private sealed class SceneJournalEvidence
    {
        public List<string> Names { get; } = [];
        public bool Malformed { get; set; }
    }

    // Only the direct component's fsm.states[].actionData is admitted. Each state
    // retains indexed scalar arrays and reference wrappers, never its raw JSON.
    private void ParseFsm(SceneComponentEvidence component, FleaFsmIdentity? fsmIdentity)
    {
        if (placement is not null) component.PlacementFsmCount++;
        if (checkFsms is not null) component.CheckFsmDeclarations++;
        var world = component.World;
        var activationHeader = new WorldDataEvidence();
        string? activeState = null;
        var noGlobalTransitions = false;
        List<ActivationState> activationStates = [];
        var activationVariables = new ActivationVariables();
        var placementHeader = new WorldDataEvidence();
        string? fsmName = null, startState = null;
        var global = new ActivationState();
        List<PlacementState> placementStates = [];
        FishingRouteClaims? fishingRoutes = null;
        var placementStateNames = new HashSet<string>(StringComparer.Ordinal);
        Dictionary<string, CheckState?>? checkStates = checkFsms is null ? null : new(StringComparer.Ordinal);
        List<CheckState>? checkStateClaims = checkFsms is null ? null : [];
        bool unknownCheckStateName = false;
        HashSet<string>? checkHeader = checkFsms is null ? null : new(StringComparer.Ordinal);
        bool validCheckHeader = true;
        int previousFsmNames = component.PlacementFsmNames.Count;
        var flea = placement is null ? null : new FleaRescuePath();
        var fsmFields = WorldMembers(world, property =>
        {
            flea?.ObserveFsmField(property);
            if (checkHeader is not null && property is ("$type" or "name" or "startState" or "variables" or "globalTransitions" or "states" or "error"))
                validCheckHeader &= checkHeader.Add(property) && property != "error";
            if (fsmIdentity is not null && property == "error") fsmIdentity.ExportError = true;
            if (property == "$type")
            {
                var wrapper = WorldText(world);
                fsmIdentity?.Wrapper.Observe(wrapper, "HutongGames.PlayMaker.Fsm");
                if (wrapper != "HutongGames.PlayMaker.Fsm")
                {
                    validCheckHeader = false;
                    world.Invalid = true;
                    activationHeader.Invalid = true;
                    if (flea is not null) flea.Invalid = true;
                }
                return;
            }
            if (property == "activeStateName") { activeState = WorldText(activationHeader, allowEmpty: true); return; }
            if (property == "variables")
            {
                activationVariables = ReadActivationVariables(flea, fishingFsms is not null && fsmName is (null or Splash or Volt));
                return;
            }
            if (property == "handleTriggerEnter2D" && flea is not null)
            {
                flea.HandlesTrigger = WorldBoolean(new()) is true;
                return;
            }
            if (placement is not null && property == "name")
            {
                fsmName = WorldText(placementHeader);
                fsmIdentity?.Name.Observe(fsmName, FleaFsmName);
                component.PlacementFsmNames.Add(fsmName);
                return;
            }
            if (placement is not null && property == "startState") { startState = WorldText(placementHeader); return; }
            if (property == "globalTransitions")
            {
                if (placement is null) noGlobalTransitions = ReadEmptyWorldArray(activationHeader);
                else
                {
                    ReadActivationTransitions(global, flea?.GlobalTouch);
                    noGlobalTransitions = global.TransitionsValid && global.Transitions.Count == 0;
                }
                return;
            }
            if (property != "states") { json.SkipValue(); return; }
            if (fishingFsms is not null && fsmName is (null or Splash)) fishingRoutes = new();
            if (checkStates is not null && json.Peek() != '[') validCheckHeader = false;
            WorldArray(world, () =>
            {
                string? stateName = null;
                List<string?>? checkNames = checkStates is null ? null : [];
                var tests = new WorldDataEvidence();
                var stateReads = new List<string>();
                var stateHeader = new WorldDataEvidence();
                var activation = new ActivationState();
                var placementActions = placement is null ? null : new List<PlacementAction>();
                Dictionary<string, string>? placementTransitions = null;
                var checkActions = checkStates is null ? null : new List<CheckAction>();
                var localTouch = flea is null ? null : new FleaTouchTransition();
                var fleaActions = default(FleaActions);
                bool fishingActionEnvelope = false;
                var fleaStateClaims = flea is null ? null : new FleaStateClaims();
                var stateFields = WorldMembers(tests, stateProperty =>
                {
                    fleaStateClaims?.ObserveField(stateProperty);
                    if (stateProperty == "$type")
                    {
                        var wrapper = WorldText(tests);
                        fleaStateClaims?.Wrapper.Observe(wrapper, "HutongGames.PlayMaker.FsmState");
                        if (wrapper != "HutongGames.PlayMaker.FsmState") { tests.Invalid = true; stateHeader.Invalid = true; }
                    }
                    else if (stateProperty == "name")
                    {
                        stateName = WorldText(tests);
                        checkNames?.Add(stateName);
                        fleaStateClaims?.ObserveName(stateName);
                        if (placement is not null && (string.IsNullOrWhiteSpace(stateName) || !placementStateNames.Add(stateName)))
                            placementHeader.Invalid = true;
                    }
                    else if (stateProperty == "actionData")
                        fleaActions = ParseActionData(component.FsmJournal, tests, stateReads, activation, placementActions,
                            checkActions, out fishingActionEnvelope);
                    else if (stateProperty == "transitions")
                    {
                        if (localTouch is not null) localTouch.Arrays++;
                        placementTransitions = ReadActivationTransitions(activation, localTouch, projectPlacement: placementActions is not null);
                    }
                    else json.SkipValue();
                }, stateHeader);
                // Keep each readable claim even when the action wrapper or shared table proof fails.
                fishingRoutes?.Observe(checkNames!, !stateHeader.Invalid && stateFields.Contains("$type") &&
                    fishingActionEnvelope && activation.ValidCheckActions
                    ? VerifiedFishingEdges(activation) : null);
                if (!stateFields.Contains("name") || !stateFields.Contains("actionData")) tests.Invalid = true;
                world.FsmUncertain |= tests.Invalid || tests.FsmUncertain;
                world.HasExportError |= tests.HasExportError;
                if (!tests.Invalid) world.FsmTests.AddRange(tests.FsmTests.Select(test => test with { State = stateName }));
                if (!stateHeader.Invalid && stateFields.Contains("actionData") && !string.IsNullOrWhiteSpace(stateName) && !IsMissingEvidence(stateName))
                {
                    component.FsmBooleanNames.AddRange(stateReads);
                    activation.Name = stateName;
                    activationStates.Add(activation);
                }
                else activationHeader.Invalid = true;
                if (fleaStateClaims is not null)
                    flea!.ObserveState(fleaStateClaims, localTouch!, fleaActions);
                if (placementActions is not null &&
                    (!stateFields.Contains("$type") || !stateFields.Contains("name") || placementTransitions is null))
                    placementHeader.Invalid = true;
                if (placementActions is not null && !stateHeader.Invalid && !string.IsNullOrWhiteSpace(stateName) &&
                    !IsMissingEvidence(stateName) && placementTransitions is not null)
                    placementStates.Add(new(stateName, placementTransitions, placementActions.ToArray()));
                if (checkStates is not null)
                {
                    var names = checkNames!;
                    var readableName = names.Count == 1 && ReadableIdentity(stateName);
                    unknownCheckStateName |= names.Count == 0 || names.Any(n => !ReadableIdentity(n));
                    var fact = new CheckState(stateName ?? "", activation.CheckTransitions ?? new CheckEdges { Unknown = true }, checkActions!,
                        activation.CheckActionTypes,
                        readableName && !stateHeader.Invalid && activation.ValidCheckActions && stateFields.Contains("$type"));
                    checkStateClaims!.Add(fact);
                    foreach (var claimed in names.OfType<string>().Where(ReadableIdentity).Distinct(StringComparer.Ordinal))
                        if (!checkStates.TryAdd(claimed, fact)) checkStates[claimed] = null;
                }
            });
        }, activationHeader);
        if (checkStates is not null && component.PlacementFsmNames.Count == previousFsmNames)
            component.CheckFsmNameUnknown = true;
        if (!fsmFields.Contains("states")) world.Invalid = true;
        if (fishingFsms is not null && validCheckHeader && fsmFields.Contains("$type"))
            component.FishingFsm = ProjectFishingFsm(fsmName, startState, global, fishingRoutes, activationVariables);
        component.HasSleepingFleaRescue = flea is not null && fsmName == FleaFsmName && activeState == FleaSleepingState &&
            fsmFields.Contains("$type") && !flea.Invalid && flea.Complete;
        if (!activationHeader.Invalid && activeState is not null && noGlobalTransitions)
            component.FsmBreakActivations = DecodeBreakPath(activeState, activationStates, activationVariables);
        if (checkStates is not null && validCheckHeader && fsmFields.Contains("$type") &&
            fsmFields.Contains("states") && fsmName is { Length: > 0 } && !IsMissingEvidence(fsmName) &&
            startState is { Length: > 0 } && !IsMissingEvidence(startState))
            component.CheckFsm = new(fsmName, startState, global.CheckTransitions ?? new CheckEdges { Unknown = true },
                checkStates, checkStateClaims!, unknownCheckStateName, activationVariables);
        if (placement is not null && !placementHeader.Invalid && fsmName is { Length: > 0 })
        {
            var hasPlacementPath = !activationHeader.Invalid && fsmFields.Contains("$type") && fsmFields.Contains("states") &&
                startState is { Length: > 0 } && global.TransitionsValid &&
                placementStates.Any(s => s.Actions.Any(a => a.Kind is "GetRandomChild" or "GetRandomChildSceneSeed") ||
                    s.Actions.Any(a => a.Kind is "SetParent") &&
                    s.Actions.Any(a => a.Kind is "SendEventByName" or "SetPosition")) &&
                placementStates.Select(s => s.Name).Distinct(StringComparer.Ordinal).Count() == placementStates.Count;
            // Name-only entries still prevent picking between ambiguous named
            // FSMs. Keep actions/transitions only for FSMs with a proof anchor.
            component.Placement = hasPlacementPath
                ? new(fsmName, startState!, global.Transitions, placementStates, activationVariables.PlacementObjects)
                : new(fsmName, "", new(StringComparer.Ordinal), [], null);
        }
    }

    private FleaActions ParseActionData(SceneJournalEvidence evidence, WorldDataEvidence world, List<string> reads, ActivationState activation,
        List<PlacementAction>? placementActions, List<CheckAction>? checkActions, out bool verifiedActionEnvelope)
    {
        List<string?> names = [], parameterNames = [], parameterTypes = [];
        List<bool?> enabled = [];
        List<int?> starts = [], positions = [];
        var exactJournalStarts = true;
        List<bool> exactJournalPositions = [];
        List<JournalObjectSlot> objects = [];
        List<bool>? fleaObjects = placementActions is null ? null : [];
        List<FsmValue<SceneWorldReference>?>? checkObjects = checkActions is null ? null : [];
        List<CheckEnum?> checkEnums = [];
        List<CheckTemplate?> checkTemplates = [];
        List<CheckPayoutPrefabs?> checkPrefabs = [];
        List<bool?>? checkVariables = checkActions is null ? null : [];
        List<SceneLiteralString> strings = [];
        List<string?> events = [];
        var variablePool = new WorldDataEvidence(); // New pool failures never enter SW1/journal/filler evidence.
        List<bool> booleanVariables = [];
        var actionHeader = new WorldDataEvidence();
        var activationPools = new ActivationPools();
        var vectors = new List<FsmValue<bool>?>();
        var vectors3 = new List<FsmValue<bool>?>();
        var arraySizes = new List<int?>();
        var arrayTypes = new List<string?>();
        var placementFields = new HashSet<string>(StringComparer.Ordinal);
        var badPlacementFields = new HashSet<string>(StringComparer.Ordinal);
        var journalFields = new HashSet<string>(StringComparer.Ordinal);
        var journalBoundary = new JournalBoundary();
        var readableJournalBinding = true;
        var actionFields = WorldMembers(world, property =>
        {
            if (property is "$type" or "actionNames" or "actionEnabled" or "actionStartIndex" or
                "paramName" or "paramDataType" or "paramDataPos" or "fsmObjectParams")
                readableJournalBinding &= journalFields.Add(property);
            else if (property == "error") readableJournalBinding = false;
            if (placementActions is not null && (!placementFields.Add(property) ||
                property != "$type" && property != "error" && json.Peek() != '['))
                badPlacementFields.Add(property);
            switch (property)
            {
                case "$type":
                    var wrapper = WorldText(world);
                    readableJournalBinding &= wrapper == "HutongGames.PlayMaker.ActionData";
                    if (wrapper != "HutongGames.PlayMaker.ActionData") { world.Invalid = true; actionHeader.Invalid = true; }
                    if (wrapper != "HutongGames.PlayMaker.ActionData") badPlacementFields.Add(property);
                    break;
                case "actionNames": names = WorldValues(world, () => WorldText(world), journalBoundary); break;
                case "actionEnabled": enabled = WorldValues(world, () => WorldBoolean(world), journalBoundary); break;
                case "actionStartIndex":
                    exactJournalStarts = true;
                    starts = WorldValues(world, () =>
                    {
                        var index = WorldIndex(world, true, out var exact);
                        exactJournalStarts &= exact;
                        return index;
                    }, journalBoundary);
                    break;
                case "paramName": parameterNames = WorldValues(world, () => WorldText(world, allowEmpty: true), journalBoundary); break;
                case "paramDataType": parameterTypes = WorldValues(world, () => WorldText(world), journalBoundary); break;
                case "paramDataPos":
                    exactJournalPositions.Clear();
                    positions = WorldValues(world, () =>
                    {
                        var index = WorldIndex(world, true, out var exact);
                        exactJournalPositions.Add(exact);
                        return index;
                    }, journalBoundary);
                    break;
                case "fsmObjectParams":
                    checkObjects?.Clear();
                    objects = ParseValues(() => ParseFsmObjectReference(fleaObjects, checkObjects), journalBoundary);
                    break;
                case "fsmEnumParams" when checkActions is not null:
                    checkEnums = WorldValues(new WorldDataEvidence(), ReadCheckEnum); break;
                case "fsmTemplateControlParams" when checkActions is not null:
                    checkTemplates = WorldValues(new WorldDataEvidence(), ReadCheckTemplate); break;
                case "fsmArrayParams" when checkActions is not null:
                    checkPrefabs = WorldValues(new WorldDataEvidence(), ReadCheckPayoutPrefabs); break;
                case "fsmStringParams": strings = WorldValues(world, () => ParseLiteralString(world)); break;
                case "stringParams": events = WorldValues(world, () => WorldText(world, allowEmpty: true)); break;
                case "fsmVarParams":
                    checkVariables?.Clear();
                    booleanVariables = WorldValues(variablePool, () => ParseDocumentaryBooleanVariable(checkVariables)); break;
                case "fsmVector2Params" when placementActions is not null:
                    vectors = WorldValues(new WorldDataEvidence(), () => ReadActivationValue("FsmVector2", shape => ReadPlacementVector(shape, false))); break;
                case "fsmVector3Params" when placementActions is not null:
                    vectors3 = WorldValues(new WorldDataEvidence(), () => ReadActivationValue("FsmVector3", shape => ReadPlacementVector(shape, true))); break;
                case "arrayParamSizes" when placementActions is not null:
                    arraySizes = WorldValues(new WorldDataEvidence(), () => WorldIndex(new WorldDataEvidence())); break;
                case "arrayParamTypes" when placementActions is not null:
                    arrayTypes = WorldValues(new WorldDataEvidence(), () => WorldText(new WorldDataEvidence())); break;
                default: if (!ReadActivationPool(property, activationPools, fleaObjects is not null)) json.SkipValue(); break;
            }
        }, actionHeader, journalBoundary);
        verifiedActionEnvelope = !actionHeader.Invalid && actionFields.Contains("$type");
        if (checkActions is not null)
        {
            activation.ValidCheckActions = DecodeCheckActions(checkActions, activationPools, placementFields, badPlacementFields, names, enabled, starts,
                parameterNames, parameterTypes, positions, strings, events, checkObjects!, checkEnums, checkVariables!,
                arraySizes, arrayTypes, checkTemplates, checkPrefabs);
            if (activation.ValidCheckActions)
                activation.CheckActionTypes = names.Select((name, index) => enabled[index] == true ? name : null).ToArray();
        }
        if (!actionHeader.Invalid)
            DecodeDocumentaryReads(reads, actionFields, names, enabled, starts, parameterNames, parameterTypes, positions,
                strings, booleanVariables, !variablePool.Invalid && !variablePool.HasExportError);
        if (!new[] { "actionNames", "actionEnabled", "actionStartIndex", "paramName", "paramDataType", "paramDataPos", "fsmStringParams", "stringParams" }.All(actionFields.Contains))
            world.Invalid = true;
        DecodeWorldTests(world, names, enabled, starts, parameterNames, parameterTypes, positions, strings, events);
        if (!actionHeader.Invalid)
            DecodeActivationActions(activation, activationPools, actionFields, names, enabled, starts, parameterNames, parameterTypes, positions, strings, events);
        if (placementActions is not null && !placementFields.Contains("error") &&
            new[] { "$type", "actionNames", "actionEnabled", "actionStartIndex", "paramName", "paramDataType", "paramDataPos", "paramByteDataSize" }
                .All(field => placementFields.Contains(field) && !badPlacementFields.Contains(field)))
            DecodePlacementActions(placementActions, activationPools, badPlacementFields, names, enabled, starts, parameterNames,
                parameterTypes, positions, strings, events, vectors, vectors3, arraySizes, arrayTypes);
        bool? coherentJournalBinding = null;
        for (var action = 0; action < names.Count; action++)
        {
            if (names[action] is not ("RecordJournalKill" or "RecordJournalKillV2")) continue;
            if (action < enabled.Count && enabled[action] is false) continue;
            var start = action < starts.Count ? starts[action] : null;
            var end = action + 1 < names.Count
                ? action + 1 < starts.Count ? starts[action + 1] : null
                : parameterNames.Count;
            if (action >= enabled.Count || enabled[action] is not true ||
                start is not { } first || end is not { } last || first < 0 || last <= first ||
                last > parameterNames.Count || last > parameterTypes.Count || last > positions.Count)
            {
                evidence.Malformed = true;
                continue;
            }
            var records = 0;
            var explicitEmpty = false;
            var readableNames = true;
            for (var parameter = first; parameter < last; parameter++)
            {
                var name = parameterNames[parameter];
                readableNames &= name is not null && !IsMissingEvidence(name);
                if (name != "Record") continue;
                records++;
                if (parameterTypes[parameter] == "FsmObject" && positions[parameter] is { } index && index >= 0 && index < objects.Count)
                {
                    var slot = objects[index];
                    if (slot.ExplicitEmpty)
                    {
                        explicitEmpty = true;
                        if (!exactJournalPositions[parameter]) evidence.Malformed = true;
                    }
                    else AddJournal(evidence, slot.Reference);
                }
                else evidence.Malformed = true;
            }
            // Prove the empty binding locally. Unrelated world/action fields
            // need not be readable, and nonempty journal admission is unchanged.
            if (records != 1) evidence.Malformed = true;
            else if (explicitEmpty)
            {
                coherentJournalBinding ??= HasCoherentJournalBinding();
                if (coherentJournalBinding is not true || !readableNames) evidence.Malformed = true;
            }
        }
        return fleaObjects is not null && !placementFields.Contains("error")
            ? DecodeFleaActions(placementFields, badPlacementFields, activationPools, names, enabled, starts,
                parameterNames, parameterTypes, positions, strings, events, fleaObjects)
            : default;

        bool HasCoherentJournalBinding()
        {
            if (!journalBoundary.Valid || !readableJournalBinding || !journalFields.Contains("$type") || !exactJournalStarts ||
                names.Count != enabled.Count || names.Count != starts.Count ||
                parameterNames.Count != parameterTypes.Count || parameterNames.Count != positions.Count ||
                starts.Count == 0 || starts[0] != 0)
                return false;

            // Equal offsets are valid for parameterless neighbors, but no
            // parameter can be left unowned or reassigned by a descending start.
            var previous = 0;
            foreach (var start in starts)
            {
                if (start is not { } offset || offset < previous || offset > parameterNames.Count)
                    return false;
                previous = offset;
            }
            return true;
        }
    }

    private JournalObjectSlot ParseFsmObjectReference(List<bool>? fleaObjects, List<FsmValue<SceneWorldReference>?>? checkObjects = null)
    {
        SceneReference reference = new(null, null);
        var flea = fleaObjects is null ? null : new FleaItemBinding();
        var capture = checkObjects is null ? null : new CheckFields(RefShape);
        string? wrapper = null, typeName = null;
        var literal = false;
        var nullValue = false;
        var seen = JournalObjectField.None;
        var invalid = false;
        var journalBoundary = new JournalBoundary();
        ParseMembers(property =>
        {
            var field = property switch
            {
                "$type" => JournalObjectField.Wrapper,
                "typeName" => JournalObjectField.Type,
                "useVariable" => JournalObjectField.UseVariable,
                "value" => JournalObjectField.Value,
                _ => JournalObjectField.None
            };
            invalid |= (seen & field) != 0 || property == "error";
            seen |= field;
            if (property == "value")
            {
                if (flea is not null) flea.Values++;
                if (json.Peek() == 'n')
                {
                    // Keep ParseReference's existing projections for a non-object
                    // n-prefixed scalar; require the exact token for journal evidence.
                    if (capture is not null) { capture.Object = false; capture.Null = true; }
                    reference = new(null, null);
                    nullValue = json.SkipScalar("null");
                }
                else
                {
                    nullValue = false;
                    reference = ParseReference(flea, capture);
                }
            }
            else if (flea is not null) ReadFleaBindingMember(flea, property);
            else if (property == "$type" && json.Peek() == '"') wrapper = json.ReadNullableString();
            else if (property == "typeName" && json.Peek() == '"') typeName = json.ReadNullableString();
            else if (property == "useVariable" && json.Peek() == 'f') literal = json.SkipScalar("false");
            else json.SkipValue();
        }, flea?.Fields, journalBoundary);
        fleaObjects?.Add(flea!.Verified(reference));
        if (checkObjects is not null)
            checkObjects.Add(flea is { Wrapper: "HutongGames.PlayMaker.FsmObject", UseVariable: bool v, Variable: { } n, Values: 1 } &&
                !flea.Fields.Invalid && (capture!.Reference() is not null || capture.Null)
                ? new(v, n, false, capture.Reference() ?? new(null, null, null, true, true)) : null);
        if (flea is not null)
        {
            wrapper = flea.Wrapper;
            typeName = flea.ItemType;
            // The shared member-boundary observation proves that the legacy
            // Boolean reader did not just consume a false prefix.
            literal = flea.UseVariable is false;
        }
        return new(reference, journalBoundary.Valid && !invalid && nullValue && literal &&
            wrapper == "HutongGames.PlayMaker.FsmObject" && typeName == "EnemyJournalRecord");
    }

    private SceneReference ParseReference(FleaItemBinding? flea = null, CheckFields? capture = null)
    {
        string? type = null, name = null;
        var exactLocator = capture is { IsSaltsporeReference: true };
        if (capture is not null)
        {
            capture.Object = json.Peek() == '{';
            capture.Null = json.Peek() == 'n';
        }
        ParseMembers(property =>
        {
            var observed = capture?.Observe(property);
            if (property == "type")
            {
                type = json.ReadNullableString();
                flea?.ReferenceType.Observe(type, FleaItemType);
                if (observed is not null && !IsMissingEvidence(type)) observed.Text = type;
            }
            else if (property == "name")
            {
                name = json.ReadNullableString();
                flea?.ReferenceName.Observe(name, FleaItemName);
                if (observed is not null && !IsMissingEvidence(name)) observed.Text = name;
            }
            else if (property == "instanceId" && observed is not null)
            {
                if (!exactLocator) observed.Number = json.ReadNullableInt();
                else if (json.Peek() is '-' or >= '0' and <= '9')
                    observed.Number = SaltsporeLocator(json.ReadSkippedScalar());
                else json.SkipValue();
            }
            else json.SkipValue();
        }, flea?.ReferenceFields);
        return new(type, name);
    }

    private static void AddJournal(SceneJournalEvidence evidence, SceneReference reference)
    {
        if (reference.Type == "EnemyJournalRecord" && !string.IsNullOrWhiteSpace(reference.Name))
            evidence.Names.Add(reference.Name);
        else evidence.Malformed = true;
    }

    private static int? SaltsporeLocator(string token) =>
        int.TryParse(token, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var id) &&
        id != 0 && id.ToString(CultureInfo.InvariantCulture) == token ? id : null;

    private void ParseMembers(Action<string> read, FleaFields? fields = null, JournalBoundary? journal = null)
    {
        if (!json.TryConsume('{')) { journal?.Reject(); json.SkipValue(); return; }
        while (!json.TryConsume('}'))
        {
            var property = json.ReadPropertyName();
            json.Expect(':');
            fields?.Observe(property);
            var observingScalar = ObserveContainerValue(journal);
            read(property);
            ReadContainerSeparator('}', journal, observingScalar);
        }
    }

    private void ParseArray(Action read, JournalBoundary? journal)
    {
        if (!json.TryConsume('[')) { journal?.Reject(); json.SkipValue(); return; }
        while (!json.TryConsume(']'))
        {
            var observingScalar = ObserveContainerValue(journal);
            read();
            ReadContainerSeparator(']', journal, observingScalar);
        }
    }

    private List<T> ParseValues<T>(Func<T> read, JournalBoundary? journal)
    {
        List<T> values = [];
        ParseArray(() => values.Add(read()), journal);
        return values;
    }

    private bool ObserveContainerValue(JournalBoundary? journal)
    {
        // A legacy bare-token skip can swallow the start of a glued member.
        // Observe only this value, not the contents of an unrelated container.
        if (journal is not { Valid: true } || json.Peek() is '"' or '{' or '[') return false;
        json.BeginSkippedScalarObservation();
        return true;
    }

    private void ReadContainerSeparator(char close, JournalBoundary? journal, bool observingScalar)
    {
        if (observingScalar && !json.EndSkippedScalarObservation()) journal!.Reject();
        var comma = json.TryConsume(',');
        if (journal is not { Valid: true }) return;

        // The legacy loop still owns iteration and the closing token. Peek
        // only advances over whitespace the next iteration would skip anyway.
        var next = json.Peek();
        if (comma ? next is -1 or ',' or ':' or ']' or '}' : next != close)
            journal.Reject();
    }

    private sealed class JournalBoundary
    {
        public bool Valid { get; private set; } = true;
        public void Reject() => Valid = false;
    }

    private sealed record SceneReference(string? Type, string? Name);

    private readonly record struct JournalObjectSlot(SceneReference Reference, bool ExplicitEmpty);

    [Flags]
    private enum JournalObjectField { None = 0, Wrapper = 1, Type = 2, UseVariable = 4, Value = 8 }

    [Flags]
    private enum MapField
    {
        Metadata = 1 << 0, ActiveName = 1 << 1, CurrentSize = 1 << 2, CurrentValid = 1 << 3, MatchStatus = 1 << 4,
        SelectedName = 1 << 5, SelectedScene = 1 << 6, SceneSize = 1 << 7, PreferredSize = 1 << 8, PreferredName = 1 << 9,
        PreferredWidth = 1 << 10, PreferredHeight = 1 << 11, PreferredAuthority = 1 << 12,
        GameVersion = 1 << 13, MapSceneName = 1 << 14, MapZone = 1 << 15, ZoneResolved = 1 << 16,
        ZoneType = 1 << 17, ZoneNumber = 1 << 18, ZoneException = 1 << 19, CacheSceneName = 1 << 20,
        MapSceneObjectName = 1 << 21, MatchCount = 1 << 22, Matches = 1 << 23, SelectedInstance = 1 << 24,
        MapSceneInstance = 1 << 25
    }

    private sealed class SceneMapContextEvidence
    {
        private MapField seen, repeated;
        public void Observe(MapField field)
        {
            repeated |= seen & field;
            seen |= field;
        }
        public bool HasRepeated(MapField fields) => (repeated & fields) != 0;
        public bool Saw(MapField field) => (seen & field) != 0;
        public (double Width, double Height)? CurrentSizePair { get; set; }
        public string? ActiveSceneName { get; set; }
        public double? CurrentWidth { get; set; }
        public double? CurrentHeight { get; set; }
        public bool? CurrentSizeValid { get; set; }
        public string? MapMatchStatus { get; set; }
        public string? SelectedMapSceneName { get; set; }
        public string? PreferredSceneName { get; set; }
        public double? PreferredWidth { get; set; }
        public double? PreferredHeight { get; set; }
        public bool? PreferredAuthoritative { get; set; }
        public string? GameVersion { get; set; }
        public string? MapSceneName { get; set; }
        public string? CacheSceneName { get; set; }
        public string? MapSceneObjectName { get; set; }
        public string? MapZone { get; set; }
        public bool? MapZoneResolved { get; set; }
        public string? MapZoneType { get; set; }
        public int? MapZoneNumber { get; set; }
        public bool MapZoneReportedException { get; set; }
        public bool MapZoneExportError { get; set; }
        public int? MapMatchCount { get; set; }
        public FishingMapMatch? MapMatch { get; set; }
        public int? SelectedMapSceneId { get; set; }
        public int? MapSceneId { get; set; }
    }
}

public sealed class SceneDumpReview(string sceneName, IReadOnlyList<SceneDumpObject> rootObjects, IReadOnlyList<SceneDumpWarning> warnings, SceneUnitSize? sceneUnitSize = null)
{
    public string SceneName { get; } = sceneName;
    public IReadOnlyList<SceneDumpObject> RootObjects { get; } = rootObjects;
    public IReadOnlyList<SceneDumpWarning> Warnings { get; } = warnings;
    public SceneUnitSize? SceneUnitSize { get; } = sceneUnitSize;
    public SceneDumpBoundsCandidate? BoundsCandidate { get; internal init; }
    public IReadOnlyList<SceneSpawnerCandidate> Spawners { get; internal set; } = [];
    public IReadOnlyList<SceneFishingPool> FishingPools { get; internal set; } = [];
}

public sealed record SceneUnitSize(double Width, double Height);

public sealed class SceneDumpObject(
    string name,
    string? tag,
    int? layer,
    bool? activeSelf,
    bool? activeInHierarchy,
    ScenePosition? worldPosition,
    ScenePosition? localPosition,
    IReadOnlyList<SceneDumpComponent> components,
    IReadOnlyList<SceneDumpObject> children)
{
    public Guid Id { get; internal init; } = Guid.NewGuid();
    public Guid? ParentId { get; internal set; }
    public int Depth { get; internal set; }
    public string HierarchyPath { get; internal set; } = string.Empty;
    public string EnemyIdentityPath { get; internal set; } = string.Empty;
    internal string? PairedEnemyIdentityPath { get; set; }
    public string Name { get; } = name;
    public string? Tag { get; } = tag;
    public int? Layer { get; } = layer;
    public bool? ActiveSelf { get; } = activeSelf;
    public bool? ActiveInHierarchy { get; } = activeInHierarchy;
    public ScenePosition? WorldPosition { get; } = worldPosition;
    public ScenePosition? LocalPosition { get; } = localPosition;
    public IReadOnlyList<SceneDumpComponent> Components { get; } = components;
    public IReadOnlyList<SceneDumpObject> Children { get; } = children;
    public List<string> CandidateReasons { get; } = [];
    internal bool HasWorkbenchEvidence { get; set; }
    internal IReadOnlyList<string> WorkbenchCheckEvidence { get; set; } = [];
    public SceneDumpClassification Classification { get; set; }
    public bool IsAct3Only { get; internal set; }
    public int? CaptureInstanceId { get; internal set; }
    public bool HasReliableWorldIdentity { get; internal set; }
    public bool HasReliableWorldComponents { get; internal set; }
    public bool HasReliableActivity { get; internal set; }
    internal bool HasSleepingFleaRescue { get; init; }
    public string InactiveEnemyReason { get; internal set; } = string.Empty;
    internal SceneEnemyDisablement ObservedDisablement { get; set; }
    internal bool HasDirectActivation { get; set; }
    internal bool PlacementAvailable { get; set; }
    internal bool HasUnverifiedInverseActivation { get; set; }
    internal bool HasUnverifiedAncestorInverseActivation { get; set; }
    internal IReadOnlyList<SceneBooleanTest> DisabledAncestorWorldActivation { get; set; } = [];
    internal IReadOnlyList<string> BreakActivationSources { get; set; } = [];
    internal IReadOnlyList<string> AncestorBreakActivationSources { get; set; } = [];
    public bool IsEnemyActorCandidate { get; internal set; }
    public ScenePlacementWorldAvailability PlacementWorld { get; internal set; }
    public IReadOnlyList<ScenePlayerDataCondition> PlayerDataConditions { get; internal set; } = [];
    public IReadOnlyList<SceneBooleanTest> SpawnConditions { get; internal set; } = [];
    public IReadOnlyList<string> FsmBooleanNames { get; internal set; } = [];
    public bool HasPersistenceContext { get; internal set; }
    public bool HasIncompletePersistenceEvidence { get; internal set; }
    public bool HasGoverningConditions { get; internal set; }
    public bool HasIncompleteConditionEvidence { get; internal set; }
    public IReadOnlyList<string> WorldUncertainty { get; internal set; } = [];
    // Permanent scoped distinction: SW1 enemy/candidate proof versus SR1 non-enemy context.
    public bool ShowAct3Indication => IsEnemyActorCandidate || Classification == SceneDumpClassification.Enemy
        ? PlacementWorld == ScenePlacementWorldAvailability.BlackThreadOnly : IsAct3Only;
    public string? JournalName { get; internal set; }
    public bool HasReliableFillerEvidence { get; internal set; }
    public bool IsFiller { get; internal set; }
    public bool HasKeptDescendant { get; internal set; }
}

public sealed record SceneDumpComponent(string Type, string? ItemDataId, string? TargetScene, string? EntryPoint,
    bool RedirectedHealthReceiver, IReadOnlyList<string> JournalNames, bool MalformedJournal)
{
    public bool IsArchipelagoLocationPickup { get; internal init; }
    public bool HasReliableFillerEvidence { get; internal init; }
    public bool ConditionalFillerEligible { get; internal init; }
    public SceneComponentWorldEvidence? WorldEvidence { get; internal init; }
    public SceneEnemyConditionEvidence? EnemyConditionEvidence { get; internal init; }
    public bool HasReliableConditionCoverage { get; internal init; }
    public IReadOnlyList<string> FsmBooleanNames { get; internal init; } = [];
    public bool HasPersistenceContext { get; internal init; }
    public bool HasIncompletePersistenceEvidence { get; internal init; }
    internal bool IsCapturedDead { get; init; }
    internal IReadOnlyList<SceneFsmBreakActivation> FsmBreakActivations { get; init; } = [];
}


public sealed record ScenePosition(double? X, double? Y, double? Z);

public sealed record SceneDumpWarning(string HierarchyPath, string Message);

public enum SceneDumpClassification
{
    Other,
    Exit,
    Check,
    Enemy
}

public sealed class SceneDumpParseException(string message) : Exception(message);

public sealed class SceneDumpTooLargeException(long maximumBytes) : Exception($"Scene dump exceeds the {maximumBytes / (1024 * 1024)} MiB limit.");

internal sealed partial class SceneJsonReader(TextReader reader, bool observeScopedSyntax = false)
{
    private readonly bool observeScopedBoundary = observeScopedSyntax;
    private bool observeSkippedScalar;
    private bool cleanSkippedScalarBoundary;

    public int Peek()
    {
        SkipWhitespace();
        return reader.Peek();
    }

    public bool TryConsume(char expected)
    {
        if (Peek() != expected)
        {
            return false;
        }

        reader.Read();
        saltsporeSyntax?.Punctuation(expected);
        return true;
    }

    public void Expect(char expected)
    {
        if (!TryConsume(expected))
        {
            throw Error($"Expected '{expected}'.");
        }
    }

    public string ReadPropertyName()
    {
        if (Peek() != '"')
        {
            throw Error("Expected a property name.");
        }

        return ReadString();
    }

    public string? ReadNullableString()
    {
        if (Peek() == '"')
        {
            return ReadString();
        }

        if (TryReadLiteral("null"))
        {
            return null;
        }

        SkipValue();
        return null;
    }

    public int? ReadNullableInt() => LegacyInt(ReadNullableDouble());

    internal static int? LegacyInt(double? number) =>
        number is >= int.MinValue and <= int.MaxValue && Math.Truncate(number.Value) == number.Value ? (int)number.Value : null;

    public double? ReadNullableDouble() => ReadNullableDouble(false, out _);

    internal double? ReadNullableDouble(bool observeExactIndex, out bool exactIndex)
    {
        exactIndex = false;
        var first = Peek();
        if (first == 'n')
        {
            TryReadLiteral("null");
            return null;
        }

        if (first is not ('-' or >= '0' and <= '9'))
        {
            SkipValue();
            return null;
        }

        var token = new StringBuilder();
        while (reader.Peek() is var next && next >= 0 && "-+0123456789.eE".Contains((char)next))
        {
            token.Append((char)reader.Read());
        }

        var raw = token.ToString();
        saltsporeSyntax?.Scalar(raw);
        if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)) return null;

        // An integral double may be a rounded fractional or oversized token.
        // Keep the legacy result; only the journal exception needs dumper syntax.
        if (observeExactIndex && raw.Length is > 0 and <= 10 && (raw.Length == 1 || raw[0] != '0') &&
            raw.All(c => c is >= '0' and <= '9') &&
            int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var integer))
            exactIndex = value == integer;
        return value;
    }

    public bool? ReadNullableBoolean()
    {
        if (TryReadLiteral("true")) return true;
        if (TryReadLiteral("false")) return false;
        if (TryReadLiteral("null")) return null;
        SkipValue();
        return null;
    }

    public void SkipValue()
    {
        switch (Peek())
        {
            case '"':
                _ = ReadString();
                return;
            case '{':
                reader.Read();
                saltsporeSyntax?.Punctuation('{');
                while (!TryConsume('}'))
                {
                    _ = ReadPropertyName();
                    Expect(':');
                    SkipValue();
                    TryConsume(',');
                }
                return;
            case '[':
                reader.Read();
                saltsporeSyntax?.Punctuation('[');
                while (!TryConsume(']'))
                {
                    SkipValue();
                    TryConsume(',');
                }
                return;
            case -1:
                throw Error("Unexpected end of document.");
            case ':' or ',' or ']' or '}':
                // The enclosing reader owns structural delimiters. None can
                // start a value, including in recursively skipped arrays.
                throw Error("Expected a JSON value.");
            default:
                SkipScalar();
                return;
        }
    }

    public void EnsureEnd()
    {
        if (Peek() != -1)
        {
            throw Error("Unexpected content after the scene dump.");
        }
    }

    // Use the same token boundary as SkipValue for optional evidence. An
    // unreadable scalar is not a new import error in the modal reader.
    internal string ReadSkippedScalar()
    {
        var token = new StringBuilder();
        while (reader.Peek() is var next && next >= 0 && !char.IsWhiteSpace((char)next) && !",]}".Contains((char)next))
            token.Append((char)reader.Read());
        var raw = token.ToString();
        saltsporeSyntax?.Scalar(raw);
        return raw;
    }

    // Optional Fishing reads keep exactly the old SkipValue consumption: a
    // mistyped value or non-JSON scalar accepted by the legacy skip is no fact.
    internal string? ReadSkippedText()
    {
        if (Peek() == '"') return ReadString();
        SkipValue();
        return null;
    }

    internal bool ReadSkippedLiteral(string literal)
    {
        if (Peek() == literal[0]) return SkipScalar(literal);
        SkipValue();
        return false;
    }

    internal int? ReadSkippedInt()
    {
        if (Peek() is not ('-' or >= '0' and <= '9'))
        {
            SkipValue();
            return null;
        }

        Span<char> buffer = stackalloc char[11]; // signed Int32 token
        SkipScalar(null, buffer, out var written);
        if (written > buffer.Length) return null;
        var token = buffer[..written];
        var digits = token[0] == '-' ? token[1..] : token;
        return !digits.IsEmpty && (digits.Length == 1 || digits[0] != '0') &&
            !digits.ContainsAnyExceptInRange('0', '9') &&
            int.TryParse(token, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var integer)
            ? integer : null;
    }

    // Keep the legacy skipped-token extent; journal evidence can additionally
    // check for one exact literal without allocating the skipped token.
    internal bool SkipScalar(string? literal = null) => SkipScalar(literal, [], out _);

    private bool SkipScalar(string? literal, Span<char> token, out int written)
    {
        written = 0;
        var observedLiteral = observeSkippedScalar ? reader.Peek() switch
        {
            'n' => "null",
            't' => "true",
            'f' => "false",
            _ => null
        } : null;
        var expected = literal ?? observedLiteral;
        var matched = 0;
        var scalar = new SaltsporeScalar();
        while (reader.Peek() is var next && next >= 0 && !char.IsWhiteSpace((char)next) && !",]}".Contains((char)next))
        {
            reader.Read();
            if (written < token.Length) token[written++] = (char)next;
            else if (written == token.Length && !token.IsEmpty) written++; // overflow, still consume the full value
            if (saltsporeSyntax is not null) scalar.Observe((char)next);
            if (observeSkippedScalar && next is '"' or '{' or '[' or ':') cleanSkippedScalarBoundary = false;
            if (expected is not null)
                matched = matched >= 0 && matched < expected.Length && next == expected[matched] ? matched + 1 : -1;
        }
        saltsporeSyntax?.Scalar(scalar);
        if (observedLiteral is not null && matched != observedLiteral.Length) cleanSkippedScalarBoundary = false;
        return literal is not null && matched == literal.Length;
    }

    internal void BeginSkippedScalarObservation()
    {
        observeSkippedScalar = true;
        cleanSkippedScalarBoundary = true;
    }

    internal bool EndSkippedScalarObservation()
    {
        observeSkippedScalar = false;
        return cleanSkippedScalarBoundary;
    }

    private string ReadString()
    {
        Expect('"');
        var value = new StringBuilder();
        while (true)
        {
            var next = reader.Read();
            if (next < 0) throw Error("Unterminated string.");
            if (next == '"')
            {
                saltsporeSyntax?.String();
                return value.ToString();
            }
            if (next != '\\')
            {
                if (next < 0x20) saltsporeSyntax?.Reject();
                value.Append((char)next);
                continue;
            }

            var escape = reader.Read();
            value.Append(escape switch
            {
                '"' => '"',
                '\\' => '\\',
                '/' => '/',
                'b' => '\b',
                'f' => '\f',
                'n' => '\n',
                'r' => '\r',
                't' => '\t',
                'u' => ReadUnicodeCharacter(),
                _ => throw Error("Invalid string escape.")
            });
        }
    }

    private char ReadUnicodeCharacter()
    {
        Span<char> hex = stackalloc char[4];
        for (var index = 0; index < hex.Length; index++)
        {
            var next = reader.Read();
            if (next < 0) throw Error("Incomplete unicode escape.");
            if (saltsporeSyntax is { } syntax && !Uri.IsHexDigit((char)next)) syntax.Reject();
            hex[index] = (char)next;
        }

        return ushort.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value)
            ? (char)value
            : throw Error("Invalid unicode escape.");
    }

    private bool TryReadLiteral(string literal)
    {
        if (Peek() != literal[0]) return false;
        foreach (var expected in literal)
        {
            if (reader.Read() != expected)
            {
                throw Error($"Invalid literal; expected '{literal}'.");
            }
        }

        saltsporeSyntax?.Scalar(literal);
        return true;
    }

    private void SkipWhitespace()
    {
        while (reader.Peek() is var next && next >= 0 && char.IsWhiteSpace((char)next))
        {
            if (next is not (' ' or '\t' or '\r' or '\n')) saltsporeSyntax?.Reject();
            reader.Read();
        }
    }

    private static SceneDumpParseException Error(string message) => new(message);
}

internal sealed class ByteLimitedStream(Stream inner, long maximumBytes) : Stream
{
    private long bytesRead;

    public override bool CanRead => inner.CanRead;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => bytesRead; set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (bytesRead >= maximumBytes)
        {
            if (inner.ReadByte() >= 0) throw new SceneDumpTooLargeException(maximumBytes);
            return 0;
        }

        var read = inner.Read(buffer[..(int)Math.Min(buffer.Length, maximumBytes - bytesRead)]);
        bytesRead += read;
        return read;
    }

    public override int ReadByte()
    {
        if (bytesRead >= maximumBytes)
        {
            if (inner.ReadByte() >= 0) throw new SceneDumpTooLargeException(maximumBytes);
            return -1;
        }

        var value = inner.ReadByte();
        if (value >= 0) bytesRead++;
        return value;
    }

    public override void Flush() => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

internal sealed class AsyncReadStream(Stream inner) : Stream
{
    public override bool CanRead => inner.CanRead;
    public override bool CanSeek => inner.CanSeek;
    public override bool CanWrite => false;
    public override long Length => inner.Length;
    public override long Position { get => inner.Position; set => inner.Position = value; }
    public override int Read(byte[] buffer, int offset, int count) => inner.ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    public override int Read(Span<byte> buffer)
    {
        var copy = new byte[buffer.Length];
        var read = inner.ReadAsync(copy).AsTask().GetAwaiter().GetResult();
        copy.AsSpan(0, read).CopyTo(buffer);
        return read;
    }
    public override int ReadByte()
    {
        Span<byte> buffer = stackalloc byte[1];
        return Read(buffer) == 0 ? -1 : buffer[0];
    }
    public override void Flush() => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
