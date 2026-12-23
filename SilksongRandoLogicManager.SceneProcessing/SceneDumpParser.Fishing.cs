using System.Globalization;

namespace Silksong_Rando_Logic_Manager.Services;

public sealed record SceneFishingPool(Guid SourceObjectId, SceneFishingSourceKind Kind, string SurfacePath, string? RegionPath,
    string? Group, string? PersistentGroup, double? PersistentChance, double? MinX, double? MaxX,
    double? SurfaceY, IReadOnlyList<string> Restrictions, string? PlacementRestriction)
{
    public bool UsesMapZoneDefault { get; internal init; }
    public (Guid ObjectId, SceneFishingSourceKind Kind) PoolId => (SourceObjectId, Kind);
    public IEnumerable<string> ReviewReasons => PlacementRestriction is { } reason ? Restrictions.Append(reason) : Restrictions;
}

public sealed partial class SceneDumpParser
{
    private const string FishingRegion = "SurfaceWaterRegion";
    private const string FishingLava = "LavaBox";
    private const string FishingCollider = "UnityEngine.BoxCollider2D";
    private const string Splash = "Corpse Splash";
    private const string Volt = "Volt Travel";
    private const string Lure = "Splash Lure";
    private Dictionary<SceneDumpComponent, FishingFsm>? fishingFsms;
    private HashSet<Guid>? fishingIncompleteChildren;

    private sealed record FishingFsm(bool HasLureRoute, SceneWorldReference? Region, double? MinX, double? MaxX, double? Y);

    // Per-FSM name claims, not the filtered list of usable placement states.
    // A malformed declaration still prevents a competing occurrence from
    // becoming the unique verified vertex for the same readable name.
    private sealed class FishingRouteClaims
    {
        private readonly Dictionary<string, CheckEdges?> states = new(StringComparer.Ordinal);
        private bool unknownName;

        public void Observe(List<string?> names, CheckEdges? verifiedEdges)
        {
            unknownName |= names.Count == 0 || names.Any(n => !ReadableIdentity(n));
            foreach (var name in names.OfType<string>().Where(ReadableIdentity).Distinct(StringComparer.Ordinal))
                if (!states.TryAdd(name, names.Count == 1 ? verifiedEdges : null)) states[name] = null;
        }

        public bool ReachesLure(string? start, ActivationState global)
        {
            if (unknownName) return false;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var pending = new Stack<string>();
            if (ReadableIdentity(start)) pending.Push(start!);
            if (VerifiedFishingEdges(global) is { } entry) Enqueue(entry);
            while (pending.TryPop(out var next))
            {
                if (!seen.Add(next) || states.GetValueOrDefault(next) is not { } state) continue;
                if (next == Lure) return true;
                Enqueue(state);
            }
            return false;

            void Enqueue(CheckEdges edges)
            {
                foreach (var evt in edges.ReadableEvents)
                    if (edges.Destination(evt) is { } target) pending.Push(target);
            }
        }
    }

    private static CheckEdges? VerifiedFishingEdges(ActivationState state) =>
        state.TransitionsValid && state.CheckTransitions is { Unknown: false } edges &&
        edges.ReadableEvents.All(evt => edges.Destination(evt) is not null) ? edges : null;

    private sealed class FishingVariable<T>(string name)
    {
        private int claims;
        private FsmValue<T>? value;
        public void Observe(List<string?> names, FsmValue<T>? declaration)
        {
            if (names.Count != 0 && !names.Contains(name) && names.All(ReadableIdentity)) return;
            claims++;
            if (names.Count == 1 && names[0] == name && declaration is { Variable: true }) value = declaration;
        }
        public FsmValue<T>? Unique => claims == 1 ? value : null;
    }

    private sealed class FishingVariables
    {
        public bool HasFloats, FloatsInvalid, RegionInvalid;
        public FishingVariable<SceneWorldReference> Region { get; } = new("Surface Water Region");
        public FishingVariable<double?> MinX { get; } = new("Water Min X");
        public FishingVariable<double?> MaxX { get; } = new("Water Max X");
        public FishingVariable<double?> Y { get; } = new("Surface Y");
    }

