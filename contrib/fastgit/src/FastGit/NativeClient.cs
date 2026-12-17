#if FASTGIT_CLIENT
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace FastGit;

// Loaded by Git itself. Preserve Git's UTF-8 argv before parse_options
// consumes it, then commit to a request only after repository setup.
internal static unsafe class NativeClient
{
    private static (Route Route, bool Writer)? prepared;
    private static (List<string> Args, int FirstOption, string Cwd, bool Terminal)? statusInput;
    private static string? publication, writerRoot;
    private static IndexLock.NativeIndex? writerIndex;
    private static string? statusRoot;
    private static byte* statusWorktree, statusIndex;
    private static long statusStart, nativeStart;
    private static bool declined;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    private static string Argument(byte* value) =>
        Utf8.GetString(MemoryMarshal.CreateReadOnlySpanFromNullTerminated(value));

    // These switches are left on Git's argv. None can select a different
    // repository, worktree or index. They never enter the read cache.
    private static bool WriterConfig(string option) =>
        option.Split('=', 2)[0].ToLowerInvariant() is
            "user.name" or "user.email" or "user.useconfigonly" or
            "core.editor" or "sequence.editor" or "commit.gpgsign" or
            "core.hookspath" or "core.fsmonitor" or "core.fscache" or
            "core.untrackedcache" or "core.quotepath" or
            "safe.directory" or "safe.barerepository";

    [UnmanagedCallersOnly(EntryPoint = "fastgit_prepare_v2")]
    public static int Prepare(char* dllPath, int globalCount, byte** globals,
        int count, byte** command, int terminal)
    {
        try
        {
            if (count < 1) return 0;
            string dir = Path.GetDirectoryName(new string(dllPath))!;
            Git.InstallRoot = Path.GetFullPath(@"..\..", dir);
            // The updater replaces individual images and publishes the
            // build fingerprint last. Do not start IPC on a mixed build.
            if (File.Exists(Path.Combine(Git.InstallRoot, ".fastgit-update", "pending")))
                return 0;
            if (!File.Exists(Git.ServiceExecutable) || !File.Exists(Git.Executable) ||
                !File.Exists(Git.BuildFile)) return 0;

            List<string> args = new(globalCount + count);
            bool writerOptions = true;
            bool literal = false, noReplace = false;
            for (int i = 0; i < globalCount; i++)
            {
                switch (Argument(globals[i]))
                {
                    case "-C": i++; break; // handle_options already changed directory
                    case "-P": case "--no-pager": break;
                    case "--no-optional-locks": args.Add("--no-optional-locks"); break;
                    case "--literal-pathspecs":
                        literal = true;
                        args.Add("--literal-pathspecs");
                        break;
                    case "--no-replace-objects":
                        noReplace = true;
                        args.Add("--no-replace-objects");
                        break;
                    case "-c" when i + 1 < globalCount:
                        args.Add("-c");
                        var setting = Argument(globals[++i]);
                        args.Add(setting);
                        writerOptions &= WriterConfig(setting);
                        break;
                    default: return 0;
                }
            }

            // Git already rejected an inherited GIT_CONFIG_PARAMETERS here.
            // Carry this invocation's -c switches with the query, not with
            // the long-lived process. Unknown overrides stay native.
            Git.CallerEnvironment.Remove("GIT_CONFIG_PARAMETERS");
            // handle_options also exported these switches for the builtin.
            // Keep them on the request, out of the daemon's environment.
            if (literal) Git.CallerEnvironment.Remove("GIT_LITERAL_PATHSPECS");
            if (noReplace) Git.CallerEnvironment.Remove("GIT_NO_REPLACE_OBJECTS");
            string name = Argument(command[0]);
            if (name is "show" or "rev-parse" or "cat-file")
                return !args.Contains("-c") && Route.ContextBlocker() == null ? 3 : 0;
            bool management = name == "fastgit";
            if (management && args.Contains("-c")) return 0;
            args.Add(management ? "self" : name);
            for (int i = 1; i < count; i++) args.Add(Argument(command[i]));

            if (name == "status")
            {
                // cmd_status supplies final option values after setup.
                // Preserve globals, the original tail and the caller's cwd.
                statusInput = (args, args.Count - count + 1, Environment.CurrentDirectory, terminal != 0);
                return 1;
            }
            var route = Route.Parse(args.ToArray(), terminal != 0);
            if ((literal || noReplace) && route.Operation != Operation.Files) return 0;
            if (route.Operation == Operation.Forward && !management)
            {
                var native = new Route(Environment.CurrentDirectory,
                    Operation.Forward, args.GetRange(args.Count - count + 1,
                        count - 1).ToArray(), false, terminal != 0, name);
                // checkout-index decides whether to enter this callback
                // after Git has parsed --index, --prefix and --temp.
                if (name == "checkout-index" || IndexLock.MayWrite(native))
                {
                    if (!writerOptions || Route.ContextBlocker(true) != null)
                        return 0;
                    prepared = (native, true);
                    return 2;
                }
            }
            if (route.Operation == Operation.Forward &&
                route.Command.Length == 0) return 0;
            prepared = (route, false);
            return 1;
        }
        catch (Exception)
        {
            // No side effects yet. Git can execute normally.
            return 0;
        }
    }

