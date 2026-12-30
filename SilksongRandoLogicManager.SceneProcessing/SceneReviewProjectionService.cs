using System.Globalization;
using CheckSoulText = SilksongRandoLogicManager.Contracts.CheckSoulText;

namespace Silksong_Rando_Logic_Manager.Services;

public sealed class SceneReviewProjectionService
{
    public SceneReviewSpatialProjection Project(IEnumerable<SceneDumpObject> nodes, IReadOnlySet<Guid> visibleObjectIds, Guid? hoveredObjectId)
    {
        return Project(CreatePoints(nodes), visibleObjectIds, hoveredObjectId);
    }

    public IReadOnlyList<SceneReviewPoint> CreatePoints(IEnumerable<SceneDumpObject> nodes) => Flatten(nodes)
            .Select(node => (node.Id, node.Classification, Position: Position(node)))
            .Where(item => item.Position is not null)
            .Select(item => new SceneReviewPoint(item.Id, item.Position!.Value.X, -item.Position.Value.Y, item.Classification))
            .ToArray();

    public SceneReviewSpatialProjection Project(IReadOnlyList<SceneReviewPoint> allPoints, IReadOnlySet<Guid> visibleObjectIds, Guid? hoveredObjectId)
    {
        var points = allPoints.Where(point => visibleObjectIds.Contains(point.Id)).ToArray();
        var hoveredPoint = allPoints.SingleOrDefault(point => point.Id == hoveredObjectId);
        var bounds = Bounds(hoveredPoint is null ? points : points.Append(hoveredPoint).ToArray());
        return new SceneReviewSpatialProjection(points, hoveredPoint, bounds);
    }