    private static FishingFsm? ProjectFishingFsm(string? name, string? start, ActivationState global,
        FishingRouteClaims? routes, ActivationVariables variables)
    {
        if (name is not (Splash or Volt)) return null;
        var vars = variables.Fishing;
        var floats = vars is { HasFloats: true, FloatsInvalid: false } ? vars : null;
        if (name == Volt) return new(false, null, floats?.MinX.Unique?.Value, floats?.MaxX.Unique?.Value, null);

        return new(routes?.ReachesLure(start, global) == true,
            vars is { RegionInvalid: false } ? vars.Region.Unique?.Value : null,
            null, null, floats?.Y.Unique?.Value);
    }

    private sealed record FishingMapMatch(string CacheSceneName, string SceneName, int InstanceId);

    private FishingMapMatch? ParseFishingMapMatches()
    {
        if (!json.TryConsume('['))
        {
            json.SkipValue();
            return null;
        }

        FishingMapMatch? match = null;
        bool sawEntry = false, multiple = false;
        while (!json.TryConsume(']'))
        {
            if (!sawEntry) match = ParseFishingMapMatch();
            else
            {
                multiple = true;
                json.SkipValue();
            }
            sawEntry = true;
            json.TryConsume(',');
        }
        return multiple ? null : match;
    }

    private FishingMapMatch? ParseFishingMapMatch()
    {
        if (!json.TryConsume('{'))
        {
            json.SkipValue();
            return null;
        }

        // Keep only the cache's scene claim and the GameMapScene reference,
        // not the distinct map GameObject ID or the cache index/transform.
        string? cacheSceneName = null;
        (string Name, int Id)? scene = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        bool valid = true;
        while (!json.TryConsume('}'))
        {
            var property = json.ReadPropertyName();
            json.Expect(':');
            switch (property)
            {
                case "cacheSceneName": valid &= seen.Add(property); cacheSceneName = json.ReadSkippedText(); break;
                case "gameMapScene": valid &= seen.Add(property); scene = ParseFishingMatchedScene(); break;
                case "error": valid = false; json.SkipValue(); break;
                default: json.SkipValue(); break;
            }
            json.TryConsume(',');
        }
        return valid && cacheSceneName is { } cache && scene is { } target
            ? new(cache, target.Name, target.Id) : null;
    }

    private (string Name, int Id)? ParseFishingMatchedScene()
    {
        if (!json.TryConsume('{'))
        {
            json.SkipValue();
            return null;
        }

        string? name = null, type = null;
        int? id = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        bool valid = true;
        while (!json.TryConsume('}'))
        {
            var property = json.ReadPropertyName();
            json.Expect(':');
            switch (property)
            {
                case "name": valid &= seen.Add(property); name = json.ReadSkippedText(); break;
                case "type": valid &= seen.Add(property); type = json.ReadSkippedText(); break;
                case "instanceId": valid &= seen.Add(property); id = json.ReadSkippedInt(); break;
                case "error": valid = false; json.SkipValue(); break;
                default: json.SkipValue(); break;
            }
            json.TryConsume(',');
        }
        return valid && type == "GameMapScene" && name is { } scene && id is int instance and not 0
            ? (scene, instance) : null;
    }

    private void ParseFishingMapMember(SceneMapContextEvidence evidence, string property)
    {
        switch (property)
        {
            case "mapSceneName": evidence.Observe(MapField.MapSceneName); evidence.MapSceneName = json.ReadSkippedText(); break;
            case "cacheSceneName": evidence.Observe(MapField.CacheSceneName); evidence.CacheSceneName = json.ReadSkippedText(); break;
            case "mapSceneObjectName": evidence.Observe(MapField.MapSceneObjectName); evidence.MapSceneObjectName = json.ReadSkippedText(); break;
            case "mapZone": evidence.Observe(MapField.MapZone); evidence.MapZone = json.ReadSkippedText(); break;
            case "mapZoneResolved": evidence.Observe(MapField.ZoneResolved); evidence.MapZoneResolved = json.ReadSkippedLiteral("true"); break;
            case "mapZoneRuntimeType": evidence.Observe(MapField.ZoneType); evidence.MapZoneType = json.ReadSkippedText(); break;
            case "mapZoneNumericValue": evidence.Observe(MapField.ZoneNumber); evidence.MapZoneNumber = json.ReadSkippedInt(); break;
            case "mapZoneResolutionException": evidence.Observe(MapField.ZoneException); evidence.MapZoneReportedException = !json.ReadSkippedLiteral("null"); break;
            case "mapSceneInstanceId": evidence.Observe(MapField.MapSceneInstance); evidence.MapSceneId = json.ReadSkippedInt(); break;
            case "error": evidence.MapZoneExportError = true; json.SkipValue(); break;
            default: json.SkipValue(); break;
        }
    }

