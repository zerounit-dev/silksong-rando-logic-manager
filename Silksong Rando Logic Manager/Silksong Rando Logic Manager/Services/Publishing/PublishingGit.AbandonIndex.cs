using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using LibGit2Sharp;

namespace Silksong_Rando_Logic_Manager.Services.Publishing;

internal sealed partial class PublishingGit
{
    private static readonly UTF8Encoding IndexPaths = new(false, true);

    // Read one byte observation for both admission and the recorded hash. A
    // separate native/managed Index handle could parse a different file, and
    // LibGit2Sharp's entries do not expose the on-disk extended flags.
    private static void VerifyAbandonIndex(ReadOnlySpan<byte> bytes, Tree tree, string description)
    {
        PublishingBlock Conflict(string reason) =>
            new($"The {description} index does not prove an ordinary, exact match for Git tree {tree.Sha}: {reason}. Keep both indexes, the checkout and Staging/current.json; have the maintainer compare the index evidence before local cleanup or undo.");

        const int header = 12, checksumLength = 20, fixedEntry = 62;
        if (bytes.Length < header + checksumLength || !bytes[..4].SequenceEqual("DIRC"u8))
            throw Conflict("invalid Git index header");
        var version = BinaryPrimitives.ReadUInt32BigEndian(bytes[4..]);
        if (version is < 2 or > 4) throw Conflict($"unsupported Git index version {version}");
        var count = BinaryPrimitives.ReadUInt32BigEndian(bytes[8..]);
        var end = bytes.Length - checksumLength;
        var checksum = bytes[end..];
        // The pin supports Git's all-zero optional skipHash trailer. In either
        // form the whole observation receives its own exact journal hash.
        if (checksum.ContainsAnyExcept((byte)0) && !SHA1.HashData(bytes[..end]).AsSpan().SequenceEqual(checksum))
            throw Conflict("invalid Git index checksum");

        var entries = Blobs(tree).ToDictionary(x => x.Path, x => x.Blob.Id, StringComparer.Ordinal);
        if (count != entries.Count) throw Conflict("entry count differs from the tree");
        var remaining = bytes[header..end];
        byte[] previous = [];
        for (var i = 0; i < count; i++)
        {
            if (remaining.Length < fixedEntry) throw Conflict("truncated index entry");
            var flags = BinaryPrimitives.ReadUInt16BigEndian(remaining[60..]);
            if ((flags & 0xB000) != 0) throw Conflict("nonzero stage or assume-unchanged flag");
            var cursor = fixedEntry;
            if ((flags & 0x4000) != 0)
            {
                if (version == 2 || remaining.Length < cursor + 2) throw Conflict("invalid extended flags");
                var extended = BinaryPrimitives.ReadUInt16BigEndian(remaining[cursor..]);
                if ((extended & 0x4000) != 0) throw Conflict("skip-worktree flag");
                if ((extended & 0x2000) != 0) throw Conflict("intent-to-add flag");
                if (extended != 0) throw Conflict("unsupported extended entry flags");
                cursor += 2;
            }

            var prefix = 0;
            if (version == 4)
            {
                // Git index v4 removes a varint number of *bytes* from the
                // previous path, then appends a NUL-terminated byte suffix.
                long strip = 0;
                byte next;
                do
                {
                    if (cursor >= remaining.Length) throw Conflict("truncated v4 path prefix");
                    next = remaining[cursor++];
                    strip = (strip << 7) + (next & 127);
                    if (strip > previous.Length) throw Conflict("invalid v4 path prefix");
                    if ((next & 128) != 0) strip++;
                } while ((next & 128) != 0);
                prefix = previous.Length - (int)strip;
            }
            var suffix = remaining[cursor..].IndexOf((byte)0);
            if (suffix < 0 || (flags & 0xfff) != Math.Min(prefix + suffix, 0xfff))
                throw Conflict("invalid path or path length");
            var pathBytes = new byte[prefix + suffix];
            previous.AsSpan(0, prefix).CopyTo(pathBytes);
            remaining.Slice(cursor, suffix).CopyTo(pathBytes.AsSpan(prefix));
            if (previous.AsSpan().SequenceCompareTo(pathBytes) >= 0)
                throw Conflict("unordered, duplicate or empty path");
            previous = pathBytes;
            string path;
            try { path = IndexPaths.GetString(pathBytes); }
            catch (DecoderFallbackException) { throw Conflict("invalid UTF-8 path"); }

            if (!entries.Remove(path, out var id) ||
                !remaining.Slice(40, 20).SequenceEqual(Convert.FromHexString(id.Sha)) ||
                BinaryPrimitives.ReadUInt32BigEndian(remaining[24..]) != (uint)tree[path].Mode)
                throw Conflict($"path {path} has a different blob or mode");
            var size = cursor + suffix + 1;
            var aligned = version == 4 ? size : ((long)size + 7) & ~7L;
            if (aligned > remaining.Length || remaining[size..(int)aligned].ContainsAnyExcept((byte)0))
                throw Conflict("invalid entry padding");
            remaining = remaining[(int)aligned..];
        }
        // TREE is a derived cache; the entries above, not the cache, prove the
        // identity. The pinned reader can ignore unknown optional extensions;
        // this destructive path must not silently discard unproved metadata.
        if (!remaining.IsEmpty &&
            (remaining.Length < 8 || !remaining[..4].SequenceEqual("TREE"u8) ||
             BinaryPrimitives.ReadUInt32BigEndian(remaining[4..]) != remaining.Length - 8))
            throw Conflict("unsupported or conflicting index extension");
    }

