using SilksongRandoLogicManager.Contracts;

namespace Silksong_Rando_Logic_Manager.Services;

public sealed record SceneFishingDraft(SceneFishingPool Pool, string? SourceKey, SceneFishingFrame? Frame,
    SceneFishingDecision Decision, IReadOnlyList<SceneFishingSubroom> Subrooms, IReadOnlyList<SceneFishingCheck> Checks,
    string? ClaimIssue, IReadOnlyList<SceneImportSelectableRecord> Claimants)
{
    public bool Eligible => SourceKey is not null;
    public string Title => Decision.Subroom == SceneFishingDisposition.New ? Decision.SubroomName :
        Subrooms.FirstOrDefault(s => s.Id == Decision.SubroomId)?.FriendlyName ?? "Fishing pool";
    public SceneFishingCheck? Target => Checks.FirstOrDefault(c => c.Id == Decision.CheckId);
    public SceneFishingNewSubroom? NewSubroom => Decision.Subroom == SceneFishingDisposition.New && Frame is { } frame
        ? new(Decision.SubroomName, Decision.Reference, frame) : null;
    public bool Compatible(SceneFishingCheck check) => Decision.Subroom == SceneFishingDisposition.Existing &&
        SceneFishingReview.CurrentTarget([check], Subrooms)?.Id == Decision.SubroomId &&
        Decision.SubroomId is not null;
    public bool Resolved => Eligible &&
        (Decision.Subroom == SceneFishingDisposition.New && Frame is not null ||
            Decision.Subroom == SceneFishingDisposition.Existing && Subrooms.Any(s =>
                s.Id == Decision.SubroomId && SceneFishingReview.IsUniqueReference(s, Subrooms))) &&
        (Decision.Group == SceneFishingDisposition.New ||
            Decision.Group == SceneFishingDisposition.Existing && Target is { } target && Compatible(target));
    public string? SavedFishingGroup => FishingGroupText.Normalize(Target?.FishingGroup);
    public bool FishingGroupChanged => Target is not null && SavedFishingGroup != FishingGroupText.Normalize(Decision.FishingGroup);
    public bool HasMutation => Resolved && (Decision.Group == SceneFishingDisposition.New || Target?.SourceKey != SourceKey || FishingGroupChanged);
    public string Disposition => !Eligible ? "Source needs review" :
        Resolved ? (Target is null ? "Create check" : Target.SourceKey == SourceKey ? "Already present" : "Match existing") :
        Target is not null && !Compatible(Target) ? "Select the check’s current resolved subroom" :
        Frame is null && Decision.Subroom != SceneFishingDisposition.Existing ? "No usable frame — choose an existing subroom" : "Unresolved";
}

public static class SceneFishingReview
{
    public static IReadOnlyList<SceneFishingDraft> Prepare(SceneDumpReview review, SceneImportPreview preview,
        Guid? roomId, SceneBoundsObservation bounds, IEnumerable<string> pendingCheckNames)
    {
        if (preview.Fishing is not { } observed || review.FishingPools.Count == 0) return [];
        var roomChosen = roomId is not null || preview.MatchingRooms.Count == 0 && !string.IsNullOrWhiteSpace(review.SceneName);
        var subrooms = observed.Subrooms.Where(s => s.RoomId == roomId).ToArray();
        var checks = observed.Checks.Where(c => c.RoomId == roomId).ToArray();
        var cohorts = checks.ToLookup(c => SceneFishingSource.PoolIdentity(c.SourceKey));
        var repeatedPools = review.FishingPools.GroupBy(p => (p.Kind, p.SurfacePath))
            .Where(g => g.Skip(1).Any()).Select(g => g.Key).ToHashSet();
        var activeChecks = preview.Checks.Where(c => c.RoomId == roomId).ToArray();
        var claims = activeChecks.Where(c => SceneFishingSource.IsReserved(c.InGameId))
            .ToLookup(c => SceneFishingSource.PoolIdentity(c.InGameId));
        var names = subrooms.Select(s => s.FriendlyName.Trim()).ToHashSet(SceneFishingSource.NameComparer);
        var references = subrooms.Select(s => s.ReferenceId.Trim()).ToHashSet(SceneFishingSource.NameComparer);
        var checkNames = activeChecks.Select(c => c.FriendlyName).Concat(pendingCheckNames)
            .Select(SceneFishingSource.CheckNameKey).ToHashSet(SceneFishingSource.NameComparer);
        var number = 0;
        var result = new List<SceneFishingDraft>(review.FishingPools.Count);
        foreach (var pool in review.FishingPools)
        {
            var identity = (pool.Kind, pool.SurfacePath);
            var cohort = cohorts[identity].ToArray();
            var claimants = claims[identity].ToArray();
            var source = roomChosen && !repeatedPools.Contains(identity) && pool.Restrictions.Count == 0 && pool.Group is { } label
                ? SceneFishingSource.Key(pool.Kind, pool.SurfacePath, label) : null;
            if (!SceneFishingSource.IsReserved(source)) source = null;
            var frame = source is not null && pool.PlacementRestriction is null ? Frame(pool, bounds) : null;
            var exactClaims = claimants.Where(c => c.InGameId == source).ToArray();
            var target = claimants.Length == cohort.Length &&
                cohort.Select(c => c.SourceKey).Distinct(SceneFishingSource.IdentityComparer).Count() == cohort.Length
                ? CurrentTarget(cohort, subrooms) : null;
            var exact = target is not null && exactClaims is [var claim] ? checks.Single(c => c.Id == claim.Id) : null;
            var claimIssue = source is null ? null :
                exactClaims.Length > 1 ? "Competing active checks claim this group’s source key." :
                claimants.Length != cohort.Length ? "An active source claim is not a Fishing target." :
                claimants.Length != 0 && target is null ? "Active source claims do not identify one unambiguous subroom." : null;
            IReadOnlyList<SceneImportSelectableRecord> implicated = claimIssue is null ? [] :
                exactClaims.Length > 1 ? exactClaims : claimants;
            var subroomMode = source is null ? SceneFishingDisposition.Unresolved :
                target is not null ? SceneFishingDisposition.Existing :
                claimants.Length == 0 && frame is not null ? SceneFishingDisposition.New : SceneFishingDisposition.Unresolved;
            var groupMode = source is null ? SceneFishingDisposition.Unresolved :
                exact is not null ? SceneFishingDisposition.Existing :
                exactClaims.Length == 0 && (claimants.Length == 0 || target is not null)
                    ? SceneFishingDisposition.New : SceneFishingDisposition.Unresolved;
            string friendly = "", reference = "", checkName = "";
            if (source is not null)
            {
                do
                {
                    var suffix = (++number).ToString(System.Globalization.CultureInfo.InvariantCulture);
                    friendly = "Fishing Spot " + suffix;
                    reference = "fishing spot " + suffix;
                    checkName = $"{friendly} — {pool.Group}";
                } while (names.Contains(friendly) || references.Contains(reference) ||
                    checkNames.Contains(SceneFishingSource.CheckNameKey(checkName)));
                names.Add(friendly);
                references.Add(reference);
                checkNames.Add(SceneFishingSource.CheckNameKey(checkName));
                if (target is not null) checkName = SuggestName(target.FriendlyName, pool.Group!, checkNames);
            }
            result.Add(new(pool, source, frame, new(subroomMode, target?.Id, friendly, reference,
                groupMode, exact?.Id, checkName, source is null ? "" : SceneFishingSource.RequirementsFor(pool.Kind))
                { FishingGroup = groupMode == SceneFishingDisposition.Unresolved ? null : InitialFishingGroup(pool, exact) },
                subrooms, checks, claimIssue, implicated));
        }
        return result;
    }

