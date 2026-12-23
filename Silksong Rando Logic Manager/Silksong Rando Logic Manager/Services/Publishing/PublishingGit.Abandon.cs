using LibGit2Sharp;

namespace Silksong_Rando_Logic_Manager.Services.Publishing;

internal sealed partial class PublishingGit
{
    // Returns true only if the configured destination already contains this
    // attempt. Otherwise the verified local base has been marked durably.
    public bool Abandon(PublishingJournal journal, Action restoring)
    {
        if (journal.Phase != "PendingPush") throw new InvalidOperationException("Abandon requires PendingPush.");
        RequireAbandonDestination(journal);
        var branch = "refs/heads/" + settings.Branch;
        var expected = new ObjectId(journal.Commit!);
        using (var repo = OpenOwned(verifyCheckout: false))
        {
            var (advertised, tip) = FreshAbandonTip(repo, branch, expected);
            if (advertised == expected) return true;
            try
            {
                var pendingObject = repo.Lookup<Commit>(expected)
                    ?? throw new PublishingBlock($"The exact pending commit object {expected} is missing. Keep Repository and Staging; have the maintainer establish its identity before checking ancestry or attempting local undo.");
                if (Contains(repo, tip!, pendingObject)) return true;
                var baseObject = ReadAbandonBase(repo, journal);
                if (!Contains(repo, tip!, baseObject))
                    throw new PublishingBlock($"GitHub branch {settings.Branch} is at {advertised}, which contains neither the pending commit nor its recorded base {baseObject.Sha}. Keep the attempt. Have the repository owner verify the intended branch history; a blind push retry will not resolve this.");
            }
            catch (LibGit2SharpException ex) { throw RemoteAbandonFailure(ex); }
        }

        // Only an undelivered attempt needs usable undo evidence. Open the
        // ordinary owned checkout before any path/index/worktree observation.
        using var current = Open();
        RequireAbandonRef(current, branch, expected.Sha);
        VerifyRecoveryEvidence(current, journal, advancing: false);
        if (!Directory.Exists(storage.Candidate))
            throw new PublishingBlock("Staging/Candidate is missing. Keep Repository, Staging/current.json and any Rollback files; have the maintainer recover the verified candidate evidence before undo.");
        storage.Validate(journal);
        var pending = ReadAbandonPending(current, journal);
        var baseline = ReadAbandonBase(current, journal);
        var savedIndex = ReadAbandonBaseIndex(current, journal, baseline.Tree);
        var indexPath = Path.Combine(current.Info.Path, "index");
        var pendingIndex = ReadAbandonIndex(indexPath, "before verifying the pending checkout");
        VerifyAbandonIndex(pendingIndex, pending.Tree, "pending commit");
        var pendingIndexHash = PublishingStorage.Hash(pendingIndex);
        RequireAbandonFiles(current, journal, baseline.Tree, pending.Tree, allowBefore: false, allowAfter: true);
        RequireAbandonStatus(current, journal, pending.Tree, allowOwnedDifferences: false);
        RequireIndexBytes(indexPath, pendingIndexHash, "while verifying the pending checkout");
        if (pendingIndexHash == journal.IndexHash)
            throw new PublishingBlock("The pending index bytes do not distinguish the attempt from its recorded base. Keep both indexes and the journal for maintainer inspection; no undo was started.");

        using var native = new AbandonRef(current);
        RequireAbandonRef(current, branch, pending.Sha);
        RequireIndexBytes(indexPath, pendingIndexHash, "before recording abandon intent");
        journal.AbandonPendingIndexHash = pendingIndexHash;
        try { SaveAbandonPhase(journal, PublishingJournal.Abandoning); }
        catch { journal.AbandonPendingIndexHash = null; throw; }
        restoring();
        RestoreAbandonment(journal, current, branch, baseline, pending, savedIndex, native);
        return false;
    }

    // Confirmation and permission to clear staging are independent. A locally
    // blocked terminal marker is still authoritative about remote delivery.
    public void VerifyConfirmedCleanup(PublishingJournal journal)
    {
        RequireAbandonDestination(journal);
        using var repo = OpenOwned(verifyCheckout: true, configureCheckout: false);
        var branch = "refs/heads/" + settings.Branch;
        RequireAbandonRef(repo, branch, journal.Commit!);
        VerifyRecoveryEvidence(repo, journal, advancing: false, verifyRollback: false);
        var pending = ReadAbandonPending(repo, journal);
        var baseline = ReadAbandonBase(repo, journal);
        var index = Path.Combine(repo.Info.Path, "index");
        RequireIndexPresentAndUnlocked(index, "before verifying confirmed-publication cleanup");
        var observedHash = PublishingStorage.FileHash(index);
        VerifyConfirmedIndex(repo, pending.Tree);
        RequireAbandonFiles(repo, journal, baseline.Tree, pending.Tree, allowBefore: false, allowAfter: true);
        RequireAbandonStatus(repo, journal, pending.Tree, allowOwnedDifferences: false);
        RequireIndexBytes(index, observedHash, "while verifying confirmed-publication cleanup");
        RequireAbandonRef(repo, branch, pending.Sha);
    }

