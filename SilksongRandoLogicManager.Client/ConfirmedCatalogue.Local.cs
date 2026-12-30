using System.Collections.Immutable;
using Silksong_Rando_Logic_Manager.Services;
using SilksongRandoLogicManager.Contracts;
using SilksongRandoLogicManager.Contracts.Diagnostics;

namespace SilksongRandoLogicManager.Client;

// A receipt travels only with a failed read's outcome. It never decides whether
// another read can start. Hosts claim it only once they can present the cause.
internal sealed class ReadAttemptFault(Exception cause, IReadOnlyList<RequiredMapRead>? mapReaders = null,
    IReadOnlyList<RequiredMapRead>? visitReaders = null)
    : Exception(cause.Message, cause), IDiagnosticFailure
{
    private int presented;
    private Action? retainedReport;
    internal Exception Cause => InnerException!;
    private bool HasRequiredReader => mapReaders?.Any(reader => reader.IsCurrent) == true
        || visitReaders?.Any(reader => reader.IsCurrent) == true;
    internal void AssociateRequiredReaders()
    {
        if (mapReaders is not null) foreach (var reader in mapReaders) reader.Attach(this);
        if (visitReaders is not null) foreach (var reader in visitReaders) reader.Attach(this);
    }
    internal bool MayHandle(RequiredMapRead? reader)
    {
        if (reader is { IsCurrent: true } && (mapReaders?.Contains(reader) == true || visitReaders?.Contains(reader) == true))
        {
            retainedReport = null;
            return true;
        }
        return !HasRequiredReader;
    }
    internal bool DeferBackground(Action report)
    {
        if (!HasRequiredReader) return false;
        AssociateRequiredReaders(); // Include a visit that joined the outer flight before it propagated this fault.
        if (presented == 0) retainedReport ??= report;
        return true;
    }
    internal void RequiredReaderReleased()
    {
        if (presented != 0) { retainedReport = null; return; }
        if (HasRequiredReader || retainedReport is not { } report) return;
        retainedReport = null;
        report();
    }
    internal bool TryPresent()
    {
        if (Interlocked.Exchange(ref presented, 1) != 0) return false;
        retainedReport = null;
        return true;
    }
    public DiagnosticSnapshot Diagnostic => ErrorDiagnostics.Capture(Cause);
}

// Lives through the existing required host's catch, not just through SQL or
// through the catalogue's transient admission lease.
internal sealed class RequiredMapRead(Func<bool> owns) : IDisposable
{
    private Func<bool>? current = owns;
    private ReadAttemptFault? fault;
    internal bool IsCurrent => current?.Invoke() == true;
    internal void Attach(ReadAttemptFault error) { if (current is not null) fault = error; }
    public void Dispose()
    {
        current = null;
        var error = fault;
        fault = null;
        error?.RequiredReaderReleased();
    }
}

public sealed partial class ConfirmedCatalogue
{
    private string? appliedLocalStateId;
    private ImmutableDictionary<Guid, bool>? appliedImageEvidence;
    private RequirementCatalogueManagerView? localDefinitions;
    private bool cacheEventsAttached;
    private bool localSettlementPending;
    private bool installingLocal;
    private sealed record CommonLocalResult(bool Adopted, ReadAttemptFault? Fault = null, LocalReadAttempt? Input = null);
    private sealed class CommonPreparation
    {
        internal readonly TaskCompletionSource<CommonLocalResult> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal MapPreparation? Map;
        internal List<RequiredMapRead>? VisitReaders;
    }
    private CommonPreparation? commonPreparation;
    private object? commonSuccess;
    public event Action<Exception>? BackgroundFailed;
    public event Action? LocalSettled;
    public bool CanAdoptLocal => !disposed && !runtime.Retired && browser.CanAdoptLocal;

