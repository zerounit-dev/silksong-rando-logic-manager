using System.Collections.Immutable;
using Silksong_Rando_Logic_Manager.Services;
using SilksongRandoLogicManager.Contracts;
using SilksongRandoLogicManager.Contracts.Diagnostics;

namespace SilksongRandoLogicManager.Client;

// A component acknowledges the publication it actually installed, not the last
// state observed by the worker (or even just the accepted entry's StateId).
public sealed record AcceptedMapRead<T>(T View, object Witness);
internal sealed class RetainedMapFailure(string message, ReadAttemptFault fault) : Exception(message, fault.Cause)
{
    internal ReadAttemptFault Fault { get; } = fault;
}

// Only acquisition producers use this. A producer can fail before it returns a
// checkpoint; its starting observation then delimits that failure, not the map
// currently displayed. A read that does return a checkpoint supersedes that basis.
internal sealed class LocalReadAttempt
{
    private (string? StateId, long Revision) basis;
    private (string? StateId, long Revision)? sample;
    internal bool HasNewInput(LogicBrowserCache browser)
    {
        var from = sample ?? basis;
        return browser.ObservationRevision > from.Revision && browser.Current?.StateId != from.StateId;
    }
    internal void Begin(LogicBrowserCache browser)
    {
        basis = (browser.Current?.StateId, browser.ObservationRevision);
        sample = null;
    }
    internal void Sample(LocalCacheState? state, long revision) => sample = (state?.StateId, revision);
}

public sealed partial class ConfirmedCatalogue
{
    private sealed record MapInput(MapDataOwner.Entry Entry, string StateId, MapGeometryVersion? Version,
        ImmutableDictionary<Guid, RoomStatus> Statuses);
    private enum MapStage { Readiness, FailedPublication, Common, Map }
    private sealed record MapTerminal(MapStage Stage, LocalReadAttempt Attempt, object? CommonBefore);
    private sealed record MapOutcome(MapInput? Accepted, Exception? Error = null);
    private sealed class MapPreparation
    {
        internal readonly TaskCompletionSource<MapOutcome> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly List<RequiredMapRead> Required = [];
    }
    private int mapActions;
    private MapInput? acceptedMap;
    private MapPreparation? mapReplacement;
    private MapTerminal? mapFailure;
    private string? mapInputStateId => acceptedMap?.StateId;
    internal object? ConfirmedMapWitness => acceptedMap;
    internal bool RetainedMapReplacementFailed => mapFailure is not null;
    private sealed record MapReadCandidate(MapDataOwner.Entry Entry, string StateId, MapGeometryVersion? Version, object CommonProof);

    private bool CanAdvanceAfter(MapTerminal failed) => failed.Stage switch
    {
        MapStage.FailedPublication => browser.CanAdoptLocal,
        MapStage.Common => failed.Attempt.HasNewInput(browser) ||
            HasMapCommonProof && !ReferenceEquals(commonSuccess, failed.CommonBefore),
        _ => failed.Attempt.HasNewInput(browser)
    };

    internal void OfferRetainedMap()
    {
        if (disposed || RuntimeRetired || acceptedMap is null || mapReplacement is not null || mapActions != 0) return;
        if (mapFailure is { } failed ? !CanAdvanceAfter(failed) : browser.Current?.StateId == mapInputStateId) return;
        _ = JoinMapReplacement(PreparationContext.Ordinary);
    }

    private Task<MapOutcome> JoinMapReplacement(PreparationContext context, RequiredMapRead? required = null)
    {
        if (disposed || RuntimeRetired) return Task.FromResult(new MapOutcome(null));
        if (mapReplacement is { } running)
        {
            if (required is not null) running.Required.Add(required);
            return running.Completion.Task;
        }
        var preparation = mapReplacement = new MapPreparation();
        if (required is not null) preparation.Required.Add(required);
        _ = ReplaceMapInputAsync(preparation, context);
        return preparation.Completion.Task;
    }