    private static void VerifyConfirmedIndex(Repository repo, Tree expected)
    {
        // Staging retirement never installs index bytes. Use the pinned Git
        // reader and compare the actual stage-zero entries, without rejecting
        // harmless extensions that ordinary publishing already accepts.
        var entries = Blobs(expected).ToDictionary(x => x.Path, x => x.Blob.Id, StringComparer.Ordinal);
        foreach (var entry in repo.Index)
        {
            if (entry.StageLevel != StageLevel.Staged || !entries.Remove(entry.Path, out var id) ||
                entry.Id != id || entry.Mode != expected[entry.Path].Mode)
                throw Conflict();
        }
        if (entries.Count != 0) throw Conflict();

        PublishingBlock Conflict() => new($"The live index does not contain exactly the confirmed commit tree {expected.Sha} at stage zero. Keep Repository and Staging; have the maintainer check staged additions, removals, modes and conflicts before local cleanup.");
    }

    // Initialization only: the recorded intent is the authorization for this
    // local continuation. There is no fetch, remote query or push in this flow.
    public void RecoverAbandonment(PublishingJournal journal)
    {
        if (journal.Phase is not (PublishingJournal.Abandoning or PublishingJournal.Abandoned))
            throw new InvalidOperationException("Local abandon recovery requires durable abandon intent.");
        RequireAbandonDestination(journal);
        using var repo = Open();
        var branch = "refs/heads/" + settings.Branch;
        var baseline = ReadAbandonBase(repo, journal);
        var head = repo.Head.Tip.Sha;
        if (journal.Phase == PublishingJournal.Abandoned || head == baseline.Sha)
        {
            // A completed cleanup may already have removed the backup index,
            // Candidate and Rollback. The marker, base and live bytes suffice.
            VerifyRestoredAbandonment(repo, journal, branch, baseline);
            if (journal.Phase == PublishingJournal.Abandoning) SaveAbandonPhase(journal, PublishingJournal.Abandoned);
            return;
        }
        RequireAbandonRef(repo, branch, journal.Commit!);
        VerifyRecoveryEvidence(repo, journal, advancing: false);
        var pending = ReadAbandonPending(repo, journal);
        var savedIndex = ReadAbandonBaseIndex(repo, journal, baseline.Tree);
        using var native = new AbandonRef(repo);
        RestoreAbandonment(journal, repo, branch, baseline, pending, savedIndex, native);
    }

