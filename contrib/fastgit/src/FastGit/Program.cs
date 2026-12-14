using System.ComponentModel;

namespace FastGit;

internal static class Program
{
    internal static string Version => typeof(Program).Assembly.GetName().Version!.ToString(3);

    public static int Main(string[] args)
    {
        try
        {
            if (args is ["self", "__serve", var root, var bundle] &&
                Path.IsPathFullyQualified(root) && Path.IsPathFullyQualified(bundle))
            {
                Git.InstallRoot = bundle;
                return Service.Run(root);
            }
            if (args is ["self", "__serve", var standalone] && Path.IsPathFullyQualified(standalone))
                return Service.Run(standalone);

            // In the portable build, enter the same Git for Windows launcher
            // as "git" so that either spelling sees the same PATH and HOME.
            string parent = Path.GetFullPath(@"..\..\..",
                AppContext.BaseDirectory);
            if (File.Exists(Path.Combine(parent, "ucrt64", "bin", "fastgit-client.dll")) &&
                File.Exists(Path.Combine(parent, "cmd", "git.exe")))
                Git.InstallRoot = parent;
            else
                CpuAffinity.ConfigureStandalone();
            if (Environment.GetEnvironmentVariable("FASTGIT_BYPASS") is { Length: > 0 })
                return Git.Forward(args);
            if (args is ["help", "self"]) args = ["self", "--help"];
            if (args is ["--help"] or ["-h"] or ["help"] || args.Length == 0)
                return Print(Help.Overview());

            var route = Route.Parse(args, !Console.IsOutputRedirected);
            if (Git.InstallRoot != null)
            {
                if (route.Operation != Operation.Self) return Git.Forward(args);
                if (Help.Local(route) is { } local) return Print(local);
                // Passive operations also work after the root was moved.
                if (!route.Passive)
                    return Git.Forward(["-C", route.Root, "fastgit", .. route.Args]);
            }
            return TryRun(route) ?? Git.Forward(args);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception
            or InvalidDataException or NotSupportedException or ArgumentException or TimeoutException)
        {
            return Print(Result.Failure(error.Message, 128));
        }
    }

    // Null is the only permission to continue with Git's original builtin.
    // A failed reply after a possible index write must never run it again.
    internal static int? TryRun(Route route, IndexLock.NativeIndex? nativeIndex = null)
    {
        if (route.Operation == Operation.Self)
        {
            if (Help.Local(route) is { } local) return Print(local);
            if (!route.Passive && !Route.IsRoot(route.Root))
                return Print(Result.Failure($"run '{Help.Command}' at " +
                    "the worktree root or use -C <root>."));
            // Passive commands address only the service at the explicit
            // root. They never open an alternate index or start a daemon.
            if (!route.Passive && Route.ContextBlocker() is { } key)
                return Print(Result.Failure($"custom Git environment ({key}) " +
                    "detected. Use a standard worktree environment."));
            if (route.Args is ["restart"])
            {
                int? stopped = Service.Call(route with { Args = ["stop"] });
                if (stopped != 0) return Print(Result.Failure("could not stop service."));
                route = route with { Args = ["start"] };
            }
        }

        int? exit;
        do
        {
            if (IndexLock.Before(route, nativeIndex) is { } result)
                return Print(result);
            if (route.Operation == Operation.Forward) return null;
            exit = Service.Call(route);
        } while (exit == Service.WaitForIndex);
        if (exit.HasValue) return exit.Value;
        if (route.Operation == Operation.Self)
            return Print(Result.Failure("the service declined this request. " +
                $"Check '{Help.Command} doctor'."));
        return IndexLock.Before(route) is { } gate ? Print(gate) : null;
    }

    internal static int Print(Result result)
    {
        if (result.Output.Length != 0) Console.OpenStandardOutput().Write(result.Output);
        if (result.Error.Length != 0) Console.OpenStandardError().Write(result.Error);
        return result.Code;
    }
}