    // Git has already resolved the repository and any ./ or ../ prefix.
    // Only a positive match may replace the builtin's index read.
    [UnmanagedCallersOnly(EntryPoint = "fastgit_lookup_index_v1")]
    public static int LookupIndex(byte* worktree, byte* indexFile, byte* path,
        int stage, byte* oid, int hashLength)
    {
        try
        {
            if (hashLength is not (20 or 32) || (uint)stage > 3) return 0;
            string root = Path.TrimEndingDirectorySeparator(
                Path.GetFullPath(Argument(worktree)));
            string file = Path.GetFullPath(Argument(indexFile));
            if (IndexLock.DefaultIndex(root) != file) return 0;
            return Service.LookupIndex(root, file, Argument(path), stage,
                new Span<byte>(oid, hashLength));
        }
        catch (Exception) { return 0; }
    }

    // Only decode these borrowed paths when a status sees an actual
    // lock. A mismatch keeps the standalone rev-parse check.
    internal static string? ConfirmStatusIndex(string root)
    {
        if (statusWorktree == null || statusIndex == null) return null;
        try
        {
            string actual = Path.GetFullPath(Argument(statusWorktree));
            if (Path.TrimEndingDirectorySeparator(actual) != root)
                return null;
            string path = Path.GetFullPath(Argument(statusIndex));
            return IndexLock.DefaultIndex(root) == path ? path : null;
        }
        catch (Exception) { return null; }
    }