    private void RestoreAbandonment(PublishingJournal journal, Repository repo, string branch, Commit baseline,
        Commit pending, byte[] savedIndex, AbandonRef native)
    {
        RequireAbandonRef(repo, branch, pending.Sha);
        var index = Path.Combine(repo.Info.Path, "index");
        var observedIndex = ReadAbandonIndex(index, "before continuing local undo");
        var beforeIndex = PublishingStorage.Hash(observedIndex);
        if (beforeIndex == journal.AbandonPendingIndexHash) VerifyAbandonIndex(observedIndex, pending.Tree, "pending commit");
        else if (beforeIndex == journal.IndexHash) VerifyAbandonIndex(observedIndex, baseline.Tree, "recorded base");
        else throw new PublishingBlock("Repository/.git/index matches neither the recorded pending nor base index. Keep both indexes and Staging/current.json; the operator must establish which bytes belong to this undo before recovery.");

        // The index is replaced only after all files have been restored. A
        // base index with any remaining postimage is not our interrupted state.
        var indexRestored = beforeIndex == journal.IndexHash;
        RequireAbandonFiles(repo, journal, baseline.Tree, pending.Tree, allowBefore: true, allowAfter: !indexRestored);
        RequireAbandonStatus(repo, journal, pending.Tree, allowOwnedDifferences: true);
        if (!indexRestored)
        {
            foreach (var (path, before) in journal.Preimages)
            {
                var target = PublishingStorage.Resolve(storage.Repository, path);
                var current = ReadRecoveryFile(repo, path, target);
                if (MatchesRecoveryFile(current, before, baseline.Tree[path])) continue;
                if (!MatchesRecoveryFile(current, journal.Files.GetValueOrDefault(path), pending.Tree[path]))
                    throw AbandonFileConflict(journal, baseline.Tree, pending.Tree, path, current);
                var bytes = before is null ? null : File.ReadAllBytes(RequireRollbackFile(storage.Rollback, $"files/{path}"));
                if (bytes is not null && PublishingStorage.Hash(bytes) != before)
                    throw new PublishingBlock($"Saved raw preimage for {path} changed during undo. Keep both copies and the journal; have the maintainer identify verified original bytes before recovering.");
                RequireAbandonRef(repo, branch, pending.Sha);
                RequireIndexBytes(index, beforeIndex, "during file restoration");
                current = ReadRecoveryFile(repo, path, target);
                if (!MatchesRecoveryFile(current, journal.Files.GetValueOrDefault(path), pending.Tree[path]))
                    throw AbandonFileConflict(journal, baseline.Tree, pending.Tree, path, current);
                if (bytes is not null) storage.Atomic(target, bytes);
                else File.Delete(target);
            }

            RequireAbandonFiles(repo, journal, baseline.Tree, pending.Tree, allowBefore: true, allowAfter: false);
            RequireAbandonStatus(repo, journal, pending.Tree, allowOwnedDifferences: true);
            RequireAbandonRef(repo, branch, pending.Sha);
            InstallAbandonIndex(repo, journal, savedIndex);
        }

        // A fresh repository handle must see the exact base index and worktree
        // while the branch still refers to the pending commit.
        using (var restored = Open())
        {
            RequireAbandonRef(restored, branch, pending.Sha);
            VerifyRestoredIndex(index, journal, baseline.Tree);
            RequireAbandonFiles(restored, journal, baseline.Tree, pending.Tree, allowBefore: true, allowAfter: false);
            RequireAbandonStatus(restored, journal, pending.Tree, allowOwnedDifferences: true);
            RequireIndexBytes(index, journal.IndexHash!, "before moving the local branch");
            RequireAbandonRef(restored, branch, pending.Sha);
            native.Restore(branch, journal.Commit!, journal.BaseCommit);
        }
        using var complete = Open();
        VerifyRestoredAbandonment(complete, journal, branch, baseline);
        SaveAbandonPhase(journal, PublishingJournal.Abandoned);
    }

    private void VerifyRestoredAbandonment(Repository repo, PublishingJournal journal, string branch, Commit baseline)
    {
        RequireAbandonRef(repo, branch, baseline.Sha);
        var index = Path.Combine(repo.Info.Path, "index");
        VerifyRestoredIndex(index, journal, baseline.Tree);
        // No Candidate/Rollback/old commit object is required after the ref
        // moved. The raw preimages and exact base are still named by the marker.
        RequireAbandonFiles(repo, journal, baseline.Tree, pending: null, allowBefore: true, allowAfter: false);
        RequireAbandonStatus(repo, journal, baseline.Tree, allowOwnedDifferences: false);
        RequireIndexBytes(index, journal.IndexHash!, "while verifying the restored base");
        RequireAbandonRef(repo, branch, baseline.Sha);
    }

    private void SaveAbandonPhase(PublishingJournal journal, string phase)
    {
        var previous = journal.Phase;
        journal.Phase = phase;
        try { storage.Save(journal); }
        catch { journal.Phase = previous; throw; }
    }

    private void RequireAbandonDestination(PublishingJournal journal)
    {
        if (journal.Configuration != settings.Identity)
            throw new PublishingBlock("The retained attempt belongs to different repository or branch settings. Keep Repository and Staging; have the server operator compare the configured destination with the journal before recovering it.");
    }

    private static Commit ReadAbandonBase(Repository repo, PublishingJournal journal) =>
        repo.Lookup<Commit>(new ObjectId(journal.BaseCommit))
        ?? throw new PublishingBlock($"The exact recorded base commit {journal.BaseCommit} is missing. Keep Repository and Staging/current.json; have the maintainer locate that object before checking ancestry or restoring files.");

    private static Commit ReadAbandonPending(Repository repo, PublishingJournal journal) =>
        repo.Lookup<Commit>(new ObjectId(journal.Commit!))
        ?? throw new PublishingBlock($"The exact pending commit {journal.Commit} is missing. Keep Repository and Staging/current.json; have the maintainer verify the intended checkout commit before cleanup or undo.");

