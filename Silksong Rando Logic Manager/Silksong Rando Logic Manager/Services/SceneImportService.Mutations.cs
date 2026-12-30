using Microsoft.EntityFrameworkCore;
using Silksong_Rando_Logic_Manager.Data;
using CheckSoulText = SilksongRandoLogicManager.Contracts.CheckSoulText;
using FishingGroupText = SilksongRandoLogicManager.Contracts.FishingGroupText;

namespace Silksong_Rando_Logic_Manager.Services;

public sealed partial class SceneImportService
{
    public async Task<SceneApplyResult> ApplyV3Async(SceneApplyRequest request)
    {
        ValidateMutations(request);
        using var imageAdmission = sceneImages is null ? null : await sceneImages.AcquireLifecycleAsync(CancellationToken.None);
        using var publication = await publications.AcquireAsync();
        var identity = await admission.AuthorAsync(CancellationToken.None);
        var owner = identity.Owner;
        // Request cancellation stops body admission, not an admitted atomic write.
        await using var db = await dbContextFactory.CreateDbContextAsync();
        await using var transaction = await LogicWriteScope.BeginAsync(db, publication, identity.Actor, CancellationToken.None);
        var current = await ReadV3EvidenceAsync(db, request.SceneName, [], request.DestinationKeys, owner, CancellationToken.None,
            includeFishing: request.FishingFingerprint is not null);
        if (current.Fingerprint != request.Fingerprint || current.Destinations.Fingerprint != request.DestinationFingerprint ||
            current.Preview.Fishing?.Fingerprint != request.FishingFingerprint)
            throw new SceneEvidenceStaleException();
        var matching = current.Preview.MatchingRooms;
        Room room;
        if (request.Target.ExistingId is { } roomId)
        {
            if (!matching.Any(r => r.Id == roomId)) throw Ineligible("The selected target room is no longer an active scene-name match.");
            room = await db.Rooms.SingleAsync(r => r.Id == roomId);
        }
        else
        {
            if (matching.Count != 0 || string.IsNullOrWhiteSpace(request.SceneName)) throw Ineligible("A new room requires a nonblank unmatched scene identity.");
            room = new Room { FriendlyName = request.Target.NewFriendlyName!, InGameId = request.Target.NewInGameId,
                ReferenceId = await CreateUniqueReferenceIdAsync(db, request.SceneName, CancellationToken.None),
                SortOrder = await NextSortOrderAsync(db.Rooms.Where(r => !r.IsArchived && r.RoomGroupId == null), CancellationToken.None) };
            db.Rooms.Add(room);
        }
        var transitions = await db.RoomTransitions.Where(t => !t.IsArchived && t.RoomId == room.Id).ToDictionaryAsync(t => t.Id);
        var checks = await db.CheckLocations.Where(t => !t.IsArchived && t.RoomId == room.Id).ToDictionaryAsync(t => t.Id);
        RoomTransition Transition(Guid id) => transitions.TryGetValue(id, out var t) ? t : throw Ineligible("A transition target is no longer active in this room.");
        CheckLocation Check(Guid id, bool enemy) => checks.TryGetValue(id, out var c) && SceneImportMatching.IsWorkbenchCheckTarget(c.LocationType, enemy) &&
            c.LocationType != CheckLocationTypeCatalogue.Reelbugs && !SceneFishingSource.IsReserved(c.InGameId)
            ? c : throw Ineligible("A check target is no longer active in this room/category.");
        CheckLocation FishingCheck(Guid id) => checks.TryGetValue(id, out var c) && c.LocationType == CheckLocationTypeCatalogue.Reelbugs
            ? c : throw Ineligible("A Fishing target is no longer active in this room.");
        CheckLocation ArchivedCheck(SceneArchiveMutation archive) => archive.Family == SceneMutationFamily.Fishing
            ? FishingCheck(archive.Id) : Check(archive.Id, archive.Family == SceneMutationFamily.Enemy);
        // Validate all current ownership/category constraints before mutation.
        foreach (var u in request.TransitionUpdates) _ = Transition(u.Id);
        foreach (var u in request.CheckUpdates) _ = Check(u.Id, false);
        foreach (var u in request.EnemyUpdates)
        {
            var target = Check(u.Id, true);
            if (u.SoulChange is not { } soul) continue;
            if (!CheckSoulText.IsSceneEnemyTarget(target.LocationType))
                throw Ineligible("This check type cannot receive Soul edits from the Enemy review.");
            if (target.Soul != soul.Original) throw new SceneEvidenceStaleException();
        }
        foreach (var a in request.Archives)
            if (a.Family == SceneMutationFamily.Transition) _ = Transition(a.Id); else _ = ArchivedCheck(a);
        var existingSpawners = checks.Values.Where(c => c.LocationType == CheckLocationTypeCatalogue.Spawner)
            .Select(c => c.InGameId).ToHashSet(StringComparer.Ordinal);
        if (request.CheckCreates.Any(c => c.LocationType == CheckLocationTypeCatalogue.Spawner && existingSpawners.Contains(c.Metadata.InGameId)))
            throw Ineligible("A Spawner with this source identity is already present in the selected room. Restart current-record review.");
        if (request.Bounds is { } b)
        {
            if (b.Original != new SceneBoundsObservation(room.SceneMinX, room.SceneMinY, room.SceneMaxX, room.SceneMaxY)) throw new SceneEvidenceStaleException();
            if (b.Kind == SceneBoundsMutationKind.Initialize ? room.SceneMaxX is not null || room.SceneMaxY is not null
                : room.SceneMaxX is not { } mx || room.SceneMaxY is not { } my || !double.IsFinite(mx) || !double.IsFinite(my) || mx <= 0 || my <= 0)
                throw Ineligible("The bounds operation is no longer eligible.");
            if (!SceneBounds.TryGetSize(room.SceneMinX, room.SceneMinY, b.MaxX, b.MaxY, out _, out _))
                throw Ineligible("Imported scene maxima must exceed the retained minima and produce finite positive dimensions.");
        }
        var fishing = AdmitFishing(request, current.Preview.Fishing, room, checks);
        var fishingWrites = fishing.Count != 0 || request.Archives.Any(a => a.Family == SceneMutationFamily.Fishing);
        var boundsChange = request.Bounds is { } proposed && (room.SceneMaxX != proposed.MaxX || room.SceneMaxY != proposed.MaxY);
        var onlyFishingLabels = fishing.Count != 0 && !boundsChange &&
            request.TransitionCreates.Count == 0 && request.TransitionUpdates.Count == 0 &&
            request.CheckCreates.Count == 0 && request.CheckUpdates.Count == 0 &&
            request.EnemyUpdates.Count == 0 && request.Archives.Count == 0 &&
            fishing.All(p => p.Pool.Creates.Count == 0 && p.Pool.Matches.All(m => checks[m.CheckId].InGameId == m.SourceKey));
        // An unchanged Fishing match supplied directly to the API is not a reason
        // to run resolver or auto-grouping. Leave the ordinary empty Apply alone.
        if (!fishingWrites && request.FishingPools.Count != 0 && !boundsChange &&
            request.TransitionCreates.Count == 0 && request.TransitionUpdates.Count == 0 &&
            request.CheckCreates.Count == 0 && request.CheckUpdates.Count == 0 &&
            request.EnemyUpdates.Count == 0 && request.Archives.Count == 0)
            throw Ineligible("The selected Fishing matches already have their source keys. There are no Fishing changes to apply.");
        foreach (var a in request.Archives)
            if (a.Family == SceneMutationFamily.Transition) Transition(a.Id).IsArchived = true; else ArchivedCheck(a).IsArchived = true;
        foreach (var u in request.TransitionUpdates) SetMetadata(Transition(u.Id), u.Metadata);
        foreach (var u in request.CheckUpdates) SetMetadata(Check(u.Id, false), u.Metadata);
        var validateChecks = new List<CheckLocation>();
        foreach (var u in request.EnemyUpdates)
        {
            var c = Check(u.Id, true); SetMetadata(c, u.Metadata);
            if (c.Requirements != u.Requirements) validateChecks.Add(c);
            c.Requirements = u.Requirements; c.Notes = u.Notes;
            if (u.SoulChange is { } soul) c.Soul = CheckSoulText.Normalize(soul.Submitted);
        }
        var createdTransitions = new List<RoomTransition>(); var createdChecks = new List<CheckLocation>();
        var transitionOrder = await NextSortOrderAsync(db.RoomTransitions.Where(t => !t.IsArchived && t.RoomId == room.Id), CancellationToken.None);
        var checkOrder = await NextSortOrderAsync(db.CheckLocations.Where(t => !t.IsArchived && t.RoomId == room.Id), CancellationToken.None);
        foreach (var c in request.TransitionCreates)
        {
            var t = new RoomTransition { RoomId = room.Id, FriendlyName = c.FriendlyName, Requirements = c.Requirements,
                AnnotationSceneUnitX = c.Annotation.X, AnnotationSceneUnitY = c.Annotation.Y, EnableAnnotation = true,
                DestinationRoomReferenceText = c.Destination.NewTargetRoom ? room.ReferenceId : c.Destination.RoomReference,
                DestinationTransitionAliasText = c.Destination.TransitionAlias, SortOrder = transitionOrder++ };
            SetMetadata(t, c.Metadata); createdTransitions.Add(t);
        }
        foreach (var c in request.CheckCreates)
        {
            var t = new CheckLocation { RoomId = room.Id, FriendlyName = c.FriendlyName, Requirements = c.Requirements, Notes = c.Notes,
                LocationType = c.LocationType, Soul = CheckSoulText.Normalize(c.Soul),
                AnnotationSceneUnitX = c.Annotation.X, AnnotationSceneUnitY = c.Annotation.Y,
                EnableAnnotation = true, SortOrder = checkOrder++ };
            SetMetadata(t, c.Metadata); createdChecks.Add(t);
        }
        if (fishing.Count != 0)
        {
            var subroomOrder = await NextSortOrderAsync(db.Subrooms.Where(s => !s.IsArchived && s.RoomId == room.Id), CancellationToken.None);
            foreach (var (pool, reference) in fishing)
            {
                if (pool.NewSubroom is { } child)
                    db.Subrooms.Add(new Subroom { RoomId = room.Id, FriendlyName = child.FriendlyName, ReferenceId = reference,
                        SortOrder = subroomOrder++, EnableAnnotation = true, SceneUnitX = child.Frame.X, SceneUnitY = child.Frame.Y,
                        SceneUnitWidth = child.Frame.Width, SceneUnitHeight = child.Frame.Height });
                foreach (var match in pool.Matches)
                {
                    var check = FishingCheck(match.CheckId);
                    if (check.InGameId != match.SourceKey) check.InGameId = match.SourceKey;
                    if (match.LabelChange is { } label) check.FishingGroup = FishingGroupText.Normalize(label.Submitted);
                }
                var frame = pool.NewSubroom?.Frame ?? pool.ExistingAttachmentPoolFrame;
                foreach (var group in pool.Creates)
                    createdChecks.Add(new CheckLocation { RoomId = room.Id, FriendlyName = group.FriendlyName,
                        InGameId = group.SourceKey, LocationType = CheckLocationTypeCatalogue.Reelbugs,
                        FishingGroup = FishingGroupText.Normalize(group.FishingGroup),
                        AnnotationSceneUnitX = frame is null ? null : frame.X + frame.Width / 2,
                        AnnotationSceneUnitY = frame is null ? null : frame.Y + frame.Height / 2,
                        Requirements = group.Requirements, Notes = "", SubroomReferenceText = reference, EnableAnnotation = true,
                        SortOrder = checkOrder++ });
            }
        }
        if (boundsChange) SetMaxima(room, request.Bounds!.MaxX, request.Bounds.MaxY);
        db.AddRange(createdTransitions); db.AddRange(createdChecks);
        await db.SaveChangesAsync();
        if (!onlyFishingLabels)
        {
            var resolver = new LogicReferenceResolver(db);
            if (!fishingWrites) await resolver.ResolveAsync();
            else await resolver.ResolveFishingApplyAsync(room.Id,
                request.Archives.Where(a => a.Family == SceneMutationFamily.Fishing).Select(a => a.Id).ToArray());
            var context = await requirementStatus.LoadContextAsync(db, room.Id, CancellationToken.None);
            foreach (var t in createdTransitions) t.RequirementsParseSucceeded = requirementStatus.ValidateSafely(context, room.Id, t.Id, RequirementBearingRowKind.Transition, t.Requirements);
            foreach (var c in createdChecks.Concat(validateChecks)) c.RequirementsParseSucceeded = requirementStatus.ValidateSafely(context, room.Id, c.Id, RequirementBearingRowKind.Check, c.Requirements);
            using (db.SuppressAuditMetadata()) await db.SaveChangesAsync();
            if (await LogicCatalogService.TryAutoAssignRoomGroupFromMapZoneAsync(db, room, CancellationToken.None)) await db.SaveChangesAsync();
        }
        await transaction.FinalizeAsync(CancellationToken.None);
        var receipt = new SceneAppliedReceipt(room.Id, createdTransitions.Select(t => t.Id).ToArray(), createdChecks.Select(t => t.Id).ToArray(),
            request.TransitionUpdates.Select(u => u.Id).Concat(createdTransitions.Select(t => t.Id)).ToArray());
        var plan = await SceneAffectedPublication.PrepareAsync(db, publication, transaction, [room.Id]);
        var committed = new SceneApplyResult(receipt, null, plan.Recovery);
        var history = await transaction.CommitAsync(() => publication.PublishCommitted(plan.Publication));
        committed = committed with { HistoryWarning = history.Warning };
        try
        {
            // Detach the committed transaction before the fallible read snapshot.
            await transaction.DisposeAsync();
            await using var snapshot = await db.Database.BeginTransactionAsync();
            return committed with { Patch = await SceneAffectedPublication.ProjectAsync(db, plan, sceneImages) };
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Scene import committed; affected scalar projection unavailable.");
            return committed;
        }
    }