    private static (string? Group, string? Reason) FishingMapDefault(string sceneName, SceneMapContextEvidence? evidence)
    {
        const MapField fields = MapField.Metadata | MapField.ActiveName | MapField.GameVersion | MapField.MatchStatus |
            MapField.SelectedName | MapField.SelectedScene | MapField.MapSceneName | MapField.CacheSceneName |
            MapField.MapSceneObjectName | MapField.MapZone | MapField.ZoneResolved | MapField.ZoneType |
            MapField.ZoneNumber | MapField.ZoneException | MapField.MatchCount | MapField.Matches |
            MapField.SelectedInstance | MapField.MapSceneInstance;
        if (evidence is null || evidence.MapZoneExportError || evidence.HasRepeated(fields) || evidence.MapMatchStatus != "unambiguous" ||
            evidence.ActiveSceneName != sceneName || evidence.SelectedMapSceneName != sceneName ||
            evidence.MapSceneName != sceneName ||
            (evidence.Saw(MapField.CacheSceneName) && evidence.CacheSceneName != sceneName) ||
            (evidence.Saw(MapField.MapSceneObjectName) && evidence.MapSceneObjectName != sceneName) ||
            evidence.MapZoneResolved != true || evidence.MapZoneType != "GlobalEnums.MapZone" ||
            !ReadableIdentity(evidence.MapZone) || evidence.MapZoneNumber is null || evidence.MapZoneReportedException ||
            !FishingMapClaimsAgree(sceneName, evidence))
            return (null, "No verified map zone for the normal catch group");

        // Verified against 1.1.33404 GlobalSettings.Reelbugs.mapZoneDefaultGroups
        // and the exact ReelbugGroup asset names in reelbuggroups.bundle.
        return (evidence.GameVersion, evidence.MapZone, evidence.MapZoneNumber) switch
        {
            ("1.1.33404", "CLOVER", 21) => ("Verdania", null),
            ("1.1.33404", "ABYSS", 37) => ("Pharloom Generic", null),
            _ => (null, "No supported map-zone default for the captured game version and zone")
        };
    }

    private static bool FishingMapClaimsAgree(string sceneName, SceneMapContextEvidence evidence)
    {
        var id = evidence.SelectedMapSceneId ?? evidence.MapSceneId ?? evidence.MapMatch?.InstanceId;
        return (!evidence.Saw(MapField.MatchCount) || evidence.MapMatchCount == 1) &&
            (!evidence.Saw(MapField.SelectedInstance) || evidence.SelectedMapSceneId is int and not 0 && evidence.SelectedMapSceneId == id) &&
            (!evidence.Saw(MapField.MapSceneInstance) || evidence.MapSceneId is int and not 0 && evidence.MapSceneId == id) &&
            (!evidence.Saw(MapField.Matches) || evidence.MapMatch is { } match && match.InstanceId == id &&
                match.CacheSceneName == sceneName && match.SceneName == sceneName);
    }

