using System.Collections.Immutable;
using Silksong_Rando_Logic_Manager.Services;
using SilksongRandoLogicManager.Contracts;
using SilksongRandoLogicManager.Contracts.Diagnostics;

namespace SilksongRandoLogicManager.Client;

public sealed partial class ConfirmedCatalogue
{
    private string? appliedLocalStateId;
    private ImmutableDictionary<Guid, bool>? appliedImageEvidence;
    private RequirementCatalogueManagerView? localDefinitions;
    private bool cacheEventsAttached;
    private bool localSettlementPending;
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
        await ReadLocalAsync(progress, PreparationContext.Startup, required: true);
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
            if (!await RefreshAsync(PreparationContext.Ordinary)) return;
            // The existing local completion notification also owns derived map
            // input. Common values can be unchanged for a map-only publication.
            // Do not require an initiating feature to remain mounted to finish it.
            await PrepareRetainedMapAsync();
        }
        catch (OperationCanceledException) when (disposed) { }
        catch (Exception error) { if (!disposed && !runtime.Retired) BackgroundFailed?.Invoke(error); }
    }
    private bool HasCurrentLocal => CanAdoptLocal && !mutation && localInstallProof is not null
        && browser.Current?.StateId == appliedLocalStateId && ReferenceEquals(appliedImageEvidence, browser.Images);

    private async Task<bool> ReadLocalAsync(Func<InitialCatalogueProgress, Task>? progress = null,
        PreparationContext context = PreparationContext.Ordinary, bool required = false)
    {
        // The rejected read's caller still owns adoption, even on the last
        // generic pass. Mutation cleanup is not proof of a future refresh.
        while (!disposed && !runtime.Retired)
        {
            if (mutationSettlement is not null || !browser.CanAdoptLocal)
            {
                // Never hold admission waiting for the operation that needs it.
                // Capture the actual completion; if it already ended there is
                // nothing to await. Recheck after wake for a replacement owner.
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                void Retired() { if (runtime.Retired) wait.Cancel(); }
                runtime.Changed += Retired;
                try
                {
                    runtime.RequireActive();
                    if (mutationSettlement is { } changing) await changing.Task.WaitAsync(wait.Token);
                    if (!await browser.WaitForLocalReadinessAsync(wait.Token, required)) return false;
                }
                catch when (!required && (disposed || runtime.Retired)) { return false; }
                finally { runtime.Changed -= Retired; }
                continue;
            }
            if (await TryReadLocalAsync(progress, context) && HasCurrentLocal && !localSettlementPending) return true;
        }
        if (required) { runtime.RequireActive(); ObjectDisposedException.ThrowIf(disposed, this); }
        return false;
    }

    private async Task<bool> TryReadLocalAsync(Func<InitialCatalogueProgress, Task>? progress,
        PreparationContext context)
    {
        using var load = OperationTiming.Start("local-catalogue-prepare-install");
        var work = new LocalLoadWork();
        var prepared = false;
        var ownerEpoch = epoch; long ownerGeneration = 0;
        bool Current() => Owns(ownerEpoch, ownerGeneration) && !mutation && !lifetime.IsCancellationRequested;
        async Task YieldCurrent()
        {
            lifetime.Token.ThrowIfCancellationRequested();
            if (!Current()) throw new OperationCanceledException();
            if (context == PreparationContext.Ordinary)
            {
                using (work.MeasureYield()) await browser.YieldAsync(lifetime.Token);
            }
            lifetime.Token.ThrowIfCancellationRequested();
            if (!Current()) throw new OperationCanceledException();
        }
        using var wait = OperationTiming.Start("local-catalogue-admission-wait");
        await admission.WaitAsync(lifetime.Token);
        wait.End();
        try
        {
            if (disposed || ownerEpoch != epoch || mutation || !browser.CanAdoptLocal) return false;
            ownerGeneration = ++generation;
            using var stateCheck = OperationTiming.Start("local-catalogue-state-check");
            var state = await browser.ReadStateAsync(lifetime.Token);
            stateCheck.End(TimingOutcome.Returned);
            if (!Current()) return false;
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
            var read = await browser.ReadCatalogueAsync(before.Rooms, lifetime.Token);
            query.End(TimingOutcome.Returned);
            if (!Current()) return false;
            var evidence = browser.Images;
            using var materialize = OperationTiming.Start("local-catalogue-record-materialization");
            var facts = await LocalCatalogueMaterializer.MergeAsync(read, new(before.Rooms, before.Statuses, before.Order, before.Groups),
                evidence, YieldCurrent, lifetime.Token, work);
            work.Report(materialize, ReferenceEquals(facts.Rooms, before.Rooms), facts.Rooms.Count);
            materialize.End();
            if (!Current()) return false;
            using var definitionWork = OperationTiming.Start("local-catalogue-vocabulary-materialization");
            var definitions = await LocalLogicMaterializer.VocabularyAsync(read.Vocabulary!, r => r.Freeze(), localDefinitions,
                YieldCurrent, lifetime.Token, work);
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
                using (work.MeasureYield()) await browser.YieldAsync(lifetime.Token);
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
                 sidebar, presentation, search, true) { Reads = ReadObservations.Complete(), Identities = identities, Diagnostics = diagnostics, ChangedRooms = facts.ChangedRooms };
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
            if (prepared && localSettlementPending && HasCurrentLocal)
            {
                localSettlementPending = false;
                LocalSettled?.Invoke();
            }
        }
    }
    private void InstallLocal(Candidate candidate, string stateId, ImmutableDictionary<Guid, bool> evidence,
        RequirementCatalogueManagerView? definitions)
    {
        var previous = (appliedLocalStateId, appliedImageEvidence, localDefinitions);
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
            source.Souls.Select(x => (new VocabularyDefinition(x.Id, x.Name, x.Category, x.SortOrder, x.Aliases, null, x.OutputValue, x.Notes), x.ParsedAliases))];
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
