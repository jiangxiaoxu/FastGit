#if FASTGIT_CLIENT
using System.Runtime.InteropServices;
using System.Text;

namespace FastGit;

// Only management and candidate index writers pass argv across the ABI.
internal static unsafe partial class NativeClient
{
    private static (string Command, bool Hints)? prepared;
    private static string? publication, writerRoot;
    private static IndexLock.NativeIndex? writerIndex;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    private static string Argument(byte* value) =>
        Utf8.GetString(MemoryMarshal.CreateReadOnlySpanFromNullTerminated(value));

    // These switches are left on Git's argv. None can select a different
    // repository, worktree or index. They never enter the read cache.
    private static bool WriterConfig(string option) =>
        option.Split('=', 2)[0].ToLowerInvariant() is
            "user.name" or "user.email" or "user.useconfigonly" or
            "credential.helper" or "core.editor" or "sequence.editor" or
            "core.commentchar" or "core.commentstring" or
            "rebase.abbreviatecommands" or "commit.gpgsign" or
            "core.hookspath" or "core.fsmonitor" or "core.fscache" or
            "core.untrackedcache" or "core.quotepath" or
            "safe.directory" or "safe.barerepository";

    [UnmanagedCallersOnly(EntryPoint = "fastgit_prepare_v3")]
    public static int Prepare(char* dllPath, int globalCount, byte** globals,
        int count, byte** command)
    {
        try
        {
            string dir = Path.GetDirectoryName(new string(dllPath))!;
            Git.InstallRoot = Path.GetFullPath(@"..\..", dir);
            // The updater replaces individual images and publishes the
            // build fingerprint last. Do not start IPC on a mixed build.
            if (File.Exists(Path.Combine(Git.InstallRoot, ".fastgit-update", "pending")) ||
                !File.Exists(Git.ServiceExecutable) || !File.Exists(Git.Executable) ||
                !File.Exists(Git.BuildFile)) return 0;

            // Snapshot the caller before setup_path and repository discovery.
            // Git keeps its own environment and consumes all read options.
            var env = Git.CallerEnvironment;
            env.Remove("GIT_CONFIG_PARAMETERS");
            if (count == 0)
            {
                env.Remove("GIT_LITERAL_PATHSPECS");
                env.Remove("GIT_NO_REPLACE_OBJECTS");
                return 1;
            }

            string name = Argument(command[0]);
            bool management = name == "fastgit";
            for (int i = 0; i < globalCount; i++)
            {
                switch (Argument(globals[i]))
                {
                    case "-C": i++; break; // Git already changed directory.
                    case "-P" or "--no-pager" or "--no-optional-locks": break;
                    case "-c" when !management && i + 1 < globalCount:
                        if (!WriterConfig(Argument(globals[++i]))) return 0;
                        break;
                    default: return 0;
                }
            }
            if (!management && Route.ContextBlocker(true) != null) return 0;

            // These builtins call BeforeWrite only when Git needs the
            // index lock. Leave their options and input entirely to Git.
            if (IndexLock.NativeIndex.EarlyLock(name) ||
                name is "commit" or "restore" or "checkout" or "apply" or "am" or "rebase")
            {
                prepared = (name, true);
                return 2;
            }
            var args = new string[count - 1];
            for (int i = 1; i < count; i++) args[i - 1] = Argument(command[i]);
            if (management)
            {
                var route = new Route(Environment.CurrentDirectory, args);
                // Once management starts, even a failed request is final.
                try { return 256 + Program.Manage(route); }
                catch (Exception error) { return 256 + Failure(error); }
            }

            if (!IndexLock.MayWrite(name, args)) return 0;
            // Explicit bitmap edits must preserve flags on other paths.
            bool bitmap = name == "update-index" && IndexLock.EditsMonitorFlags(args);
            prepared = (name, !bitmap);
            return 2;
        }
        catch (Exception) { return 0; } // Git has not started a writer yet.
    }

    [UnmanagedCallersOnly(EntryPoint = "fastgit_before_write_v1")]
    public static int BeforeWrite(byte* hints, int capacity, byte* worktree, byte* indexFile)
    {
        if (prepared is not { } request) return -1;
        prepared = null;
        if (worktree == null || indexFile == null) return -1;
        string root, path;
        try
        {
            root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Argument(worktree)));
            path = Path.GetFullPath(Argument(indexFile));
            if (IndexLock.DefaultIndex(root) != path) return -1;
        }
        catch (Exception) { return -1; } // Unknown index. Keep Git's own lock behavior.

        try
        {
            var index = new IndexLock.NativeIndex(path);
            if (index.Check(request.Command) is { } blocked)
            {
                index.LogWait(root, blocked.Code);
                return Program.Print(blocked);
            }
            if (!request.Hints)
            {
                index.LogWait(root);
                return -1;
            }

            writerRoot = root;
            writerIndex = index;
            // Early-lock builtins request hints at the actual index read,
            // after taking their queue turn and consuming any pathspec input.
            if (IndexLock.NativeIndex.EarlyLock(request.Command))
            {
                if (capacity >= 2)
                {
                    hints[0] = (byte)'/';
                    hints[1] = 0;
                }
            }
            else FetchHints(hints, capacity);
            // Both negative results register Published. Only -2 enables
            // writer hints, including an empty list after a later recheck.
            return -2;
        }
        catch (Exception error) { return Failure(error); }
    }

    private static int Failure(Exception error)
    {
        try { return Program.Print(Result.Failure(error.Message, 128)); }
        catch (Exception) { return 128; }
    }

    [UnmanagedCallersOnly(EntryPoint = "fastgit_lock_index_v1")]
    public static int LockIndex(byte* file,
        delegate* unmanaged[Cdecl]<void*, int> attempt, void* data)
    {
        try
        {
            if (writerIndex == null) return -1;
            string path = Path.GetFullPath(Argument(file));
            var result = writerIndex.Acquire(path,
                attempt == null ? null : () => attempt(data));
            writerIndex.TimedOut = result?.Code == 75;
            return result == null ? -1 : Program.Print(result);
        }
        catch (Exception error) { return Failure(error); }
    }

    [UnmanagedCallersOnly(EntryPoint = "fastgit_recheck_v1")]
    public static void Recheck(byte* hints, int capacity) =>
        FetchHints(hints, capacity);

    private static void FetchHints(byte* hints, int capacity)
    {
        publication = null;
        try
        {
            if (capacity < 2 || writerRoot == null || writerIndex == null) return;
            publication = Service.WriterHints(writerRoot, writerIndex.IndexPath,
                new Span<byte>(hints, capacity));
        }
        catch (Exception) { } // Always leave execution to the builtin.
    }

    [UnmanagedCallersOnly(EntryPoint = "fastgit_published_v1")]
    public static void Published()
    {
        try
        {
            if (publication != null &&
                EventWaitHandle.TryOpenExisting(publication, Service.UserScope, out var signal))
                using (signal) signal.Set();
        }
        catch (Exception) { } // A reader always checks the actual index.

        // Run after Git's write and exit handlers. Never delay the
        // queue handoff or change the builtin's output or exit code.
        try
        {
            if (writerRoot != null) writerIndex?.LogWait(writerRoot);
        }
        catch (Exception) { }
    }
}
#endif