    // Warm preparation is wholly local and returns before the combined live check.
    // The shell starts that background check only after its usable local reveal.
    public async Task<bool> InitializeAsync(Func<InitialCatalogueProgress, Task> progress, bool installedCurrentRuntime = false)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        using var discovery = OperationTiming.Start("local-initial-state-discovery");
        var state = await browser.ReadStateAsync(lifetime.Token);
        discovery.End();
        var warm = state is not null;
        using var cold = OperationTiming.Start("local-initial-cold-install");
        if (!warm)
        {
            await progress(new(InitialLoadingPhase.Neutral));
            await browser.StartupAsync(requiredForSplash: true, token: lifetime.Token, initialProgress: progress);
            await progress(new(InitialLoadingPhase.Neutral));
        }
        cold.End(warm ? TimingOutcome.Skipped : TimingOutcome.Returned);
        // Interactive/cache notifications are not attached yet. Preserve the
        // sole required startup read, its progress and its original failure.
        using (var startupRead = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token))
        {
            void Retired() { if (RuntimeRetired) startupRead.Cancel(); }
            runtime.Changed += Retired;
            try { await ReadLocalCoreAsync(progress, PreparationContext.Startup, required: true, startupRead.Token); }
            finally { runtime.Changed -= Retired; }
        }
        if (!disposed && !runtime.Retired && !cacheEventsAttached)
        {
            browser.LocalChanged += LocalCheckpointChanged;
            browser.ImagesChanged += LocalImagesChanged;
            cacheEventsAttached = true;
        }
        return warm && !installedCurrentRuntime;
    }
    private Task LocalCheckpointChanged(LocalCacheState? state)
    {
        if (!disposed && !runtime.Retired && Initialized)
        {
            localSettlementPending = true;
            _ = PrepareBackgroundLocalAsync();
            // A generic flight may still be in its own sync/image stage and
            // fail before reading common data. That cannot retract an already
            // observed checkpoint or own the retained map's local advance.
            OfferRetainedMap();
        }
        // Never make an admitted cache synchronization wait for catalogue admission
        // or its own Refresh flight. RAM preparation has independent ownership.
        return Task.CompletedTask;
    }
    private void LocalImagesChanged()
    {
        if (!disposed && !runtime.Retired && Initialized) _ = PrepareBackgroundLocalAsync();
    }
    private async Task PrepareBackgroundLocalAsync()
    {
        try
        {
            _ = await RefreshAsync(PreparationContext.Ordinary);
        }
        catch (OperationCanceledException) when (disposed) { }
        catch (Exception error) { if (!disposed && !runtime.Retired) BackgroundFailed?.Invoke(error); }
    }
    private bool HasCurrentLocal => CanAdoptLocal && !mutation && !installingLocal && localInstallProof is not null
        && browser.Current?.StateId == appliedLocalStateId && ReferenceEquals(appliedImageEvidence, browser.Images);

    private async Task<bool> ReadLocalAsync(List<RequiredMapRead> readers, Func<InitialCatalogueProgress, Task>? progress = null,
        PreparationContext context = PreparationContext.Ordinary)
    {
        var result = await JoinCommonPreparation(progress, context, visitReaders: readers);
        result.Fault?.AssociateRequiredReaders();
        if (result.Fault is { } fault) throw fault;
        return result.Adopted;
    }

    private Task<CommonLocalResult> JoinCommonPreparation(Func<InitialCatalogueProgress, Task>? progress,
        PreparationContext context, MapPreparation? map = null, List<RequiredMapRead>? visitReaders = null)
    {
        if (disposed || RuntimeRetired) return Task.FromResult(new CommonLocalResult(false));
        if (commonPreparation is { } running)
        {
            running.Map ??= map;
            running.VisitReaders ??= visitReaders;
            return running.Completion.Task;
        }
        var preparation = commonPreparation = new CommonPreparation { Map = map, VisitReaders = visitReaders };
        _ = RunCommonLocalAsync(preparation, progress, context);
        return preparation.Completion.Task;
    }

    private async Task RunCommonLocalAsync(CommonPreparation preparation,
        Func<InitialCatalogueProgress, Task>? progress, PreparationContext context)
    {
        using var producer = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        void Retired() { if (RuntimeRetired) producer.Cancel(); }
        runtime.Changed += Retired;
        var attempt = new LocalReadAttempt();
        attempt.Begin(browser);
        CommonLocalResult result = new(false);
        try
        {
            if (await ReadLocalCoreAsync(progress, context, required: false, producer.Token, attempt))
            {
                commonSuccess = new object();
                result = new(true);
            }
        }
        catch (Exception error) when (!disposed && !RuntimeRetired)
        {
            var fault = new ReadAttemptFault(error, preparation.Map?.Required, preparation.VisitReaders);
            fault.AssociateRequiredReaders();
            result = new(false, fault, attempt);
        }
        catch when (disposed || RuntimeRetired) { }
        finally
        {
            runtime.Changed -= Retired;
            commonPreparation = null;
            preparation.Completion.TrySetResult(result);
        }
        // All common consumers share this success point, including a local
        // Room document retry without a notification or changed map context.
        // The common result is settled; retained map work can join its own
        // slot, but cannot hold up common readiness.
        if (result.Adopted && HasCurrentLocal) OfferRetainedMap();
    }

    private async Task<bool> ReadLocalCoreAsync(Func<InitialCatalogueProgress, Task>? progress,
        PreparationContext context, bool required, CancellationToken cancellation, LocalReadAttempt? attempt = null)
    {
        while (!disposed && !RuntimeRetired && !cancellation.IsCancellationRequested)
        {
            if (mutationSettlement is not null || !browser.CanAdoptLocal)
            {
                // Never hold admission waiting for the operation that needs it.
                // Capture the actual completion; if it already ended there is
                // nothing to await. Recheck after wake for a replacement owner.
                try
                {
                    runtime.RequireActive();
                    if (mutationSettlement is { } changing) await changing.Task.WaitAsync(cancellation);
                    if (!await browser.WaitForLocalReadinessAsync(cancellation, required)) return false;
                }
                catch when (!required && (disposed || runtime.Retired)) { return false; }
                continue;
            }
            if (await TryReadLocalAsync(progress, context, attempt, cancellation)
                && HasCurrentLocal && !localSettlementPending) return true;
        }
        if (required) { runtime.RequireActive(); ObjectDisposedException.ThrowIf(disposed, this); }
        return false;
    }

    private async Task<bool> TryReadLocalAsync(Func<InitialCatalogueProgress, Task>? progress,
        PreparationContext context, LocalReadAttempt? attempt, CancellationToken cancellation)
    {
        using var load = OperationTiming.Start("local-catalogue-prepare-install");
        var work = new LocalLoadWork();
        var prepared = false;
        var ownerEpoch = epoch; long ownerGeneration = 0;
        bool Current() => Owns(ownerEpoch, ownerGeneration) && !mutation && !cancellation.IsCancellationRequested;
        async Task YieldCurrent()
        {
            cancellation.ThrowIfCancellationRequested();
            if (!Current()) throw new OperationCanceledException();
            if (context == PreparationContext.Ordinary)
            {
                using (work.MeasureYield()) await browser.YieldAsync(cancellation);
            }
            cancellation.ThrowIfCancellationRequested();
            if (!Current()) throw new OperationCanceledException();
        }
        using var wait = OperationTiming.Start("local-catalogue-admission-wait");
        await admission.WaitAsync(cancellation);
        wait.End();
        try
        {
            if (disposed || ownerEpoch != epoch || mutation || !browser.CanAdoptLocal) return false;
            ownerGeneration = ++generation;
            using var stateCheck = OperationTiming.Start("local-catalogue-state-check");
            attempt?.Begin(browser);
            var state = await browser.ReadStateAsync(cancellation, attempt);
            stateCheck.End(TimingOutcome.Returned);
            if (!Current()) return false;
            if (state?.StateId != browser.Current?.StateId) return false;
            if (state is null) throw new InvalidOperationException("The confirmed local database is unavailable. Use explicit Refresh to synchronize it.");
            var proof = localInstallProof;
            var localBase = Initialized && proof is not null && state.StateId == appliedLocalStateId
                && CanAdoptLocal && browser.Current?.StateId == state.StateId;
            if (localBase && ReferenceEquals(appliedImageEvidence, browser.Images))
            { prepared = true; work.Report(load, reused: true, items: Rooms.Count); load.End(TimingOutcome.Skipped); return true; }
            if (progress is not null) await progress(new(InitialLoadingPhase.GlobalLookups));
            if (!Current()) return false;
            var before = CaptureCandidate();
            if (localBase)
                return await FinishAsync(before, state.StateId, appliedImageEvidence!, localDefinitions);
            using var query = OperationTiming.Start("local-catalogue-query-return-including-managed-decode");
            LocalCatalogueReply read;
            try { read = await browser.ReadCatalogueAsync(before.Rooms, state, cancellation, attempt); }
            catch (LocalReadInvalidatedException) { return false; }
            query.End(TimingOutcome.Returned);
            if (!Current()) return false;
            var evidence = browser.Images;
            using var materialize = OperationTiming.Start("local-catalogue-record-materialization");
            var facts = await LocalCatalogueMaterializer.MergeAsync(read, new(before.Rooms, before.Statuses, before.Order, before.Groups),
                evidence, YieldCurrent, cancellation, work);
            work.Report(materialize, ReferenceEquals(facts.Rooms, before.Rooms), facts.Rooms.Count);
            materialize.End();
            if (!Current()) return false;
            using var definitionWork = OperationTiming.Start("local-catalogue-vocabulary-materialization");
            var definitions = await LocalLogicMaterializer.VocabularyAsync(read.Vocabulary!, r => r.Freeze(), localDefinitions,
                YieldCurrent, cancellation, work);
            work.Report(definitionWork, ReferenceEquals(definitions, localDefinitions));
            definitionWork.End();
            if (!Current()) return false;
            using var vocabularyWork = OperationTiming.Start("local-catalogue-vocabulary-preparation");
            var vocabulary = proof is not null && ReferenceEquals(definitions, localDefinitions) && before.Vocabulary is not null
                ? before.Vocabulary : PrepareLocalVocabulary(definitions, before.Vocabulary);
            work.Report(vocabularyWork, ReferenceEquals(vocabulary, before.Vocabulary));
            vocabularyWork.End();
            using var identityWork = OperationTiming.Start("local-catalogue-identity-preparation");
            var identities = await PrepareLookupIdentitiesAsync(before.Identities, before.Rooms, facts.Rooms, facts.ChangedRooms, YieldCurrent);
            work.Report(identityWork, ReferenceEquals(identities, before.Identities), facts.ChangedRooms.Count);
            identityWork.End();
            using var diagnosticWork = OperationTiming.Start("local-catalogue-diagnostic-preparation");
            var diagnostics = await RoomEditing.RoomDiagnosticIndex.PrepareAsync(before.Diagnostics, facts.Rooms, facts.ChangedRooms, YieldCurrent);
            work.Report(diagnosticWork, ReferenceEquals(diagnostics, before.Diagnostics), facts.ChangedRooms.Count);
            diagnosticWork.End();
            using var imageWork = OperationTiming.Start("local-catalogue-image-preparation");
            var images = ReferenceEquals(facts.Rooms, before.Rooms) ? before.Images
                : await PrepareImagesAsync(before, facts.Rooms, facts.ChangedRooms, YieldCurrent);
            work.Report(imageWork, ReferenceEquals(images, before.Images));
            imageWork.End();
            using var sidebarWork = OperationTiming.Start("local-catalogue-sidebar-preparation");
            var (sidebar, presentation) = before.Initialized && ReferenceEquals(facts.Rooms, before.Rooms) && facts.Groups == before.Groups &&
                facts.Order == before.Order && ReferenceEquals(facts.Statuses, before.Statuses) && ReferenceEquals(images, before.Images)
                ? (before.Sidebar, before.Presentation!)
                : await PrepareSidebarAsync(before, facts.Rooms, facts.Groups, facts.Order, facts.Statuses, images, YieldCurrent);
            work.Report(sidebarWork, ReferenceEquals(presentation, before.Presentation));
            sidebarWork.End();
            using var handoff = OperationTiming.Start("local-catalogue-existing-task-yield");
            if (context == PreparationContext.Ordinary)
            {
                using (work.MeasureYield()) await browser.YieldAsync(cancellation);
            }
            work.Report(handoff); handoff.End(context == PreparationContext.Startup ? TimingOutcome.Skipped : TimingOutcome.Complete);
            if (!Current() || !browser.CanAdoptLocal) return false;
            using var searchWork = OperationTiming.Start("local-catalogue-search-preparation");
            var search = before.Search is not null && ReferenceEquals(facts.Rooms, before.Rooms) ? before.Search
                : await SidebarSearchIndex.PrepareAsync(facts.Rooms, before.Rooms, before.Search, facts.ChangedRooms, YieldCurrent);
            work.Report(searchWork, ReferenceEquals(search, before.Search));
            searchWork.End();
            if (!Current() || !browser.CanAdoptLocal) return false;
            using var managerWork = OperationTiming.Start("local-catalogue-manager-preparation");
            var manager = ReferenceEquals(vocabulary, before.Vocabulary) ? before.Manager : PrepareManager(vocabulary);
            work.Report(managerWork, ReferenceEquals(manager, before.Manager)); managerWork.End();
            var candidate = new Candidate(facts.Rooms, facts.Groups, facts.Order, facts.Statuses, images, vocabulary,
                manager,
                 sidebar, presentation, search, true) { Reads = ReadObservations.Complete(), Identities = identities, Diagnostics = diagnostics,
                    ChangedRooms = facts.ChangedRooms,
                    FishingGroups = before.FishingGroups.SequenceEqual(read.FishingGroups) ? before.FishingGroups : read.FishingGroups };
            // Local DB coverage, not either retired global timestamp scope. No
            // generated freshness marker certifies an independently retained result.
            return await FinishAsync(candidate, read.State!.StateId, evidence, definitions);

            async Task<bool> FinishAsync(Candidate basis, string stateId,
                ImmutableDictionary<Guid, bool> basisEvidence, RequirementCatalogueManagerView? source)
            {
                // A moved image input doesn't invalidate any SQL-derived facts.
                // Always restage from the private basis, never from a partial pass.
                while (Current() && CanAdoptLocal && ReferenceEquals(proof, localInstallProof))
                {
                    if (browser.Current?.StateId != stateId) return false;
                    var latest = browser.Images;
                    var value = basis;
                    if (!ReferenceEquals(basisEvidence, latest))
                    {
                        bool CurrentInput() => Current() && CanAdoptLocal && ReferenceEquals(proof, localInstallProof)
                            && browser.Current?.StateId == stateId && ReferenceEquals(latest, browser.Images);
                        async Task CheckImages()
                        {
                            if (!CurrentInput()) throw new LocalReadInvalidatedException();
                            await YieldCurrent();
                            if (!CurrentInput()) throw new LocalReadInvalidatedException();
                        }
                        try { value = await PrepareImageEvidenceAsync(basis, latest, CheckImages); }
                        catch (LocalReadInvalidatedException) when (!CurrentInput()) { continue; }
                        if (!CurrentInput()) continue;
                    }
                    using var install = OperationTiming.Start("local-catalogue-candidate-install");
                    InstallLocal(value, stateId, latest, source);
                    prepared = true;
                    install.End(TimingOutcome.Incorporated);
                    load.End(TimingOutcome.Incorporated);
                    return true;
                }
                return false;
            }
        }
        catch when (!Current()) { return false; }
        finally
        {
            admission.Release();
            // Settlement is not a fact change. Forward only coherent successful
            // local preparation, including reuse, after releasing admission.
            if (prepared) DeliverLocalSettlement();
        }
    }

    private void DeliverLocalSettlement()
    {
        if (!localSettlementPending || !HasCurrentLocal) return;
        localSettlementPending = false;
        LocalSettled?.Invoke();
    }
    private void InstallLocal(Candidate candidate, string stateId, ImmutableDictionary<Guid, bool> evidence,
        RequirementCatalogueManagerView? definitions)
    {
        var previous = (appliedLocalStateId, appliedImageEvidence, localDefinitions);
        installingLocal = true;
        try
        {
            (appliedLocalStateId, appliedImageEvidence, localDefinitions) = (stateId, evidence, definitions);
            Install(candidate, localProof: new object());
        }
        catch
        {
            (appliedLocalStateId, appliedImageEvidence, localDefinitions) = previous;
            localInstallProof = null;
            throw;
        }
        finally { installingLocal = false; }
    }

    private static async Task<Candidate> PrepareImageEvidenceAsync(Candidate prior,
        ImmutableDictionary<Guid, bool> evidence, Func<Task> checkpoint)
    {
        var rooms = prior.Rooms;
        var images = prior.Images;
        var changed = ImmutableHashSet.CreateBuilder<Guid>();
        var inspected = 0;
        foreach (var (id, room) in prior.Rooms)
        {
            bool? exists = evidence.TryGetValue(id, out var known) ? known : null;
            if (room.Header.Metadata.ImageExists != exists)
            {
                rooms = rooms.SetItem(id, room with { Header = room.Header with { Metadata = new(exists) } });
                images = images.SetItem(id, ImageStateFor(room, exists));
                changed.Add(id);
            }
            if (++inspected % 128 == 0) await checkpoint();
        }
        var (sidebar, presentation) = ReferenceEquals(images, prior.Images) ? (prior.Sidebar, prior.Presentation)
            : await PrepareSidebarAsync(prior, rooms, prior.Groups, prior.Order, prior.Statuses, images, checkpoint);
        // Retire original-request read witnesses just as the complete catalogue
        // adoption did. Do not let older retained results regress new observations.
        return prior with { Rooms = rooms, Images = images, ChangedRooms = prior.ChangedRooms.Union(changed), Reads = ReadObservations.Complete(),
            Sidebar = sidebar, Presentation = presentation };
    }

    private static ConfirmedVocabulary PrepareLocalVocabulary(RequirementCatalogueManagerView source, ConfirmedVocabulary? prior)
    {
        IEnumerable<(VocabularyDefinition Value, IReadOnlyList<string> Aliases)>[] kinds = [
            source.Predicates.Select(x => (new VocabularyDefinition(x.Id, x.Name, x.Category, x.SortOrder, x.Aliases, x.InputSyntax, x.OutputSyntax, x.Notes), x.ParsedAliases)),
            source.Crests.Select(x => (new VocabularyDefinition(x.Id, x.Name, x.Category, x.SortOrder, x.Aliases, null, x.OutputValue, x.Notes), x.ParsedAliases)),
            source.Methods.Select(x => (new VocabularyDefinition(x.Id, x.Name, x.Category, x.SortOrder, x.Aliases, null, x.OutputValue, x.Notes), x.ParsedAliases)),
            source.Items.Select(x => (new VocabularyDefinition(x.Id, x.Name, x.Category, x.SortOrder, x.Aliases, null, x.OutputValue, x.Notes), x.ParsedAliases)),
            source.Countables.Select(x => (new VocabularyDefinition(x.Id, x.Name, x.Category, x.SortOrder, x.Aliases, null, x.OutputValue, x.Notes), x.ParsedAliases)),
            source.Souls.Select(x => (new VocabularyDefinition(x.Id, x.Name, x.Category, x.SortOrder, x.Aliases, null, x.OutputValue, x.Notes) { IntendedDifficulty = x.IntendedDifficulty }, x.ParsedAliases))];
        var prepared = ImmutableArray.CreateBuilder<ImmutableArray<ConfirmedDefinition>>(6);
        for (var index = 0; index < kinds.Length; index++)
        {
            var old = prior?.Kinds[index] ?? [];
            var byId = old.ToDictionary(x => x.Value.Id);
            var next = kinds[index].Select(x => byId.TryGetValue(x.Value.Id, out var retained) && retained.Value == x.Value
                ? retained : new ConfirmedDefinition(x.Value, x.Aliases.ToImmutableArray())).ToImmutableArray();
            prepared.Add(old.SequenceEqual(next) ? old : next);
        }
        return prior is not null && prepared.Select((kind, index) => kind == prior.Kinds[index]).All(x => x)
            ? prior : new(prepared.ToImmutable());
    }
}
