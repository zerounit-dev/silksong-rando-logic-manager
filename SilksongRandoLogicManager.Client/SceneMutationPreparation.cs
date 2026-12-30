using Silksong_Rando_Logic_Manager.Services;
using SilksongRandoLogicManager.Contracts;

namespace SilksongRandoLogicManager.Client;

internal static class SceneMutationPreparation
{
    public static SceneApplyRequest Prepare(SceneDumpReview review, SceneReviewEvidence evidence, SceneWorkbenchCommand command)
    {
        var nodes = SceneTransport.Flatten(review.RootObjects).Where(n => SceneDumpIdentity.IsImportable(n.Classification)).ToArray();
        if (command.Rows.Count != nodes.Length || command.Rows.Select(r => r.Instruction.ObjectId).Distinct().Count() != nodes.Length)
            throw Invalid("Incoming rows must be current transitions, checks or enemies.");
        var room = command.TargetRoomId is { } id ? evidence.Preview.MatchingRooms.SingleOrDefault(r => r.Id == id)
            : evidence.Preview.MatchingRooms.Count == 1 ? evidence.Preview.MatchingRooms[0] : null;
        if (command.TargetRoomId is not null && room is null)
            throw Invalid("The selected target room is no longer an active scene-name match.");
        if (room is null && (evidence.Preview.MatchingRooms.Count != 0 || string.IsNullOrWhiteSpace(review.SceneName)))
            throw Invalid("Select one of the matching active rooms before importing. A blank scene identity cannot create a room.");
        var assigned = command.Rows.Where(r => r.Instruction.ExistingRecordId is not null).Select(r => r.Instruction.ExistingRecordId!.Value).ToHashSet();
        if (assigned.Count != command.Rows.Count(r => r.Instruction.ExistingRecordId is not null))
            throw Invalid("An existing target is assigned more than once. Correct both incoming rows, including unchecked Apply rows.");
        for (var i = 0; i < nodes.Length; i++)
        {
            var r = command.Rows[i]; var instruction = r.Instruction; var node = nodes[i];
            if (instruction.ObjectId != node.Id || instruction.FriendlyName is null || r.Requirements is null || r.Notes is null ||
                !Enum.IsDefined(instruction.Mode) || r.Unresolved && instruction.ExistingRecordId is not null)
                throw Invalid("Incoming rows are malformed.");
            if (instruction.ExistingRecordId is { } target)
            {
                var records = node.Classification == SceneDumpClassification.Exit ? evidence.Preview.Transitions : evidence.Preview.Checks;
                if (instruction.Mode != SceneImportMode.Update || !records.Any(t => t.Id == target && t.RoomId == room?.Id &&
                    (node.Classification == SceneDumpClassification.Exit || IsCheckTarget(t, node.Classification))))
                    throw Invalid("A selected target is no longer active in this room/category. Choose another target.");
            }
            else if (instruction.Mode != SceneImportMode.Create) throw Invalid("Choose an existing target or Create new.");
        }
        if (command.Archives.Select(a => a.RecordId).Distinct().Count() != command.Archives.Count)
            throw Invalid("Each archive target must appear only once.");
        foreach (var archive in command.Archives)
        {
            if (!SceneDumpIdentity.IsImportable(archive.Classification)) throw Invalid("Archive targets must be transitions, checks or enemies.");
            var records = archive.Classification == SceneDumpClassification.Exit ? evidence.Preview.Transitions : evidence.Preview.Checks;
            if (!records.Any(t => t.Id == archive.RecordId && t.RoomId == room?.Id &&
                (archive.Classification == SceneDumpClassification.Exit || IsCheckTarget(t, archive.Classification))))
                throw Invalid("An archive target is no longer active in this room/category.");
        }
        var archives = command.Archives.Where(a => !assigned.Contains(a.RecordId)).Select(a => new SceneArchiveMutation(a.RecordId,
            a.Classification switch { SceneDumpClassification.Exit => SceneMutationFamily.Transition,
                SceneDumpClassification.Check => SceneMutationFamily.Check, SceneDumpClassification.Enemy => SceneMutationFamily.Enemy,
                _ => throw Invalid("Archive targets must be transitions, checks or enemies.") })).ToArray();
        // This is a local simulation of the retained importer's evolving active list,
        // after archives and before each source-ordered selected transition instruction.
        var destinationRooms = evidence.Destinations.Rooms.ToList();
        var sourceId = room?.Id ?? Guid.Empty; // Local intent identity only, never a persisted ID claim.
        if (room is null) destinationRooms.Add(new(sourceId, review.SceneName, ""));
        var transitions = evidence.Destinations.Transitions.Where(t => !archives.Any(a => a.Family == SceneMutationFamily.Transition && a.Id == t.Id)).ToList();
        var creates = new List<SceneTransitionCreate>(); var updates = new List<SceneTransitionUpdate>();
        var checks = new List<SceneCheckCreate>(); var checkUpdates = new List<SceneCheckUpdate>(); var enemyUpdates = new List<SceneEnemyUpdate>();
        var spawners = SceneReviewProjectionService.SpawnerDrafts(review.Spawners, evidence.Preview, room?.Id)
            .ToDictionary(draft => draft.Candidate.Id);
        var selectedSpawners = new HashSet<Guid>();
        foreach (var choice in command.SpawnerCreates)
        {
            if (choice.FriendlyName is null || !selectedSpawners.Add(choice.CandidateId) ||
                !spawners.TryGetValue(choice.CandidateId, out var draft) || draft.Disposition != SceneSpawnerDisposition.Create)
                throw Invalid("A Spawner no longer has an unclaimed source position in this room.");
            var point = draft.Candidate;
            if (string.IsNullOrWhiteSpace(point.Identity) || !double.IsFinite(point.X) || !double.IsFinite(point.Y))
                throw Invalid("A Spawner must have a source identity and finite world position.");
            checks.Add(new(choice.FriendlyName, new(point.Identity, point.X, point.Y, null, null, null, null),
                new(point.X, point.Y, true), "", "", CheckLocationTypeCatalogue.Spawner));
        }
        for (var i = 0; i < nodes.Length; i++)
        {
            var row = command.Rows[i]; if (!row.Apply || row.Unresolved) continue;
            var node = nodes[i]; var instruction = row.Instruction;
            var metadata = new SceneMetadata(SceneDumpIdentity.GameId(node), node.WorldPosition?.X, node.WorldPosition?.Y, node.WorldPosition?.Z,
                node.LocalPosition?.X, node.LocalPosition?.Y, node.LocalPosition?.Z);
            if (node.Classification != SceneDumpClassification.Exit && SceneFishingSource.IsReserved(metadata.InGameId))
                throw Invalid("A generic check mutation cannot use a Fishing source identity.");
            if (instruction.Mode == SceneImportMode.Update)
            {
                var target = instruction.ExistingRecordId!.Value;
                if (node.Classification == SceneDumpClassification.Exit)
                {
                    updates.Add(new(target, metadata));
                    var index = transitions.FindIndex(t => t.Id == target);
                    if (index >= 0) transitions[index] = transitions[index] with { InGameId = metadata.InGameId };
                }
                else if (node.Classification == SceneDumpClassification.Enemy)
                {
                    var observed = evidence.Preview.Checks.Single(t => t.Id == target);
                    var soul = CheckSoulText.Normalize(row.Soul);
                    if (CheckSoulText.IsSceneEnemyTarget(observed.LocationType))
                    {
                        var change = soul == CheckSoulText.Normalize(observed.Soul) ? null : new SceneEnemySoulChange(observed.Soul, soul);
                        var local = observed.EnemyEquivalence!;
                        if (change is null && metadata == new SceneMetadata(observed.InGameId, observed.X, observed.Y, observed.Z,
                                local.LocalX, local.LocalY, local.LocalZ) &&
                            row.Requirements == observed.Requirements && row.Notes == observed.Notes)
                            continue;
                        enemyUpdates.Add(new(target, metadata, row.Requirements, row.Notes) { SoulChange = change });
                    }
                    else enemyUpdates.Add(new(target, metadata, row.Requirements, row.Notes));
                }
                else checkUpdates.Add(new(target, metadata));
                continue;
            }
            var pair = metadata.X is { } x && metadata.Y is { } y && double.IsFinite(x) && double.IsFinite(y);
            var annotation = new SceneInitialAnnotation(pair ? metadata.X : null, pair ? metadata.Y : null, true);
            if (node.Classification == SceneDumpClassification.Exit)
            {
                var point = node.Components.SingleOrDefault(c => c.Type == "TransitionPoint");
                var rooms = point is null ? [] : destinationRooms.Where(r => Matches(r.InGameId, point.TargetScene)).ToArray();
                var entries = rooms.Length == 1 ? transitions.Where(t => t.RoomId == rooms[0].Id && Matches(t.InGameId, point!.EntryPoint)).ToArray() : [];
                var matched = rooms.Length == 1 && entries.Length == 1;
                creates.Add(new(instruction.FriendlyName, metadata, annotation, node.IsAct3Only ? "Act 3" : "",
                    new(matched && rooms[0].Id != Guid.Empty ? rooms[0].ReferenceId : null,
                        matched && rooms[0].Id == Guid.Empty, matched ? entries[0].Alias : null)));
                transitions.Add(new(node.Id, sourceId, metadata.InGameId, ""));
            }
            else checks.Add(new(instruction.FriendlyName, metadata, annotation,
                node.Classification == SceneDumpClassification.Enemy ? row.Requirements : node.IsAct3Only ? "Act 3" : "",
                node.Classification == SceneDumpClassification.Enemy ? row.Notes : "", node.Classification == SceneDumpClassification.Enemy ? "enemy" : null)
            { Soul = node.Classification == SceneDumpClassification.Enemy ? CheckSoulText.Normalize(row.Soul) : null });
        }
        SceneBoundsMutation? bounds = null;
        if (command.ApplyBounds)
        {
            var candidate = review.BoundsCandidate;
            var proposal = new SceneWorkbenchBounds(room, candidate);
            if (candidate is null || !proposal.CanSelectNew)
                throw Invalid("New bounds are unavailable for this room. Select Old to keep the saved bounds.");
            if (!proposal.CanEditReplacement && command.ReplacementDimensions is not null)
                throw Invalid("The selected bounds do not allow edited maxima.");
            var maxima = proposal.CanEditReplacement
                ? command.ReplacementDimensions ?? throw Invalid("Enter both replacement maxima, or select Old.")
                : candidate.Maxima;
            if (!proposal.Fits(maxima.Width, maxima.Height))
                throw Invalid("New maxima must exceed the retained minima and produce finite positive dimensions. Correct the maxima or select Old.");
            if (!proposal.IsEqual(maxima))
                bounds = new(proposal.CanInitialize ? SceneBoundsMutationKind.Initialize : SceneBoundsMutationKind.Replace,
                    proposal.Original, maxima.Width, maxima.Height);
        }
        else if (command.ReplacementDimensions is not null) throw Invalid("Edited maxima require selecting New bounds.");
        List<SceneFishingPoolMutation> fishing = [];
        List<SceneArchiveMutation> fishingArchives = [];
        if (command.FishingChoices.Count != 0 || command.FishingArchives.Count != 0)
        {
            var observed = evidence.Preview.Fishing ?? throw Invalid("Fishing review is unavailable.");
            var original = new SceneWorkbenchBounds(room, review.BoundsCandidate).Original;
            var effective = bounds is null ? original : original with { MaxX = bounds.MaxX, MaxY = bounds.MaxY };
            var current = SceneFishingReview.Prepare(review, evidence.Preview, room?.Id, effective, checks.Select(c => c.FriendlyName))
                .Where(d => d.Eligible).ToDictionary(d => d.Pool.PoolId);
            var active = observed.Checks.Where(c => c.RoomId == room?.Id).ToDictionary(c => c.Id);
            var seen = new HashSet<(Guid ObjectId, SceneFishingSourceKind Kind)>();
            var fishAssigned = new HashSet<Guid>();
            foreach (var choice in command.FishingChoices)
            {
                var decision = choice.Decision;
                if (!seen.Add(choice.PoolId) || !ReferenceEquals(choice.Observation, observed) || choice.RoomId != room?.Id ||
                    !current.TryGetValue(choice.PoolId, out var proposal) ||
                    !Enum.IsDefined(decision.Subroom) || !Enum.IsDefined(decision.Group) ||
                    (decision.Subroom == SceneFishingDisposition.Existing) != (decision.SubroomId is not null) ||
                    (decision.Group == SceneFishingDisposition.Existing) != (decision.CheckId is not null) ||
                    decision.SubroomId is { } subroomId && !proposal.Subrooms.Any(s => s.Id == subroomId) ||
                    decision.CheckId is { } checkId && !active.ContainsKey(checkId))
                    throw Invalid("A Fishing target or source is no longer available. Review the pool and group choices.");
                if (decision.CheckId is { } assignedCheckId && !fishAssigned.Add(assignedCheckId))
                    throw Invalid("A Fishing check is assigned more than once, including unchecked Apply rows.");
                var draft = proposal with { Decision = decision };
                if (!decision.Apply) continue;
                if ((decision.Subroom == SceneFishingDisposition.New || decision.Group == SceneFishingDisposition.New) &&
                    choice.Frame != draft.Frame)
                    throw Invalid("A selected Fishing frame changed. Remove the selection and review the current frame.");
                if (!draft.HasMutation) continue;
                var create = decision.Group == SceneFishingDisposition.New;
                if (create && string.IsNullOrWhiteSpace(decision.Name) ||
                    draft.NewSubroom is { } child && (string.IsNullOrWhiteSpace(child.FriendlyName) || string.IsNullOrWhiteSpace(child.ReferenceId)))
                    throw Invalid("Enter the new Fishing name and, for a new subroom, its name and reference.");
                fishing.Add(new(decision.SubroomId, draft.NewSubroom,
                    create ? [new(draft.SourceKey!, decision.Name, decision.Requirements, FishingGroupText.Normalize(decision.FishingGroup))] : [],
                    create ? [] : [new(decision.CheckId!.Value, draft.SourceKey!, draft.FishingGroupChanged
                        ? new(draft.SavedFishingGroup, FishingGroupText.Normalize(decision.FishingGroup)) : null)])
                {
                    ExistingAttachmentPoolFrame = create && decision.Subroom == SceneFishingDisposition.Existing ? choice.Frame : null
                });
            }
            if (seen.Count != current.Count) throw Invalid("Fishing review has changed. Review the current pools.");
            if (command.FishingArchives.Distinct().Count() != command.FishingArchives.Count ||
                command.FishingArchives.Any(id => !active.ContainsKey(id)))
                throw Invalid("A Fishing archive target is no longer active in this room.");
            // Assignment protection includes Apply-off and unresolved-but-assigned rows.
            // SI-MUT1 transports only the resulting eligible mutations.
            fishingArchives.AddRange(command.FishingArchives.Where(id => !fishAssigned.Contains(id))
                .Select(id => new SceneArchiveMutation(id, SceneMutationFamily.Fishing)));
        }
        return new(review.SceneName, evidence.Fingerprint, new(room?.Id, room is null ? review.SceneName : null, room is null ? review.SceneName : null),
            evidence.Destinations.Keys, evidence.Destinations.Fingerprint, creates, updates, checks, checkUpdates, enemyUpdates,
            archives.Concat(fishingArchives).ToArray(), bounds)
        { FishingPools = fishing, FishingFingerprint = fishing.Count == 0 && fishingArchives.Count == 0 ? null : evidence.Preview.Fishing!.Fingerprint };
    }
    private static bool IsCheckTarget(SceneImportSelectableRecord record, SceneDumpClassification category) =>
        record.LocationType != CheckLocationTypeCatalogue.Reelbugs && !SceneFishingSource.IsReserved(record.InGameId) &&
        SceneImportMatching.IsWorkbenchCheckTarget(record.LocationType, category == SceneDumpClassification.Enemy);
    private static bool Matches(string? a, string? b) => !string.IsNullOrWhiteSpace(a) && !string.IsNullOrWhiteSpace(b) && string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
    private static SceneWorkbenchValidationException Invalid(string message) => new(message);
}