    internal Task<AcceptedMapRead<LandingAreaMapView>?> LoadLandingAsync(Func<bool> owns, CancellationToken token,
        PreparationContext context, RequiredMapRead required) =>
        WaitForMapAsync(ProjectLanding, owns, token, context, required: required);
    public Task<AcceptedMapRead<LandingAreaMapView>?> RefreshLandingMapAsync(Func<bool> owns, CancellationToken token) =>
        WaitForMapAsync(ProjectLanding, owns, token, PreparationContext.Ordinary, refresh: true);
    internal Task<AcceptedMapRead<LandingLinks>?> LoadLinksAsync(Guid? room, Guid? piece, Func<bool> owns,
        CancellationToken token, RequiredMapRead required) =>
        WaitForMapAsync(() => ProjectLinks(room, piece), owns, token, PreparationContext.Ordinary, required: required);
    internal Task<AcceptedMapRead<RoomMapContextView>?> LoadRoomMapAsync(Guid room, Func<bool> owns, CancellationToken token,
        PreparationContext context, RequiredMapRead required) =>
        WaitForMapAsync(() => ProjectRoomMap(room), owns, token, context, required: required);
    public Task<AcceptedMapRead<RoomMapContextView>?> RefreshRoomMapAsync(Guid room, Func<bool> owns, CancellationToken token) =>
        WaitForMapAsync(() => ProjectRoomMap(room), owns, token, PreparationContext.Ordinary, refresh: true);

    private const string RetainedFailureMessage = "The map could not be refreshed. The current map, if available, has been retained.";

    internal AcceptedMapRead<LandingAreaMapView>? ProjectLanding() =>
        acceptedMap is { } map ? new(MapDataOwner.Landing(map.Entry, displayedMap, MapOverlayPreparing), ConfirmedSurfaceWitness!) : null;
    internal AcceptedMapRead<RoomMapContextView>? ProjectRoomMap(Guid room) =>
        acceptedMap is { } map ? new(MapDataOwner.Room(map.Entry, room, displayedMap, MapOverlayPreparing), ConfirmedSurfaceWitness!) : null;
    internal AcceptedMapRead<LandingLinks>? ProjectLinks(Guid? room, Guid? piece) =>
        acceptedMap is { } map ? new(LocalMapLinks.Prepare(map.Entry.Input, map.Entry.Canonical, room, piece), map) : null;

    private async Task<AcceptedMapRead<T>?> WaitForMapAsync<T>(Func<AcceptedMapRead<T>?> project,
        Func<bool> owns, CancellationToken token, PreparationContext context, bool refresh = false, RequiredMapRead? required = null) where T : class
    {
        bool Current() => !disposed && !RuntimeRetired && owns() && !token.IsCancellationRequested;
        if (!Current()) return null;
        try
        {
            var outcome = refresh
                ? await RunMapActionAsync(Current, token)
                : await JoinMapReplacement(context, required).WaitAsync(token);
            if (!Current()) return null;
            if (outcome.Error is { } error) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
            return outcome.Accepted is null ? null : project();
        }
        catch when (!Current()) { return null; }
    }