    private static void ValidateMutations(SceneApplyRequest r)
    {
        if (r.SceneName is null || string.IsNullOrEmpty(r.Fingerprint) || r.Target is null || r.Target.ExistingId == Guid.Empty ||
            r.DestinationKeys is null || r.DestinationKeys.Any(k => k is null) || r.DestinationKeys.Distinct(StringComparer.Ordinal).Count() != r.DestinationKeys.Count ||
            string.IsNullOrEmpty(r.DestinationFingerprint) || r.TransitionCreates is null || r.TransitionUpdates is null || r.CheckCreates is null ||
            r.CheckUpdates is null || r.EnemyUpdates is null || r.Archives is null || r.FishingPools is null)
            throw new SceneTransportException();
        ValidateFishingShape(r.FishingPools);
        if (r.Target.ExistingId is null ? r.Target.NewFriendlyName != r.SceneName || r.Target.NewInGameId != r.SceneName
            : r.Target.NewFriendlyName is not null || r.Target.NewInGameId is not null) throw new SceneTransportException();
        foreach (var c in r.TransitionCreates)
        {
            if (c is null || c.FriendlyName is null || c.Requirements is not ("" or "Act 3") || c.Destination is null ||
                c.Destination.NewTargetRoom && (r.Target.ExistingId is not null || c.Destination.RoomReference is not null)) throw new SceneTransportException();
            Metadata(c.Metadata); Annotation(c.Annotation, c.Metadata);
        }
        var spawnerIdentities = new HashSet<string>(StringComparer.Ordinal);
        foreach (var c in r.CheckCreates)
        {
            if (c is null || c.FriendlyName is null || c.Requirements is null || c.Notes is null ||
                c.LocationType is not (null or "enemy" or CheckLocationTypeCatalogue.Spawner) ||
                c.LocationType != "enemy" && c.Soul is not null ||
                c.LocationType is null && (c.Notes != "" || c.Requirements is not ("" or "Act 3"))) throw new SceneTransportException();
            Metadata(c.Metadata); Annotation(c.Annotation, c.Metadata);
            GenericCheckSource(c.Metadata);
            if (c.LocationType == CheckLocationTypeCatalogue.Spawner &&
                (c.Requirements != "" || c.Notes != "" || c.Metadata.X is null || c.Metadata.Y is null ||
                 c.Metadata.Z is not null || c.Metadata.LocalX is not null || c.Metadata.LocalY is not null || c.Metadata.LocalZ is not null ||
                 string.IsNullOrWhiteSpace(c.Metadata.InGameId) || !spawnerIdentities.Add(c.Metadata.InGameId)))
                throw new SceneTransportException();
        }
        foreach (var u in r.TransitionUpdates) { if (u is null) throw new SceneTransportException(); Metadata(u.Metadata); }
        foreach (var u in r.CheckUpdates) { if (u is null) throw new SceneTransportException(); Metadata(u.Metadata); GenericCheckSource(u.Metadata); }
        foreach (var u in r.EnemyUpdates) { if (u is null || u.Requirements is null || u.Notes is null) throw new SceneTransportException(); Metadata(u.Metadata); GenericCheckSource(u.Metadata); }
        if (r.Archives.Any(a => a is null || !Enum.IsDefined(a.Family))) throw new SceneTransportException();
        if (r.FishingPools.Count != 0 || r.Archives.Any(a => a.Family == SceneMutationFamily.Fishing))
        {
            if (string.IsNullOrEmpty(r.FishingFingerprint)) throw new SceneTransportException();
        }
        else if (r.FishingFingerprint is not null) throw new SceneTransportException();
        var ids = r.TransitionUpdates.Select(u => u.Id).Concat(r.CheckUpdates.Select(u => u.Id)).Concat(r.EnemyUpdates.Select(u => u.Id))
            .Concat(r.Archives.Select(a => a.Id)).Concat(r.FishingPools.SelectMany(p => p.Matches.Select(m => m.CheckId))).ToArray();
        if (ids.Any(id => id == Guid.Empty) || ids.Distinct().Count() != ids.Length) throw new SceneTransportException();
        if (r.Bounds is { } b && (b.Original is null || !Enum.IsDefined(b.Kind) || !double.IsFinite(b.MaxX) || !double.IsFinite(b.MaxY) || b.MaxX <= 0 || b.MaxY <= 0 ||
            !double.IsFinite(b.Original.MinX) || !double.IsFinite(b.Original.MinY) || !SceneBounds.FiniteOrNull(b.Original.MaxX) || !SceneBounds.FiniteOrNull(b.Original.MaxY))) throw new SceneTransportException();

        static void Metadata(SceneMetadata m)
        {
            if (m is null || new[] { m.X, m.Y, m.Z, m.LocalX, m.LocalY, m.LocalZ }.Any(v => !SceneBounds.FiniteOrNull(v))) throw new SceneTransportException();
        }
        static void GenericCheckSource(SceneMetadata m)
        {
            if (SceneFishingSource.IsReserved(m.InGameId)) throw new SceneTransportException();
        }
        static void Annotation(SceneInitialAnnotation a, SceneMetadata m)
        {
            var pair = m.X is not null && m.Y is not null;
            if (a is null || !a.Enabled || a.X != (pair ? m.X : null) || a.Y != (pair ? m.Y : null)) throw new SceneTransportException();
        }
    }
    private static void ValidateFishingShape(IReadOnlyList<SceneFishingPoolMutation> pools)
    {
        var identities = new HashSet<(SceneFishingSourceKind Kind, string Path)>();
        foreach (var pool in pools)
        {
            if (pool is null || pool.ExistingSubroomId == Guid.Empty || (pool.ExistingSubroomId is null) == (pool.NewSubroom is null) ||
                pool.Creates is null || pool.Matches is null || pool.Creates.Count + pool.Matches.Count == 0 ||
                pool.NewSubroom is not null && pool.Matches.Count != 0) throw new SceneTransportException();
            if (pool.NewSubroom is { } subroom && (string.IsNullOrWhiteSpace(subroom.FriendlyName) ||
                string.IsNullOrWhiteSpace(subroom.ReferenceId) || subroom.Frame is not { IsUsable: true })) throw new SceneTransportException();
            if (pool.ExistingAttachmentPoolFrame is { } frame &&
                (pool.ExistingSubroomId is null || pool.Creates.Count == 0 || !frame.IsUsable)) throw new SceneTransportException();
            (SceneFishingSourceKind Kind, string Path)? poolIdentity = null;
            var groupNames = new HashSet<string>(SceneFishingSource.IdentityComparer);
            if (pool.Creates.Any(g => g is null || string.IsNullOrWhiteSpace(g.FriendlyName) || g.Requirements is null) ||
                pool.Matches.Any(m => m is null)) throw new SceneTransportException();
            foreach (var key in pool.Creates.Select(g => g.SourceKey).Concat(pool.Matches.Select(m => m.SourceKey)))
            {
                if (!SceneFishingSource.TryRead(key, out var kind, out var path, out var label) ||
                    poolIdentity is { } identity && identity != (kind, path) || !groupNames.Add(label))
                    throw new SceneTransportException();
                poolIdentity = (kind, path);
            }
            if (!identities.Add(poolIdentity!.Value)) throw new SceneTransportException();
        }
    }