    private void ResolveFishing(SceneDumpReview review, SceneMapContextEvidence? mapContext)
    {
        var fsms = fishingFsms!;
        var incompleteChildren = fishingIncompleteChildren!;
        fishingFsms = null;
        fishingIncompleteChildren = null;
        var nodes = SceneTransport.Flatten(review.RootObjects).ToArray();
        var surfaces = nodes.Where(n => n.Name == "Splash Surface" && n.Components.Any(c => c.Type == FishingCollider) &&
            n.Components.Any(c => checkComponentClaims![c].FsmNames.Contains(Splash))).ToArray();
        var lavaOwners = nodes.Where(n => n.Components.Any(c => checkComponentClaims![c].Outer.Contains(FishingLava) ||
            checkComponentClaims[c].Inner.Contains(FishingLava))).ToArray();
        if (surfaces.Length == 0 && lavaOwners.Length == 0) return;
        var byId = nodes.ToDictionary(n => n.Id);
        var byCapture = nodes.Where(n => n.CaptureInstanceId is int and not 0).ToLookup(n => n.CaptureInstanceId!.Value);
        List<SceneFishingPool> pools = [];
        foreach (var surface in surfaces)
        {
            List<string> restrictions = [];
            var surfacePath = Path(surface, out var reliablePath);
            if (!reliablePath || !surface.HasReliableWorldComponents ||
                !surface.Components.Any(c => checkComponentClaims![c].Proves(FishingCollider)))
                restrictions.Add("Uncertain surface hierarchy or collider evidence");
            var splash = Fsm(surface, Splash);
            if (splash is not { HasLureRoute: true }) restrictions.Add("No verified Splash Lure route");
            SceneDumpObject? region = null;
            CheckFields? water = null;
            if (splash?.Region is { Valid: true, InstanceId: int locator } &&
                placementIdentities?.CaptureClaims.GetValueOrDefault(locator) == 1 &&
                byCapture[locator].Take(2).ToArray() is [var target] &&
                target.HasReliableWorldIdentity && target.HasReliableWorldComponents &&
                target.Components.Where(c => checkComponentClaims![c].Claims(FishingRegion)).Take(2).ToArray() is [var component] &&
                checkComponents!.TryGetValue(component, out water))
                region = target;
            string? regionPath = null;
            if (region is null) restrictions.Add("Water-region link missing or ambiguous");
            else
            {
                regionPath = Path(region, out var reliableRegion);
                if (!reliableRegion) restrictions.Add("Uncertain water-region hierarchy");
            }
            if (surface.ActiveInHierarchy == false || region?.ActiveInHierarchy == false)
                restrictions.Add("Inactive in this snapshot");
            else if (surface.ActiveInHierarchy != true || region is { ActiveInHierarchy: not true } ||
                !surface.HasReliableActivity || region is { HasReliableActivity: false })
                restrictions.Add("Activity could not be verified");
            if (water is not null && water.Get("rejectReelbugLure")?.Flag != false)
                restrictions.Add(water.Get("rejectReelbugLure")?.Flag == true ? "Rejects Reelbug lures" : "Lure restriction could not be verified");
            var group = Group(water, "reelbugGroup");
            string? mapDefaultReason = null;
            var usesMapZoneDefault = false;
            // Get returns no fact for a missing, duplicated or unreadable member.
            // Only the explicit null token allows the game-version mapping.
            if (group is null && restrictions.Count == 0 && water?.Get("reelbugGroup") is { Null: true } &&
                region is { } linked && checkOwnerClaims![linked].ReadableSaltsporeOwner &&
                checkOwnerClaims[surface].ReadableSaltsporeOwner &&
                (splash?.Region?.Name is not { } linkedName || linkedName == linked.Name))
            {
                (group, mapDefaultReason) = FishingMapDefault(review.SceneName, mapContext);
                usesMapZoneDefault = group is not null;
            }
            if (group is null or SceneFishingSource.NoCatch)
                restrictions.Add(group ?? mapDefaultReason ?? "No verified normal catch group");
            if (review.SceneName == "Bay_Cave_10" && group == "Bay Kelp Deep Boss")
                restrictions.Add("Boss-only catch group");
            var volt = Fsm(surface, Volt);
            var min = volt?.MinX;
            var max = volt?.MaxX;
            var y = splash?.Y;
            var placementRestriction = min is not { } x1 || max is not { } x2 || y is not { } surfaceY ||
                !double.IsFinite(surfaceY) || !double.IsFinite(x2 - x1) || x2 <= x1
                ? "Uninitialized or unusable world bounds" : null;
            pools.Add(new(surface.Id, SceneFishingSourceKind.Water, surfacePath, regionPath, group, Group(water, "reelbugGroupPersistent"),
                water?.Get("reelbugGroupPersistentChance")?.Number, min, max, y, restrictions, placementRestriction)
                { UsesMapZoneDefault = usesMapZoneDefault });
        }
        foreach (var owner in lavaOwners)
        {
            List<string> restrictions = [];
            var path = Path(owner, out var reliablePath);
            var lava = owner.Components.Where(c => checkComponentClaims![c].Claims(FishingLava))
                .Take(2).ToArray() is [var box] && checkComponentClaims![box].Proves(FishingLava) &&
                checkComponents!.TryGetValue(box, out var fields) ? fields : null;
            if (!reliablePath || !owner.HasReliableWorldComponents || lava is null)
                restrictions.Add("Uncertain LavaBox owner or component evidence");
            if (owner.Components.Where(c => checkComponentClaims![c].Claims(FishingCollider))
                    .Take(2).ToArray() is not [var collider] || !checkComponentClaims![collider].Proves(FishingCollider))
                restrictions.Add("No verified BoxCollider2D on the LavaBox owner");
            if (owner.ActiveInHierarchy == false)
                restrictions.Add("Inactive in this snapshot");
            else if (owner.ActiveInHierarchy != true || !owner.HasReliableActivity)
                restrictions.Add("Activity could not be verified");
            if (lava?.Get("isLavaFall")?.Flag != false)
                restrictions.Add(lava?.Get("isLavaFall")?.Flag == true ? "Lava fall" : "Non-fall status could not be verified");
            if (lava?.Get("rejectReelbugLure")?.Flag != false)
                restrictions.Add(lava?.Get("rejectReelbugLure")?.Flag == true ? "Rejects Reelbug lures" : "Lure restriction could not be verified");
            var group = Group(lava, "reelbugGroup");
            if (group is null or SceneFishingSource.NoCatch)
                restrictions.Add(group ?? "No verified normal catch group");

            // Supported captures report the collider type, not its owned world
            // bounds. The owner transform and Corpse Detector are not placement.
            pools.Add(new(owner.Id, SceneFishingSourceKind.Lava, path, null, group, Group(lava, "reelbugGroupPersistent"),
                lava?.Get("reelbugGroupPersistentChance")?.Number, null, null, null, restrictions,
                "LavaBox world collider bounds unavailable in the capture"));
        }
        review.FishingPools = pools;

        FishingFsm? Fsm(SceneDumpObject node, string name) =>
            node.Components.Where(c => checkComponentClaims![c].Claims("PlayMakerFSM") &&
                checkComponentClaims[c].ClaimsFsmName(name)).Take(2).ToArray() is [var component] &&
                checkComponentClaims![component].FsmNames is [var declared] && declared == name &&
                fsms.TryGetValue(component, out var facts) ? facts : null;

        string Path(SceneDumpObject node, out bool reliable)
        {
            var segments = new Stack<string>();
            reliable = true;
            while (true)
            {
                reliable &= node.HasReliableWorldIdentity;
                var parent = node.ParentId is { } id ? byId[id] : null;
                var siblings = parent?.Children ?? review.RootObjects;
                if (parent is not null) reliable &= !incompleteChildren.Contains(parent.Id);
                var occurrence = 0;
                foreach (var sibling in siblings.TakeWhile(s => s != node))
                {
                    if (sibling.Name == node.Name) occurrence++;
                    if (!sibling.HasReliableWorldIdentity && checkOwnerClaims![sibling].Claims(node.Name)) reliable = false;
                }
                var escaped = node.Name.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
                segments.Push($"\"{escaped}\"[{occurrence.ToString(CultureInfo.InvariantCulture)}]");
                if (parent is null) return string.Join('/', segments);
                node = parent;
            }
        }

        static string? Group(CheckFields? region, string field)
        {
            var group = region?.Get(field);
            var name = group?.String("name");
            return group?.String("type") == "ReelbugGroup" && ReadableIdentity(name) ? name : null;
        }
    }
}
