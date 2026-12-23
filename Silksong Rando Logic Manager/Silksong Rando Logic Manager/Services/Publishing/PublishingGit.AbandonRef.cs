using System.Runtime.InteropServices;
using LibGit2Sharp;

namespace Silksong_Rando_Logic_Manager.Services.Publishing;

internal sealed partial class PublishingGit
{
    // Only this operation needs a caller-supplied expected OID. The managed
    // UpdateTarget API looks up the name again, losing that expected value.
    private sealed class AbandonRef : IDisposable
    {
        private const string Library = "git2-5853918"; // NativeBinaries 2.0.324
        private const uint NoSearchOrDotGit = (1u << 0) | (1u << 3);
        private const int NotFound = -3, Locked = -14, Modified = -15;
        private const string Unavailable = "The server's pinned Git library cannot safely update the expected local branch. Keep the attempt and have the application maintainer verify the shipped native Git library for this platform.";
        private IntPtr library, repository;
        private NativeLifetime? shutdown;
        private NativeFree? freeRepository, freeReference;
        private NativeMatching? match;
        private bool initialized;

        public AbandonRef(Repository guarded)
        {
            try
            {
                library = LoadPinned();
                if (library == IntPtr.Zero) throw new PublishingBlock(Unavailable);
                var init = Export<NativeLifetime>("git_libgit2_init");
                shutdown = Export<NativeLifetime>("git_libgit2_shutdown");
                var open = Export<NativeOpen>("git_repository_open_ext");
                freeRepository = Export<NativeFree>("git_repository_free");
                freeReference = Export<NativeFree>("git_reference_free");
                match = Export<NativeMatching>("git_reference_create_matching");

                // Open() already initialized LibGit2Sharp. Reject another image
                // rather than performing a ref write in an independently loaded
                // library instance. Only release our increment on disposal.
                var count = init();
                initialized = count > 0;
                if (count <= 1) throw new PublishingBlock(Unavailable);

                var path = Path.TrimEndingDirectorySeparator(guarded.Info.Path);
                PublishingStorage.CheckPath(path, "Repository/.git");
                var result = open(out repository, path, NoSearchOrDotGit, IntPtr.Zero);
                if (result != 0)
                    throw new PublishingAbandonFailure("The pinned Git library could not open the checked local checkout for abandon. Keep the evidence and have the server operator check access to Repository/.git.",
                        new InvalidOperationException($"git_repository_open_ext returned {result}."));
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or PlatformNotSupportedException)
            {
                Dispose();
                throw new PublishingAbandonFailure(Unavailable, ex);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        private T Export<T>(string name) where T : Delegate =>
            NativeLibrary.TryGetExport(library, name, out var address)
                ? Marshal.GetDelegateForFunctionPointer<T>(address)
                : throw new PublishingBlock(Unavailable);

        private static IntPtr LoadPinned()
        {
            // Same image name, public hint and search order as the pinned managed
            // loader, including its portable Linux RID selection. No different
            // library name, transport binding or alternative ref-write mechanism.
            var filename = OperatingSystem.IsWindows() ? Library + ".dll"
                : $"lib{Library}.{(OperatingSystem.IsMacOS() ? "dylib" : "so")}";
            if (GlobalSettings.NativeLibraryPath is { } hint &&
                NativeLibrary.TryLoad(Path.Combine(hint, filename), out var result)) return result;
            if (NativeLibrary.TryLoad(Library, typeof(Repository).Assembly,
                DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.ApplicationDirectory | DllImportSearchPath.SafeDirectories,
                out result)) return result;
            if (OperatingSystem.IsLinux())
            {
                var runtimes = Path.Combine(Path.GetDirectoryName(AppContext.BaseDirectory)!, "runtimes");
                if (Directory.Exists(runtimes))
                    foreach (var runtime in Directory.GetDirectories(runtimes, "*-" + RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()))
                        if (NativeLibrary.TryLoad(Path.Combine(runtime, "native", filename), out result)) return result;
            }
            return IntPtr.Zero;
        }

        public void Restore(string name, string expected, string baseline)
        {
            if (!name.StartsWith("refs/heads/", StringComparison.Ordinal))
                throw new InvalidOperationException("Abandon can only update the guarded local branch ref.");
            var from = MemoryMarshal.Read<NativeOid>(Convert.FromHexString(expected));
            var to = MemoryMarshal.Read<NativeOid>(Convert.FromHexString(baseline));
            var result = match!(out var updated, repository, name, in to, 1, in from, "Abandon pending documentation publication");
            if (updated != IntPtr.Zero) freeReference!(updated);
            if (result is NotFound or Modified)
                throw new PublishingBlock($"The local ref {name} no longer identifies the exact pending commit {expected}; the observed ref was not overwritten. Keep Repository and Staging/current.json so the maintainer can compare the ref with the interrupted undo.");
            if (result == Locked)
                throw new PublishingBlock($"The local ref {name} is locked. Keep Repository and Staging/current.json; have the server operator establish who owns the lock before recovery. Do not delete a lock or retry the push.");
            if (result != 0)
                throw new PublishingAbandonFailure($"Git could not finish the guarded update of local ref {name}. Keep Repository and Staging/current.json; have the server operator verify ref access and the live ref against the interrupted undo.",
                    new InvalidOperationException($"git_reference_create_matching returned {result}."));
        }

        public void Dispose()
        {
            if (repository != IntPtr.Zero) { freeRepository!(repository); repository = IntPtr.Zero; }
            if (initialized) { shutdown!(); initialized = false; }
            if (library != IntPtr.Zero) { NativeLibrary.Free(library); library = IntPtr.Zero; }
        }

        // The pin uses the same SHA-1 ABI as LibGit2Sharp's GitOid: 20 raw
        // consecutive bytes, not a hex string or a typed experimental OID.
        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        private readonly record struct NativeOid(uint A, uint B, uint C, uint D, uint E);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NativeLifetime();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NativeOpen(out IntPtr repository, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint flags, IntPtr ceiling);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void NativeFree(IntPtr handle);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NativeMatching(out IntPtr updated, IntPtr repository, [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
            in NativeOid target, int force, in NativeOid expected, [MarshalAs(UnmanagedType.LPUTF8Str)] string logMessage);
    }
}