    private static IReadOnlyList<(SceneFishingPoolMutation Pool, string Reference)> AdmitFishing(SceneApplyRequest request,
        SceneFishingObservation? observed, Room room, IReadOnlyDictionary<Guid, CheckLocation> activeChecks)
    {
        if (request.FishingPools.Count == 0) return [];
        if (observed is null) throw new SceneEvidenceStaleException();
        var subrooms = observed.Subrooms.Where(s => s.RoomId == room.Id).ToArray();
        var existing = observed.Checks.Where(c => c.RoomId == room.Id).ToDictionary(c => c.Id);
        var subroomNames = subrooms.Select(s => s.FriendlyName.Trim()).ToHashSet(SceneFishingSource.NameComparer);
        var references = subrooms.Select(s => s.ReferenceId.Trim()).ToHashSet(SceneFishingSource.NameComparer);
        var archives = request.Archives.Where(a => a.Family != SceneMutationFamily.Transition).Select(a => a.Id).ToHashSet();
        var checkNames = activeChecks.Values.Where(c => !archives.Contains(c.Id)).Select(c => c.FriendlyName)
            .Concat(request.CheckCreates.Select(c => c.FriendlyName))
            .Select(SceneFishingSource.CheckNameKey).ToHashSet(SceneFishingSource.NameComparer);
        var bounds = new SceneBoundsObservation(room.SceneMinX, room.SceneMinY,
            request.Bounds?.MaxX ?? room.SceneMaxX, request.Bounds?.MaxY ?? room.SceneMaxY);
        List<(SceneFishingPoolMutation, string)> admitted = [];
        foreach (var pool in request.FishingPools)
        {
            string reference;
            if (pool.NewSubroom is { } subroom)
            {
                if (!subroomNames.Add(subroom.FriendlyName.Trim()) || !references.Add(subroom.ReferenceId.Trim()))
                    throw Ineligible("The Fishing subroom name or reference is already in use in this room.");
                if (!SceneFishingReview.Fits(subroom.Frame, bounds))
                    throw Ineligible("The Fishing subroom frame does not fit the effective room bounds.");
                reference = subroom.ReferenceId;
            }
            else
            {
                var target = subrooms.SingleOrDefault(s => s.Id == pool.ExistingSubroomId);
                if (target is null || !SceneFishingReview.IsUniqueReference(target, subrooms))
                    throw Ineligible("The selected active Fishing subroom no longer has an unambiguous reference.");
                if (pool.ExistingAttachmentPoolFrame is { } frame && !SceneFishingReview.Fits(frame, bounds))
                    throw Ineligible("The Fishing pool frame does not fit the effective room bounds.");
                if (pool.Matches.Any(m => !existing.TryGetValue(m.CheckId, out var check) ||
                    SceneFishingReview.CurrentTarget([check], subrooms)?.Id != target.Id))
                    throw Ineligible("A Fishing match no longer belongs to the selected active subroom.");
                reference = target.ReferenceId;
            }
            foreach (var group in pool.Creates)
                if (!checkNames.Add(SceneFishingSource.CheckNameKey(group.FriendlyName)))
                    throw Ineligible("The proposed Fishing check name is already in use in this room.");
            foreach (var match in pool.Matches)
                if (match.LabelChange is { } label &&
                    FishingGroupText.Normalize(activeChecks[match.CheckId].FishingGroup) != FishingGroupText.Normalize(label.Original))
                    throw new SceneEvidenceStaleException();
            var mutations = pool.Matches.Select(m => m.LabelChange is { } label &&
                FishingGroupText.Normalize(label.Original) == FishingGroupText.Normalize(label.Submitted)
                    ? m with { LabelChange = null } : m)
                .Where(m => activeChecks[m.CheckId].InGameId != m.SourceKey || m.LabelChange is not null).ToArray();
            if (pool.Creates.Count != 0 || mutations.Length != 0)
                admitted.Add((pool with { Matches = mutations }, reference));
        }
        // Evaluate final active claims for actual writes. Unchanged matches do
        // not reserve new keys; their existing claims are still in the active set.
        var matches = admitted.SelectMany(p => p.Item1.Matches).ToDictionary(m => m.CheckId);
        var creates = admitted.SelectMany(p => p.Item1.Creates).Select(c => c.SourceKey).ToArray();
        var claims = activeChecks.Values.Where(c => !archives.Contains(c.Id)).Select(c =>
                matches.TryGetValue(c.Id, out var match) ? match.SourceKey : c.InGameId)
            .Concat(creates).OfType<string>().ToLookup(key => key, SceneFishingSource.IdentityComparer);
        if (matches.Values.Select(m => m.SourceKey).Concat(creates).Any(k => claims[k].Count() != 1))
            throw Ineligible("The selected Fishing groups would leave competing active source claims.");
        return admitted;
    }
    private static SceneWorkbenchValidationException Ineligible(string text) => new(text);
    private static void SetMetadata(RoomTransition t, SceneMetadata m)
    { t.InGameId = m.InGameId; t.InGamePositionX = m.X; t.InGamePositionY = m.Y; t.InGamePositionZ = m.Z; t.LocalPositionX = m.LocalX; t.LocalPositionY = m.LocalY; t.LocalPositionZ = m.LocalZ; }
    private static void SetMetadata(CheckLocation t, SceneMetadata m)
    { t.InGameId = m.InGameId; t.InGamePositionX = m.X; t.InGamePositionY = m.Y; t.InGamePositionZ = m.Z; t.LocalPositionX = m.LocalX; t.LocalPositionY = m.LocalY; t.LocalPositionZ = m.LocalZ; }
}