    public static string? InitialFishingGroup(SceneFishingPool pool, SceneFishingCheck? target) =>
        FishingGroupText.Normalize(target?.FishingGroup) ?? pool.Group;

    public static string SuggestName(string spot, string group, HashSet<string> reserved)
    {
        var basis = $"{spot} — {group}";
        var name = basis;
        for (int i = 2; !reserved.Add(SceneFishingSource.CheckNameKey(name)); i++)
            name = $"{basis} {i.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
        return name;
    }

    public static bool IsUniqueReference(SceneFishingSubroom target, IReadOnlyList<SceneFishingSubroom> subrooms) =>
        !string.IsNullOrWhiteSpace(target.ReferenceId) &&
        subrooms.Count(s => SceneFishingSource.ReferenceMatches(target.ReferenceId, s.ReferenceId)) == 1;

    public static SceneFishingSubroom? CurrentTarget(IReadOnlyList<SceneFishingCheck> cohort, IReadOnlyList<SceneFishingSubroom> subrooms)
    {
        if (cohort.Count == 0 || cohort[0].ResolvedSubroomId is not { } targetId) return null;
        var target = subrooms.SingleOrDefault(s => s.Id == targetId);
        if (target is null || !IsUniqueReference(target, subrooms)) return null;
        return cohort.All(c => c.RoomId == target.RoomId && c.ResolvedSubroomId == target.Id &&
            SceneFishingSource.ReferenceMatches(c.SubroomReferenceText, target.ReferenceId)) ? target : null;
    }

    public static SceneBoundsObservation EffectiveBounds(SceneWorkbenchBounds bounds, double? proposedX, double? proposedY) =>
        bounds.Fits(proposedX, proposedY) ? bounds.Original with { MaxX = proposedX, MaxY = proposedY } : bounds.Original;

    public static bool Fits(SceneFishingFrame frame, SceneBoundsObservation bounds) =>
        frame.IsUsable &&
        (!SceneBounds.TryGetSize(bounds.MinX, bounds.MinY, bounds.MaxX, bounds.MaxY, out _, out _) ||
            frame.X >= bounds.MinX && frame.Width <= bounds.MaxX!.Value - frame.X &&
            frame.Y < bounds.MaxY!.Value && frame.Y + frame.Height > bounds.MinY);

    private static SceneFishingFrame? Frame(SceneFishingPool pool, SceneBoundsObservation bounds)
    {
        if (pool.MinX is not { } min || pool.MaxX is not { } max || pool.SurfaceY is not { } y) return null;
        if (SceneBounds.TryGetSize(bounds.MinX, bounds.MinY, bounds.MaxX, bounds.MaxY, out _, out _))
        {
            min = Math.Max(min, bounds.MinX);
            max = Math.Min(max, bounds.MaxX!.Value);
        }
        const double height = SceneFishingFrame.MinimumHeight;
        var frame = new SceneFishingFrame(min, y - height / 2, max - min, height);
        return Fits(frame, bounds) ? frame : null;
    }
}