    // Only pair deferred index checks with Git's matching lock callback.
    [UnmanagedCallersOnly(EntryPoint = "fastgit_execute_v5")]
    public static int Execute(byte* hints, int capacity, byte* worktree,
        byte* indexFile, byte** statusArgs)
    {
        if (statusInput is { } status)
        {
            statusInput = null;
            try
            {
                var args = status.Args;
                if (statusArgs != null)
                {
                    args.RemoveRange(status.FirstOption, args.Count - status.FirstOption);
                    for (int i = 0; statusArgs[i] != null; i++)
                        args.Add(Argument(statusArgs[i]));
                }
                var query = Route.Parse(args.ToArray(), status.Terminal, status.Cwd);
                if (query.Operation == Operation.Forward && (query.Command.Length == 0 ||
                    args.IndexOf("--literal-pathspecs", 0, status.FirstOption) >= 0)) return -1;
                prepared = (query, false);
            }
            catch (Exception) { return -1; }
        }
        if (prepared is not { } request) return -1;
        prepared = null;
        var (route, writer) = request;
        IndexLock.NativeIndex? index = null;
        // Status also supplies borrowed setup paths. Its first unknown
        // global option can be the forward route's command, so only
        // trust the writer classification established during Prepare.
        if (writer || route.FromSubdirectory)
        {
            if (worktree == null || indexFile == null) return -1;
            try
            {
                string root = Path.TrimEndingDirectorySeparator(
                    Path.GetFullPath(Argument(worktree)));
                string path = Path.GetFullPath(Argument(indexFile));
                if (IndexLock.DefaultIndex(root) != path) return -1;
                if (writer) index = new(path);
                route = route with { Root = root };
            }
            catch (Exception) { return -1; }
        }

        if (route.Command == "status")
            statusStart = Stopwatch.GetTimestamp();
        try
        {
            if (route.Operation == Operation.Status && route.OptionalLocks)
            {
                statusWorktree = worktree;
                statusIndex = indexFile;
            }
            if (Program.TryRun(route, index) is { } exit)
            {
                index?.LogWait(route.Root, exit);
                if (statusStart != 0)
                {
                    double elapsed = ActivityEntry.Since(statusStart);
                    if (elapsed >= ActivityEntry.SlowMs)
                        new ActivityEntry("client", "status", elapsed,
                            "slow response").Save(route.Root);
                }
                return exit;
            }
        }
        catch (Exception error)
        {
            // Never let a managed exception escape a native entry point.
            try
            {
                if (statusStart != 0)
                    ActivityEntry.StatusFailure(statusStart, error)
                        .Save(route.Root);
                return Program.Print(Result.Failure(error.Message, 128));
            }
            catch (Exception) { return 128; }
        }
        finally
        {
            statusWorktree = null;
            statusIndex = null;
        }

        if (statusStart != 0)
        {
            statusRoot = route.Root;
            nativeStart = Stopwatch.GetTimestamp();
            declined = route.Operation == Operation.Status;
        }
        if (index != null)
        {
            // Explicit bitmap edits must preserve flags on other paths.
            if (route.Command == "update-index" &&
                route.Args.TakeWhile(arg => arg != "--").Any(arg =>
                    arg is "--fsmonitor-valid" or "--no-fsmonitor-valid"
                        or "--fsmonitor" or "--no-fsmonitor"))
                return -1;
            writerIndex = index;
            writerRoot = route.Root;
            // The early-lock builtins ask immediately before reading
            // the index, after their queue turn and any pathspec input.
            if (IndexLock.NativeIndex.EarlyLock(route.Command))
            {
                if (capacity >= 2)
                {
                    hints[0] = (byte)'/';
                    hints[1] = 0;
                }
            }
            else FetchHints(hints, capacity);
        }
        return -1;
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
        catch (Exception error)
        {
            try { return Program.Print(Result.Failure(error.Message, 128)); }
            catch (Exception) { return 128; }
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "fastgit_recheck_v1")]
    public static void Recheck(byte* hints, int capacity) =>
        FetchHints(hints, capacity);

    private static void FetchHints(byte* hints, int capacity)
    {
        try
        {
            if (capacity < 2 || writerRoot == null) return;
            var signal = Service.WriterHints(writerRoot,
                new Span<byte>(hints, capacity));
            if (signal != null)
                publication = signal;
        }
        catch (Exception) { } // Always leave execution to the builtin.
    }

    [UnmanagedCallersOnly(EntryPoint = "fastgit_published_v1")]
    public static void Published()
    {
        try
        {
            if (publication != null &&
                EventWaitHandle.TryOpenExisting(publication, out var signal))
                using (signal) signal.Set();
        }
        catch (Exception) { } // A reader always checks the actual index.

        // Run after Git's write and exit handlers. Never delay the
        // queue handoff or change the builtin's output or exit code.
        try
        {
            if (writerRoot != null) writerIndex?.LogWait(writerRoot);
            if (statusRoot != null)
                new ActivityEntry("native", "status",
                    ActivityEntry.Since(statusStart),
                    declined ? "service declined or unavailable" :
                    "native route")
                {
                    NativeMs = ActivityEntry.Since(nativeStart)
                }.Save(statusRoot);
        }
        catch (Exception) { }
    }
}
#endif