    private static void RequireAbandonRef(Repository repo, string branch, string expected)
    {
        var observed = repo.Refs[branch];
        var head = repo.Refs["HEAD"];
        if (head is not SymbolicReference || head.TargetIdentifier != branch ||
            observed is not DirectReference || observed.TargetIdentifier != expected)
            throw new PublishingBlock($"Local HEAD and {branch} do not identify expected commit {expected}.\nHEAD target: {head?.TargetIdentifier ?? "(missing)"}\nBranch target: {observed?.TargetIdentifier ?? "(missing)"}\nKeep Repository and Staging; have the repository owner compare both refs with Staging/current.json before any further recovery.");
    }

    private byte[] ReadAbandonBaseIndex(Repository guarded, PublishingJournal journal, Tree baseline)
    {
        var path = RequireRollbackFile(storage.Rollback, "index");
        var bytes = ReadAbandonIndex(path, "before verifying the saved base index");
        if (PublishingStorage.Hash(bytes) != journal.IndexHash)
            throw new PublishingBlock("The saved base index does not match its recorded bytes. Keep both indexes and Staging/current.json; have the maintainer verify which index belongs to the base.");
        VerifyAbandonIndex(bytes, baseline, "saved base");
        // Also make the pin parse the saved file (including the derived TREE
        // cache) before restoring it. Semantic proof remains tied to bytes above.
        try
        {
            using var backup = new Repository(guarded.Info.Path, new RepositoryOptions { IndexPath = path });
            _ = backup.Index.Count;
        }
        catch (LibGit2SharpException ex)
        {
            throw new PublishingAbandonFailure("Git could not read the saved base index. Keep both indexes and Staging/current.json; have the maintainer recover a readable verified copy before undo.", ex);
        }
        RequireIndexBytes(path, journal.IndexHash!, "while verifying the saved base index");
        return bytes;
    }

    private static void VerifyRestoredIndex(string path, PublishingJournal journal, Tree baseline)
    {
        var bytes = ReadAbandonIndex(path, "before verifying the restored base index");
        if (PublishingStorage.Hash(bytes) != journal.IndexHash)
            throw new PublishingBlock("The live index differs from the exact saved base index. Keep Repository and Staging/current.json; have the maintainer verify the observed index before continuing recovery.");
        VerifyAbandonIndex(bytes, baseline, "restored base");
    }

    private static void RequireIndexPresentAndUnlocked(string path, string context)
    {
        var lockPath = path + ".lock";
        PublishingStorage.CheckPath(lockPath, "index.lock");
        if (File.Exists(lockPath) || Directory.Exists(lockPath))
            throw new PublishingBlock($"An index lock appeared {context}. Preserve it and both indexes; have the server operator verify whether another writer is active before continuing recovery.");
        PublishingStorage.CheckPath(path, "index");
        if (!File.Exists(path))
            throw new PublishingBlock($"The required Git index is missing {context}. Keep the journal and both index locations for local recovery.");
    }

    private static void RequireIndexBytes(string path, string expected, string context)
    {
        RequireIndexPresentAndUnlocked(path, context);
        RequireIndexHash(path, expected, context);
    }

    private static void RequireIndexHash(string path, string expected, string context)
    {
        if (PublishingStorage.FileHash(path) != expected)
            throw new PublishingBlock($"Index bytes changed {context}. Keep Repository/.git/index, Staging/Rollback/index and Staging/current.json; have the server operator identify the conflicting changes before recovery.");
    }

    private void RequireAbandonFiles(Repository repo, PublishingJournal journal, Tree baseline, Tree? pending, bool allowBefore, bool allowAfter)
    {
        foreach (var (path, before) in journal.Preimages)
        {
            if (!Owned(path)) throw new PublishingBlock($"The abandon journal names a path outside publication ownership: {path}. Keep Staging/current.json for maintainer inspection.");
            var current = ReadRecoveryFile(repo, path, PublishingStorage.Resolve(storage.Repository, path));
            if ((!allowBefore || !MatchesRecoveryFile(current, before, baseline[path])) &&
                (!allowAfter || !MatchesRecoveryFile(current, journal.Files.GetValueOrDefault(path), pending![path])))
                throw AbandonFileConflict(journal, baseline, pending, path, current);
        }
    }