    public IReadOnlyDictionary<string, int> CountCheckIdentities(IEnumerable<SceneDumpObject> nodes) => nodes
        .Where(node => node.Classification is SceneDumpClassification.Check or SceneDumpClassification.Enemy)
        .Select(SceneDumpIdentity.GameId).Where(id => !string.IsNullOrWhiteSpace(id))
        .GroupBy(id => id!.Trim(), StringComparer.OrdinalIgnoreCase)
        .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);

    public SceneReviewImportDraft CreateDraft(SceneDumpObject node, SceneImportPreview preview, Guid? targetRoomId,
        IReadOnlyDictionary<string, int> checkIdentityCounts)
    {
        var targetMatches = SceneImportMatching.MatchObject(node, preview.Transitions,
                preview.Checks.Where(record => SceneImportMatching.IsOrdinaryCheckTarget(record.LocationType))).Matches
            .Where(match => match.RoomId == targetRoomId && match.Classification ==
                (node.Classification == SceneDumpClassification.Exit ? SceneDumpClassification.Exit : SceneDumpClassification.Check))
            .ToArray();
        var gameId = SceneDumpIdentity.GameId(node);
        var uniqueIncoming = node.Classification == SceneDumpClassification.Exit ||
            gameId is not null && checkIdentityCounts.TryGetValue(gameId.Trim(), out var count) && count == 1;
        Guid? updateId = uniqueIncoming && targetMatches.Length == 1 ? targetMatches[0].RecordId : null;
        var name = updateId is { } id ? SelectableRecords(preview, node.Classification, targetRoomId).Single(record => record.Id == id).FriendlyName : node.Name;
        return new SceneReviewImportDraft(node.Id, updateId is null ? SceneImportMode.Create : SceneImportMode.Update, updateId, name);
    }

    public IReadOnlyList<SceneImportSelectableRecord> SelectableRecords(SceneImportPreview preview, SceneDumpClassification classification, Guid? targetRoomId) =>
        (classification == SceneDumpClassification.Exit ? preview.Transitions : preview.Checks)
            .Where(record => record.RoomId == targetRoomId &&
                (classification == SceneDumpClassification.Exit || SceneImportMatching.IsOrdinaryCheckTarget(record.LocationType)))
            .ToArray();

    public IReadOnlyDictionary<Guid, SceneReviewImportDraft> WorkbenchDrafts(IReadOnlyList<SceneDumpObject> importableNodes,
        SceneImportPreview preview, SceneWorkbenchTargets targets, IReadOnlyDictionary<Guid, SceneReviewImportDraft> deliberateChoices)
    {
        var counts = CountCheckIdentities(importableNodes);
        var result = new Dictionary<Guid, SceneReviewImportDraft>();
        var exactByObject = importableNodes.ToDictionary(node => node.Id,
            node => targets.For(node.Classification).Exact(SceneDumpIdentity.GameId(node)));
        var reserved = new HashSet<Guid>();
        var automatic = new List<SceneDumpObject>();
        foreach (var node in importableNodes)
        {
            if (deliberateChoices.TryGetValue(node.Id, out var deliberate) && deliberate.HasDeliberateRecordSelection &&
                (deliberate.Mode == SceneImportMode.Create && deliberate.ExistingRecordId is null ||
                 deliberate.Mode == SceneImportMode.Update && targets.For(node.Classification).Find(deliberate.ExistingRecordId) is not null))
            {
                result[node.Id] = deliberate;
                if (deliberate.ExistingRecordId is { } manualTarget) reserved.Add(manualTarget);
                continue;
            }
            automatic.Add(node);
        }
        // Exact identity claims have precedence, including blocked claims: cohorts may not borrow their targets.
        var exactClaims = automatic.SelectMany(node => exactByObject[node.Id].Select(record => (node.Id, Target: record.Id)))
            .GroupBy(claim => claim.Target).ToDictionary(group => group.Key, group => group.Count());
        foreach (var node in automatic)
        {
            var choices = targets.For(node.Classification);
            var exact = exactByObject[node.Id];
            var uniqueIncoming = node.Classification == SceneDumpClassification.Exit ||
                counts.GetValueOrDefault(SceneDumpIdentity.GameId(node)?.Trim() ?? string.Empty) == 1;
            Guid? target = exact.Count == 1 && uniqueIncoming && (node.Classification != SceneDumpClassification.Enemy ||
                !reserved.Contains(exact[0].Id) && exactClaims[exact[0].Id] == 1) ? exact[0].Id : null;
            var reason = target is not null ? "Unique exact game ID" : string.Empty;
            var unresolved = node.Classification == SceneDumpClassification.Check && target is null;
            if (unresolved)
                reason = exact.Count > 0 || !uniqueIncoming
                    ? "Unresolved — ambiguous or competing exact identity claims"
                    : "Unresolved — no unique eligible exact game ID match; choose an existing target or Create new";
            if (node.Classification == SceneDumpClassification.Enemy && target is null)
            {
                if (exact.Count > 0 || counts.GetValueOrDefault(SceneDumpIdentity.GameId(node)?.Trim() ?? string.Empty) > 1)
                {
                    unresolved = true;
                    reason = "Unresolved — ambiguous or competing exact identity claims";
                }
                else
                {
                    var suggestions = choices.Records.Where(record => SameSpecies(node, record, preview) || EqualXY(node, record)).ToArray();
                    if (suggestions.Length > 0)
                    {
                        unresolved = true;
                        reason = "Unresolved — " + string.Join("; ", suggestions.Select(record => $"{record.FriendlyName}: " +
                            (SameSpecies(node, record, preview) ? "species/name" : "world XY") +
                            (WorldConflict(node, record) ? ", known world conflict" : string.Empty)));
                    }
                }
            }
            var current = choices.Find(target);
            result[node.Id] = new(node.Id, target is null ? SceneImportMode.Create : SceneImportMode.Update, target, current?.FriendlyName ?? node.Name)
            { Unresolved = unresolved, MatchReason = reason, Requirements = current?.Requirements ?? SceneEnemySpawnNotesResolver.EnemyRequirements(node),
                Notes = current?.Notes ?? SceneEnemySpawnNotesResolver.EnemyNotes(node) };
        }
        foreach (var claim in automatic.Where(node => node.Classification != SceneDumpClassification.Enemy && result[node.Id].ExistingRecordId is not null)
            .GroupBy(node => result[node.Id].ExistingRecordId).Where(group => group.Count() > 1))
            foreach (var node in claim) result[node.Id] = result[node.Id] with
            { Mode = SceneImportMode.Create, ExistingRecordId = null, Unresolved = true, MatchReason = "Unresolved — competing automatic claims",
                 Requirements = SceneEnemySpawnNotesResolver.EnemyRequirements(node),
                 Notes = SceneEnemySpawnNotesResolver.EnemyNotes(node) };
        reserved.UnionWith(exactClaims.Keys);
        var remaining = automatic.Where(node => node.Classification == SceneDumpClassification.Enemy &&
            exactByObject[node.Id].Count == 0).ToArray();
        var enemyRecords = targets.For(SceneDumpClassification.Enemy).Records;
        var edges = remaining.ToDictionary(node => node.Id, node => enemyRecords
            .Where(record => !reserved.Contains(record.Id) && SameSpecies(node, record, preview) && EqualXY(node, record) && !WorldConflict(node, record)).ToArray());
        // Inspect the entire residual graph, never shrink it by Apply, visibility, or earlier composite allocations.
        var handled = new HashSet<Guid>();
        foreach (var node in remaining)
        {
            if (!handled.Add(node.Id)) continue;
            var candidates = edges[node.Id];
            if (candidates.Length == 0) continue;
            var ids = candidates.Select(record => record.Id).ToHashSet();
            var members = remaining.Where(peer => ids.SetEquals(edges[peer.Id].Select(record => record.Id))).ToArray();
            if (members.Any(peer => counts.GetValueOrDefault(SceneDumpIdentity.GameId(peer)?.Trim() ?? string.Empty) > 1)) continue;
            if (candidates.Length == 1)
            {
                // Retain the original single-candidate reverse-claim guard.
                if (members.Length == 1) Select(node, candidates[0], "Compatible species/name and equal imported world XY; no known world conflict");
                else foreach (var peer in members) result[peer.Id] = result[peer.Id] with { Unresolved = true, MatchReason = "Unresolved — competing automatic claims" };
                continue;
            }
            handled.UnionWith(members.Select(peer => peer.Id));
            if (members.Length != candidates.Length || remaining.Any(peer => !members.Contains(peer) && edges[peer.Id].Any(record => ids.Contains(record.Id))) ||
                !candidates.All(record => UniformEnemyTargets(candidates[0], record))) continue;
            var numbered = candidates.Select(record => (Record: record, Number: EnemyFriendlyNumber(record.FriendlyName))).ToArray();
            if (numbered.Any(item => item.Number is null) || numbered.Select(item => item.Number!.Value.Number).Distinct().Count() != candidates.Length ||
                numbered.Select(item => item.Number!.Value.Base).Distinct(StringComparer.Ordinal).Count() != 1) continue;
            var ordered = numbered.OrderBy(item => item.Number!.Value.Number).ToArray();
            for (var rank = 0; rank < members.Length; rank++)
                Select(members[rank], ordered[rank].Record, "Numbered one-to-one pairing of interchangeable Enemy group; capture order to FriendlyName number order");
        }
        return result;

        void Select(SceneDumpObject node, SceneImportSelectableRecord record, string reason) => result[node.Id] = result[node.Id] with
        { Mode = SceneImportMode.Update, ExistingRecordId = record.Id, FriendlyName = record.FriendlyName,
            Unresolved = false, MatchReason = reason, Requirements = record.Requirements, Notes = record.Notes };
    }

    private static bool UniformEnemyTargets(SceneImportSelectableRecord a, SceneImportSelectableRecord b) =>
        a.Requirements == b.Requirements && a.Notes == b.Notes && a.LocationType == b.LocationType &&
        string.Equals(CheckSoulText.Normalize(a.Soul), CheckSoulText.Normalize(b.Soul), StringComparison.Ordinal) &&
        a.X == b.X && a.Y == b.Y && a.Z == b.Z && a.EnemyEquivalence is not null && a.EnemyEquivalence == b.EnemyEquivalence;

    private static (string Base, int Number)? EnemyFriendlyNumber(string name)
    {
        var current = name.Trim();
        var split = current.LastIndexOf(' ');
        if (split < 1) return null;
        var suffix = current[(split + 1)..];
        if (suffix.Length == 0 || suffix.Any(character => character is < '0' or > '9') ||
            !int.TryParse(suffix, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number <= 0) return null;
        var basis = RequirementCatalogueLanguage.NormalizeIdentification(current[..split]);
        return basis.Length == 0 ? null : (basis, number);
    }

    private static bool EqualXY(SceneDumpObject node, SceneImportSelectableRecord record) =>
        node.WorldPosition is { X: { } x, Y: { } y } && record.X is { } a && record.Y is { } b &&
        double.IsFinite(x) && double.IsFinite(y) && double.IsFinite(a) && double.IsFinite(b) && x == a && y == b;
    private static bool SameSpecies(SceneDumpObject node, SceneImportSelectableRecord record, SceneImportPreview preview)
    {
        var names = node.JournalName is { } journal ? preview.EnemyNames.Where(mapping =>
            RequirementCatalogueLanguage.NormalizeIdentification(mapping.OutputValue) == RequirementCatalogueLanguage.NormalizeIdentification(journal)).ToArray() : [];
        var basis = names.Length == 1 ? names[0].Name : node.JournalName ?? EnemyFallbackComparisonName(node.Name);
        // Authored names are weak evidence, never sufficient alone. Strip only a numeric friendly-name suffix, never game IDs.
        var current = record.FriendlyName.Trim();
        var split = current.LastIndexOf(' ');
        if (split >= 0 && int.TryParse(current[(split + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0) current = current[..split];
        var key = RequirementCatalogueLanguage.NormalizeIdentification(basis);
        return key.Length > 0 && key == RequirementCatalogueLanguage.NormalizeIdentification(current);
    }
    private static string EnemyFallbackComparisonName(string name)
    {
        // Only transient weak-name evidence loses one terminal " (ASCII digits)".
        // Journal/canonical names, generated names and opaque IDs never use this helper.
        var trimmed = name.Trim();
        if (!trimmed.EndsWith(')')) return trimmed;
        var index = trimmed.Length - 2;
        var lastDigit = index;
        while (index >= 0 && trimmed[index] is >= '0' and <= '9') index--;
        if (index == lastDigit || index < 1 || trimmed[index] != '(' || trimmed[index - 1] != ' ') return trimmed;
        var basis = trimmed[..(index - 1)].TrimEnd();
        return basis.Length > 0 ? basis : trimmed;
    }
    private static bool WorldConflict(SceneDumpObject node, SceneImportSelectableRecord record) =>
        ScenePlacementWorldResolver.AutoRequirementWorld(record.Requirements.Trim()) switch
        {
            ScenePlacementWorldAvailability.NormalOnly => node.PlacementWorld == ScenePlacementWorldAvailability.BlackThreadOnly,
            ScenePlacementWorldAvailability.BlackThreadOnly => node.PlacementWorld == ScenePlacementWorldAvailability.NormalOnly,
            _ => false
        };

    public SceneReviewSpatialProjection ProjectWorkbench(IReadOnlyList<SceneReviewPoint> shownPoints, SceneReviewBounds? frame, bool fitVisibleDots)
    {
        var extent = frame is null || fitVisibleDots ? shownPoints.ToList() : [];
        if (frame is not null)
        {
            extent.Add(new(Guid.Empty, frame.X, frame.Y, SceneDumpClassification.Other));
            extent.Add(new(Guid.Empty, frame.X + frame.Width, frame.Y + frame.Height, SceneDumpClassification.Other));
        }
        return new(shownPoints, null, Bounds(extent));
    }

    private static IEnumerable<(string Key, SceneImportEnemyName Entry)> UniqueJournalEntries(SceneImportPreview preview) =>
        preview.EnemyNames
            .GroupBy(mapping => RequirementCatalogueLanguage.NormalizeIdentification(mapping.OutputValue), StringComparer.Ordinal)
            .Where(group => group.Key.Length != 0 && group.Select(mapping => mapping.Id).Distinct().Count() == 1)
            .Select(group => (group.Key, Entry: group.First()));

    public static IReadOnlyDictionary<string, string> CanonicalJournalNames(SceneImportPreview preview) =>
        UniqueJournalEntries(preview).Where(mapping => !string.IsNullOrWhiteSpace(mapping.Entry.Name))
            .ToDictionary(mapping => mapping.Key, mapping => mapping.Entry.Name, StringComparer.Ordinal);

    public static IReadOnlyDictionary<string, string> CanonicalJournalOutputs(SceneImportPreview preview) =>
        UniqueJournalEntries(preview).ToDictionary(mapping => mapping.Key, mapping => mapping.Entry.OutputValue, StringComparer.Ordinal);

    public static string? ProposedSoul(SceneDumpObject node, IReadOnlyDictionary<string, string> canonicalOutputs) =>
        node.JournalName is { } journal
            ? canonicalOutputs.GetValueOrDefault(RequirementCatalogueLanguage.NormalizeIdentification(journal)) : null;

    public void AllocateNames(IEnumerable<SceneDumpObject> sourceOrder, SceneImportPreview preview, Guid? targetRoomId,
        IDictionary<Guid, SceneReviewImportDraft> drafts, IDictionary<Guid, SceneReviewSpawnerDraft>? spawners = null)
    {
        var nodes = sourceOrder.ToArray();
        var canonicalNames = CanonicalJournalNames(preview);
        var createIds = nodes.Where(node => drafts.TryGetValue(node.Id, out var draft) && draft.Mode == SceneImportMode.Create).Select(node => node.Id).ToHashSet();
        var reserved = new HashSet<string>(preview.Transitions.Concat(preview.Checks)
            .Where(record => record.RoomId == targetRoomId).Select(record => record.FriendlyName.Trim()), StringComparer.OrdinalIgnoreCase);
        foreach (var draft in drafts.Values.Where(draft => createIds.Contains(draft.ObjectId) && draft.AuthoredName is not null))
            reserved.Add(draft.AuthoredName!.Trim());
        if (spawners is not null)
            foreach (var draft in spawners.Values.Where(d => d.Disposition == SceneSpawnerDisposition.Create && d.AuthoredName is not null))
                reserved.Add(draft.AuthoredName!.Trim());
        foreach (var node in nodes)
        {
            if (!drafts.TryGetValue(node.Id, out var draft) || draft.Mode != SceneImportMode.Create) continue;
            if (draft.AuthoredName is { } authored) { drafts[node.Id] = draft with { FriendlyName = authored }; continue; }
            var basis = node.JournalName ?? node.Name;
            var enemy = node.Classification == SceneDumpClassification.Enemy;
            if (enemy && node.JournalName is { } journal)
                basis = JournalDisplayName(journal);
            drafts[node.Id] = draft with { FriendlyName = Reserve(basis, enemy) };
        }
        if (spawners is not null)
            foreach (var (id, draft) in spawners.ToArray())
                if (draft.Disposition == SceneSpawnerDisposition.Create)
                    spawners[id] = draft with { FriendlyName = draft.AuthoredName ?? Reserve(
                        draft.Candidate.JournalName is { } journal ? $"{JournalDisplayName(journal)} Spawner" : "Spawner", true) };

        string JournalDisplayName(string journal) =>
            canonicalNames.TryGetValue(RequirementCatalogueLanguage.NormalizeIdentification(journal), out var canonical)
                ? canonical : journal;

        string Reserve(string basis, bool numbered)
        {
            var name = numbered ? $"{basis} 1" : basis;
            for (var number = 2; !reserved.Add(name.Trim()); number++)
                name = numbered ? $"{basis} {number.ToString(CultureInfo.InvariantCulture)}" : $"{basis} {number}";
            return name;
        }
    }

    public static IReadOnlyList<SceneReviewSpawnerDraft> SpawnerDrafts(
        IReadOnlyList<SceneSpawnerCandidate> candidates, SceneImportPreview preview, Guid? targetRoomId)
    {
        var claims = candidates.ToLookup(c => c.Identity, StringComparer.Ordinal);
        var existing = preview.Checks.Where(c => c.RoomId == targetRoomId && c.LocationType == CheckLocationTypeCatalogue.Spawner)
            .ToLookup(c => c.InGameId, StringComparer.Ordinal);
        return candidates.Select(candidate =>
        {
            var matches = existing[candidate.Identity].Take(2).ToArray();
            var disposition = claims[candidate.Identity].Count() > 1 || matches.Length > 1
                ? SceneSpawnerDisposition.Ambiguous : matches.Length == 1
                    ? SceneSpawnerDisposition.Present : SceneSpawnerDisposition.Create;
            return new SceneReviewSpawnerDraft(candidate, disposition,
                disposition == SceneSpawnerDisposition.Present ? matches[0].FriendlyName : "",
                Apply: disposition == SceneSpawnerDisposition.Create);
        }).ToArray();
    }

    private static SceneReviewBounds Bounds(IReadOnlyList<SceneReviewPoint> points)
    {
        if (points.Count == 0) return new SceneReviewBounds(-1, -1, 2, 2);
        var minX = points.Min(point => point.X);
        var maxX = points.Max(point => point.X);
        var minY = points.Min(point => point.Y);
        var maxY = points.Max(point => point.Y);
        var width = Math.Max(maxX - minX, 1d);
        var height = Math.Max(maxY - minY, 1d);
        return new SceneReviewBounds(minX - width * .03, minY - height * .03, width * 1.06, height * 1.06);
    }

    private static (double X, double Y)? Position(SceneDumpObject node) =>
        node.WorldPosition is { X: { } x, Y: { } y } && double.IsFinite(x) && double.IsFinite(y) ? (x, y) : null;

    private static IEnumerable<SceneDumpObject> Flatten(IEnumerable<SceneDumpObject> nodes) => nodes.SelectMany(node => new[] { node }.Concat(Flatten(node.Children)));
}

public sealed record SceneReviewSpatialProjection(IReadOnlyList<SceneReviewPoint> Points, SceneReviewPoint? HoveredPoint, SceneReviewBounds Bounds);
public sealed record SceneReviewPoint(Guid Id, double X, double Y, SceneDumpClassification Classification)
{
    public bool IsSpawner { get; init; }
}
public enum SceneSpawnerDisposition { Create, Present, Ambiguous }
public sealed record SceneReviewSpawnerDraft(SceneSpawnerCandidate Candidate, SceneSpawnerDisposition Disposition,
    string FriendlyName, bool Apply, string? AuthoredName = null);
public sealed record SceneReviewBounds(double X, double Y, double Width, double Height);
public sealed record SceneReviewImportDraft(Guid ObjectId, SceneImportMode Mode, Guid? ExistingRecordId, string FriendlyName, string? AuthoredName = null, bool HasDeliberateRecordSelection = false)
{
    public bool Apply { get; init; } = true;
    public bool Unresolved { get; init; }
    public string MatchReason { get; init; } = string.Empty;
    public string Requirements { get; init; } = string.Empty;
    public string Notes { get; init; } = string.Empty;
    public string? Soul { get; init; }
}