    private static byte[] ReadAbandonIndex(string path, string context)
    {
        RequireIndexPresentAndUnlocked(path, context);
        return File.ReadAllBytes(path);
    }

    private void InstallAbandonIndex(Repository guarded, PublishingJournal journal, byte[] savedIndex)
    {
        var index = Path.Combine(storage.Repository, ".git", "index");
        if (journal.Phase != PublishingJournal.Abandoning ||
            Path.GetFullPath(Path.Combine(guarded.Info.Path, "index")) != index)
            throw new InvalidOperationException("Only durable local undo may install an index in the guarded publication repository.");
        var lockPath = index + ".lock";
        RequireIndexPresentAndUnlocked(index, "before restoring the saved index");
        FileStream owned;
        try { owned = new FileStream(lockPath, FileMode.CreateNew, FileAccess.Write, FileShare.None); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new PublishingAbandonFailure("Could not acquire the exclusive Repository/.git/index.lock for local undo. Any existing lock was left untouched. Keep the journal and have the server operator identify any Git writer or access failure before continuing recovery.", ex);
        }

        using (owned)
        {
            // If the acquired name itself cannot be verified, do not enter
            // the ordinary failure path that can retire this invocation's lock.
            try { RequireOrdinaryIndexPath(lockPath); }
            catch (Exception ex) when (ex is PublishingBlock or IOException or UnauthorizedAccessException)
            {
                throw new PublishingAbandonFailure("Could not verify the acquired index lock path. Preserve any index.lock and the interrupted journal; have the server operator verify path and lock ownership before continuing.", ex);
            }
            try
            {
                RequireOrdinaryIndexPath(index);
                // A conventional Git writer either finished before CreateNew
                // (and this comparison sees its index), or cannot install an
                // index until our lockfile itself is renamed out of the way.
                RequireIndexHash(index, journal.AbandonPendingIndexHash!, "under the exclusive lock");
                if (PublishingStorage.Hash(savedIndex) != journal.IndexHash)
                    throw new PublishingBlock("The saved base buffer no longer matches its recorded index hash. Keep both indexes and Staging/current.json; have the maintainer recover the verified base index.");
                owned.Write(savedIndex);
                owned.Flush(flushToDisk: true);
            }
            catch (Exception ex) when (ex is PublishingBlock or IOException or UnauthorizedAccessException)
            {
                // CreateNew succeeded and no installation has been attempted.
                // Never clear a lock acquired by anyone else or guess after a
                // failed replace. Windows needs our OS handle closed to unlink;
                // closing it does not release the conventional Git lock name.
                try
                {
                    if (OperatingSystem.IsWindows()) owned.Dispose();
                    RequireOrdinaryIndexPath(lockPath);
                    File.Delete(lockPath);
                }
                catch (Exception release) when (release is PublishingBlock or IOException or UnauthorizedAccessException)
                {
                    throw new PublishingAbandonFailure("Local undo could not finish or safely retire its uninstalled index lock. Preserve Repository/.git/index.lock and Staging/current.json; have the server operator establish lock ownership before resuming.", new AggregateException(ex, release));
                }
                if (ex is PublishingBlock) throw;
                throw new PublishingAbandonFailure("Local undo could not verify or flush the index lockfile. The base index was not installed. Keep the journal and have the server operator verify storage access before resuming local recovery.", ex);
            }

            try
            {
                if (OperatingSystem.IsWindows()) owned.Dispose();
                RequireOrdinaryIndexPath(index);
                RequireOrdinaryIndexPath(lockPath);
                // Same-directory replace with no backup and no cross-volume
                // copy fallback. Never unlink index.lock to make a rename gap.
                File.Replace(lockPath, index, destinationBackupFileName: null);
            }
            catch (Exception ex) when (ex is PublishingBlock or IOException or UnauthorizedAccessException)
            {
                throw new PublishingAbandonFailure("The guarded index replacement could not be verified as finished. Keep the journal and any remaining index.lock; have the server operator verify the live index and lock ownership before continuing local recovery.", ex);
            }
        }
    }

    private static void RequireOrdinaryIndexPath(string path)
    {
        var name = Path.GetFileName(path);
        PublishingStorage.CheckPath(path, "Repository/.git/" + name);
        if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            throw new PublishingBlock($"Repository/.git/{name} is not an ordinary file. Keep it and the journal; have the server operator establish the path's ownership before recovering.");
    }
}