    private static PublishingBlock AbandonFileConflict(PublishingJournal journal, Tree baseline, Tree? pending, string path, string? actual) =>
        new($"Repository/{path} does not match the recorded file state required for local reconciliation.\nBefore:\n{FileFacts(actual, journal.Preimages[path], baseline[path])}\n" +
            (pending is null ? "" : $"After:\n{FileFacts(actual, journal.Files.GetValueOrDefault(path), pending[path])}\n") +
            "Keep the checkout and staging evidence; have the maintainer compare the recorded and actual raw bytes and file presence before undo or cleanup.");

    private void RequireAbandonStatus(Repository repo, PublishingJournal journal, Tree expected, bool allowOwnedDifferences)
    {
        PublishingStorage.CheckTree(storage.Repository);
        bool OutsideExpectedChange(string path) => !allowOwnedDifferences || !journal.Preimages.ContainsKey(path);
        var unexpected = repo.RetrieveStatus(new StatusOptions
            { IncludeIgnored = true, RecurseIgnoredDirs = true, IncludeUntracked = true, RecurseUntrackedDirs = true })
            .Where(x => OutsideExpectedChange(x.FilePath)).ToArray();
        if (unexpected.Length != 0)
            throw new PublishingBlock($"Local verification found unexpected tracked, untracked or ignored changes in the checkout:\n{StatusFacts(unexpected)}\nKeep these files and Staging. Have the repository owner identify their ownership before recovering; do not reset or delete them to bypass this check.");

        // Compare the tree directly as well: index-based status can suppress
        // worktree changes for entries marked skip-worktree or assume-unchanged.
        using var treeDiff = repo.Diff.Compare<TreeChanges>(expected, DiffTargets.WorkingDirectory);
        var changed = treeDiff.Where(x => OutsideExpectedChange(x.Path) ||
            (!string.IsNullOrEmpty(x.OldPath) && OutsideExpectedChange(x.OldPath))).ToArray();
        if (changed.Length != 0)
            throw new PublishingBlock($"Local verification found unexpected worktree differences against Git tree {expected.Sha}:\n" +
                string.Join("\n", changed.OrderBy(x => x.Path, StringComparer.Ordinal).Select(x => $"{x.Path} — {x.Status}")) +
                "\nKeep these files and Staging. Have the repository owner compare these paths directly with the expected tree before recovering.");
    }

    private (ObjectId Id, Commit? Commit) FreshAbandonTip(Repository repo, string branch, ObjectId expected)
    {
        try
        {
            var advertised = Read();
            if (advertised == expected) return (advertised, null);
            var present = repo.Lookup<Commit>(advertised);
            if (present is not null) return (advertised, present);
            // The guarded URL opens an anonymous remote. A source-only refspec
            // has no destination ref, and no configured passive refspec can
            // update tracking refs. Fetch objects, then read the branch again.
            CheckConfiguration(repo);
            var fetch = FetchOptions();
            fetch.Prune = false;
            Commands.Fetch(repo, settings.RepositoryUrl, [branch], fetch, null);
            advertised = Read();
            if (advertised == expected) return (advertised, null);
            present = repo.Lookup<Commit>(advertised);
            if (present is not null) return (advertised, present);
            throw new PublishingBlock($"GitHub branch {settings.Branch} advertises {advertised}, but its commit could not be verified locally after fetching. The attempt was kept. Verify the branch is stable and accessible before requesting another check.");

            ObjectId Read()
            {
                CheckConfiguration(repo);
                var reference = repo.Network.ListReferences(repo.Network.Remotes["origin"], Credentials)
                    .SingleOrDefault(x => x.CanonicalName == branch);
                if (reference is null)
                    throw new PublishingBlock($"GitHub does not advertise configured branch {settings.Branch} to this connection. Keep the attempt and have the repository owner verify the branch name, existence and visibility; a cached tracking ref cannot establish delivery.");
                if (reference is not DirectReference)
                    throw new PublishingBlock($"GitHub did not advertise {settings.Branch} as a direct branch ref. Keep the attempt and have the repository owner verify the configured destination.");
                return new ObjectId(reference.TargetIdentifier);
            }
        }
        catch (Exception ex) when (ex is LibGit2SharpException or InvalidOperationException) { throw RemoteAbandonFailure(ex); }
    }

    private static bool Contains(Repository repo, Commit tip, Commit ancestor) =>
        tip.Id == ancestor.Id || repo.ObjectDatabase.FindMergeBase(tip, ancestor)?.Id == ancestor.Id;

    private PublishingAbandonFailure RemoteAbandonFailure(Exception cause) =>
        new($"GitHub branch {settings.Branch} could not be verified. The pending attempt was kept and no undo was started. Have the server operator check repository access, credentials and network connectivity before requesting another check.", cause);
}