    private async Task<MapOutcome> RunMapActionAsync(Func<bool> current, CancellationToken token)
    {
        using var actionLifetime = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, token);
        void Retired() { if (RuntimeRetired) actionLifetime.Cancel(); }
        runtime.Changed += Retired;
        mapActions++;
        try
        {
            // Keep the deliberate sequence in the initiating view's lifetime. A
            // cache callback may install common facts, but cannot acquire again.
            await browser.SynchronizeAsync(actionLifetime.Token);
            if (!current()) return new(null);
            await browser.RefreshImagesAsync(actionLifetime.Token);
            if (!current()) return new(null);
            // An unrelated operation may run during the prelude. Drain it,
            // but neither its success nor its failure settles this demand.
            while (mapReplacement is { } older)
            {
                await older.Completion.Task.WaitAsync(actionLifetime.Token);
                if (!current()) return new(null);
            }
            // Reserve before probing, with no intervening await. This action
            // consumes the outcome of this one local attempt only.
            return await JoinMapReplacement(PreparationContext.Ordinary).WaitAsync(actionLifetime.Token);
        }
        finally
        {
            runtime.Changed -= Retired;
            mapActions--;
            // Includes prelude failure and view departure. A publication earlier
            // in the action remains valid even if its image request did not finish.
            OfferRetainedMap();
        }
    }

    private bool HasMapCommonProof => CanAdoptLocal && !mutation && !installingLocal && localInstallProof is not null
        && browser.Current?.StateId == appliedLocalStateId;

    private async Task ReplaceMapInputAsync(MapPreparation preparation, PreparationContext context)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        void Retired() { if (RuntimeRetired) linked.Cancel(); }
        runtime.Changed += Retired;
        bool Current() => !disposed && !RuntimeRetired && !linked.IsCancellationRequested;
        var attempt = new LocalReadAttempt();
        attempt.Begin(browser);
        var stage = MapStage.Readiness;
        object? commonBefore = null;
        var previous = acceptedMap;
        var priorFailure = mapFailure;
        MapOutcome outcome = new(null);
        try
        {
            while (Current())
            {
                stage = MapStage.Readiness;
                attempt.Begin(browser);
                await browser.WaitForLocalReadinessAsync(linked.Token);
                if (mutationSettlement is { } changing) await changing.Task.WaitAsync(linked.Token);
                if (!Current()) return;
                if (mutation || !CanAdoptLocal) continue;
                if (!HasMapCommonProof)
                {
                    stage = MapStage.Common;
                    commonBefore = commonSuccess;
                    var common = await JoinCommonPreparation(null, context, preparation).WaitAsync(linked.Token);
                    if (!Current()) return;
                    if (common.Fault is { } fault)
                    {
                        var terminal = new MapTerminal(stage, common.Input ?? attempt, commonBefore);
                        outcome = new(null, fault);
                        mapFailure = terminal;
                        return;
                    }
                    if (!HasMapCommonProof) continue;
                }
                stage = MapStage.Map;
                var startedEpoch = epoch;
                MapInput? result;
                try
                {
                    result = await AdmitMapReadAsync(async (current, admitted) =>
                    {
                        var candidate = await MapInputAsync(current, admitted, context, attempt);
                        if (candidate is null || !current()) return null;
                        RequireMapCheckpoint(candidate.StateId, candidate.CommonProof);
                        if (acceptedMap is { } retained && ReferenceEquals(candidate.Entry, retained.Entry)
                            && candidate.StateId == retained.StateId && candidate.Version == retained.Version
                            && ReferenceEquals(Statuses, retained.Statuses)) return retained;
                        mapData.Accept(candidate.Entry);
                        return acceptedMap = new(candidate.Entry, candidate.StateId, candidate.Version, Statuses);
                    }, Current, linked.Token, observe: true, mapRead: true);
                }
                catch (LocalReadInvalidatedException) when (Current()) { continue; }
                if (!Current()) return;
                if (result is null && (epoch != startedEpoch || !HasMapCommonProof)) continue;
                if (result is null) throw new InvalidOperationException("The local map could not be prepared.");
                outcome = new(result);
                mapFailure = null;
                return;
            }
        }
        catch (Exception error) when (Current())
        {
            mapFailure = new MapTerminal(error is LocalPublicationReadinessFailure ? MapStage.FailedPublication : stage, attempt, commonBefore);
            outcome = new(null, error is LocalPublicationReadinessFailure ? error : new ReadAttemptFault(error, preparation.Required));
        }
        catch when (!Current()) { }
        finally
        {
            runtime.Changed -= Retired;
            mapReplacement = null;
            (outcome.Error as ReadAttemptFault)?.AssociateRequiredReaders();
            preparation.Completion.TrySetResult(outcome);
            if (Current())
            {
                if (acceptedMap is not null && outcome.Error is ReadAttemptFault fault)
                    BackgroundFailed?.Invoke(new RetainedMapFailure(RetainedFailureMessage, fault));
                // No admission held and subscribers only project accepted map
                // input. The notification's independent common owner settles it.
                try
                {
                    if (!ReferenceEquals(previous, acceptedMap)) ReconcileMapOverlay();
                    if (!ReferenceEquals(previous, acceptedMap) || !ReferenceEquals(priorFailure, mapFailure) && acceptedMap is not null)
                        Changed?.Invoke();
                }
                catch (Exception notificationError) { if (!disposed && !RuntimeRetired) BackgroundFailed?.Invoke(notificationError); }
                OfferRetainedMap();
            }
        }
    }
    private IReadOnlyDictionary<Guid, ConfirmedRoomFacts>? followSource;
    private ImmutableDictionary<string, Guid?> followTargets = ImmutableDictionary.Create<string, Guid?>(StringComparer.OrdinalIgnoreCase);
    public Task<RoomFollowTarget?> FindFollowRoomAsync(string gameId, Func<bool> owns, CancellationToken token) =>
        AdmitMapReadAsync((current, cancellation) => ReadFollowRoomAsync(gameId, current, cancellation), owns, token);

    private async Task<RoomFollowTarget?> ReadFollowRoomAsync(string gameId, Func<bool> current, CancellationToken token)
    {
        var key = ArchipelagoRoomNames.Normalize(gameId);
        if (key is null) return current() ? new RoomFollowTarget(null) : null;
        var source = Rooms;
        if (!ReferenceEquals(source, followSource))
        {
            var changed = followSource is null || followSource.Count != source.Count;
            var inspected = 0;
            if (!changed)
                foreach (var (id, room) in source)
                {
                    token.ThrowIfCancellationRequested();
                    if (!followSource!.TryGetValue(id, out var old) || old.Header.Observation.IsArchived != room.Header.Observation.IsArchived ||
                        !ArchipelagoRoomNames.Same(old.Header.Values.InGameId, room.Header.Values.InGameId)) { changed = true; break; }
                    if (++inspected % 128 == 0) await browser.YieldAsync(token);
                    if (!current()) return null;
                }
            if (!current()) return null;
            if (!changed)
            {
                followSource = source;
                return new RoomFollowTarget(followTargets.GetValueOrDefault(key));
            }
            var targets = ImmutableDictionary.CreateBuilder<string, Guid?>(StringComparer.OrdinalIgnoreCase);
            var count = 0;
            foreach (var (id, room) in source)
            {
                token.ThrowIfCancellationRequested();
                if (!room.Header.Observation.IsArchived && ArchipelagoRoomNames.Normalize(room.Header.Values.InGameId) is { } name)
                {
                    // Exact existing .NET trim/OrdinalIgnoreCase and unique-active
                    // semantics. Ambiguity is not first/last winner navigation.
                    targets[name] = targets.ContainsKey(name) ? null : id;
                }
                if (++count % 128 == 0) await browser.YieldAsync(token);
                if (!current()) return null;
            }
            if (!current()) return null;
            followTargets = targets.ToImmutable(); followSource = source;
        }
        return current() ? new RoomFollowTarget(followTargets.GetValueOrDefault(key)) : null;
    }

    private async Task<T?> AdmitMapReadAsync<T>(Func<Func<bool>, CancellationToken, Task<T?>> read,
        Func<bool> owns, CancellationToken token, bool observe = false, bool mapRead = false) where T : class
    {
        var ownerEpoch = epoch; long ownerGeneration = 0;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token);
        using var wait = observe ? OperationTiming.Start("local-map-admission-wait") : null;
        await admission.WaitAsync(linked.Token);
        wait?.End();
        bool Current() => Owns(ownerEpoch, ownerGeneration) && !mutation && owns() && !linked.IsCancellationRequested;
        try
        {
            if (disposed || ownerEpoch != epoch || mutation || !owns()) return null;
            ownerGeneration = ++generation;
            return await read(Current, linked.Token);
        }
        catch when (disposed || RuntimeRetired || !owns() || !mapRead && !Owns(ownerEpoch, ownerGeneration)) { return null; }
        finally { admission.Release(); }
    }

    private void RequireMapCheckpoint(string stateId, object? proof)
    {
        if (proof is null || !ReferenceEquals(localInstallProof, proof) || !HasMapCommonProof || stateId != appliedLocalStateId)
            throw new LocalReadInvalidatedException();
    }

    private async Task<MapReadCandidate?> MapInputAsync(Func<bool> owns, CancellationToken token, PreparationContext context, LocalReadAttempt attempt)
    {
        using var preparation = OperationTiming.Start("local-map-input-preparation");
        var work = new LocalLoadWork();
        if (!owns() || token.IsCancellationRequested || mapData.IsDisposed) return null;
        if (!browser.CanAdoptLocal) throw new LocalReadInvalidatedException();
        var proof = localInstallProof;
        attempt.Begin(browser);
        using var stateCheck = OperationTiming.Start("local-map-state-check");
        var state = await browser.ReadStateAsync(token, attempt);
        stateCheck.End(TimingOutcome.Returned);
        if (!owns() || token.IsCancellationRequested || mapData.IsDisposed) return null;
        if (state is null)
        {
            if (browser.Current is not null) throw new LocalReadInvalidatedException();
            throw new InvalidOperationException("The local map source is unavailable.");
        }
        RequireMapCheckpoint(state.StateId, proof);
        var previous = mapData.Capture();
        if (state.StateId == mapInputStateId && previous is not null)
        {
            var retained = mapData.Synchronize(Rooms, Statuses, preparation.Id);
            work.Report(preparation, reused: true); preparation.End(TimingOutcome.Returned);
            return new(retained, state.StateId, LogicBrowserCache.MapVersion(state.Checkpoint), proof!);
        }
        using var query = OperationTiming.Start("local-map-query-return-including-managed-decode");
        var read = await browser.ReadMapsAsync(expected: state, token: token, attempt: attempt);
        query.End(TimingOutcome.Returned);
        if (!owns() || token.IsCancellationRequested || mapData.IsDisposed) return null;
        RequireMapCheckpoint(state.StateId, proof);
        async Task YieldObserved()
        {
            token.ThrowIfCancellationRequested();
            if (!owns() || mapData.IsDisposed) throw new LocalReadInvalidatedException();
            RequireMapCheckpoint(state.StateId, proof);
            if (context == PreparationContext.Ordinary)
            {
                using (work.MeasureYield()) await browser.YieldAsync(token);
            }
            token.ThrowIfCancellationRequested();
            if (!owns() || mapData.IsDisposed) throw new LocalReadInvalidatedException();
            RequireMapCheckpoint(state.StateId, proof);
        }
        using var materialize = OperationTiming.Start("local-map-row-materialization");
        var input = await LocalLogicMaterializer.MapsAsync(read.Rows, previous?.Input, YieldObserved, token, work);
        work.Report(materialize, ReferenceEquals(input, previous?.Input)); materialize.End();
        if (!owns() || token.IsCancellationRequested || mapData.IsDisposed) return null;
        RequireMapCheckpoint(state.StateId, proof);
        var entry = previous is not null && ReferenceEquals(input, previous.Input) ? mapData.Synchronize(Rooms, Statuses, preparation.Id)
            : mapData.Prepare(input, Rooms, Statuses, preparation.Id);
        preparation.End(TimingOutcome.Returned);
        return new(entry, state.StateId, read.Version, proof!);
    }

    // Local renderer dependency reconciliation only; never acquires data/admission.
    internal AreaMapSurfaceView CurrentMapSurface(AreaMapSurfaceView previous)
    {
        if (disposed || RuntimeRetired || !Initialized || incorporatingCatalogue || previous.Overlay is not { } overlay) return previous;
        // Decoration uses only the already displayed active owner identities.
        // Missing/archived owners retain their last compatible decoration
        // until a coherent map acceptance changes the geometry and paths.
        ImmutableDictionary<Guid, AreaMapOwnerDecoration>.Builder? linked = null;
        foreach (var (id, decoration) in overlay.Decoration.Linked)
        {
            if (!Rooms.TryGetValue(id, out var room) || room.Header.Observation.IsArchived ||
                !Statuses.TryGetValue(id, out var status)) continue;
            var label = room.Header.Values.FriendlyName;
            var color = MapDataOwner.Status(status);
            if (decoration.Label == label && decoration.Status == color) continue;
            linked ??= overlay.Decoration.Linked.ToImmutableDictionary().ToBuilder();
            linked[id] = decoration with { Label = label, Status = color };
        }
        return linked is null ? previous : previous with
        {
            Overlay = overlay with { Decoration = overlay.Decoration with { Linked = linked.ToImmutable() } }
        };
    }

    public sealed partial class MutationAdmission
    {
        private bool Current(Func<bool> owns) => !store.disposed && !store.RuntimeRetired && store.epoch == owner && store.mutation && owns();
    }
}
