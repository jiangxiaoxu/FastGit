using System.ComponentModel;

namespace FastGit;

internal static class Program
{
    internal static string Version => typeof(Program).Assembly.GetName().Version!.ToString(3);

    public static int Main(string[] args)
    {
        if (args is ["--flush-volume", ..] &&
            typeof(Program).Assembly.GetName().Name == "fastgit-daemon")
            return VolumeFlush.Run(args);

        try
        {
            if (args is ["self", "__serve", var root, var bundle] &&
                typeof(Program).Assembly.GetName().Name == "fastgit-daemon" &&
                Path.IsPathFullyQualified(root) && Path.IsPathFullyQualified(bundle))
            {
                Git.InstallRoot = bundle;
                return Service.Run(root);
            }

            Git.InstallRoot = Git.BundleRoot(Environment.ProcessPath!);
            if (Git.InstallRoot == null) CpuAffinity.ConfigureStandalone();
            var route = Route.Parse(args);
            if (route == null)
                return Git.Forward(args);

            if (Help.Local(route) is { } local) return Print(local);

            // With a bundled Git, use its own client and update protocol.
            // A stock Git has no "self" or "fastgit" management command.
            Git.InstallRoot ??= Git.BundleRoot(Git.Executable);
            if (Git.InstallRoot != null && Directory.Exists(route.Root) &&
                string.IsNullOrEmpty(Environment.GetEnvironmentVariable("FASTGIT_BYPASS")))
                return Git.Forward(["-C", route.Root, "fastgit", .. route.Args]);
            return RunManagement(route);
        }
        catch (Exception error) when (IsCommandError(error))
        {
            return Print(Result.Failure(error.Message, 128));
        }
    }

    private static bool IsCommandError(Exception error) => error is IOException or
        UnauthorizedAccessException or Win32Exception or InvalidDataException or
        NotSupportedException or ArgumentException or TimeoutException;

    // Called in-process for "git fastgit" before Git changes the cwd.
    internal static int Manage(Route route)
    {
        try
        {
            return Help.Local(route) is { } local ? Print(local) : RunManagement(route);
        }
        catch (Exception error) when (IsCommandError(error))
        {
            return Print(Result.Failure(error.Message, 128));
        }
    }

    private static int RunManagement(Route route)
    {
        if (route.Passive)
        {
            if (Git.InstallRoot != null) return Call(route);
            return Print(route.Args is ["stop"] ? Result.Text("FastGit is stopped.") :
                StatsDisplay.Stopped(route.Args.Contains("--json")));
        }

        if (!Route.IsRoot(route.Root))
            return Print(Result.Failure($"run '{Help.Command}' at the worktree root or use -C <root>."));
        if (Route.ContextBlocker() is { } key)
            return Print(Result.Failure($"custom Git environment ({key}) detected. Use a standard worktree environment."));
        if (IndexLock.Before(route) is { } result) return Print(result);

        if (route.Args is ["snapshot"]) return new Git(route.Root).Snapshot(discard: false);
        if (route.Args is ["index" or "check" or "verify", ..])
            return Print(Inspection.Run(route));

        if (Git.InstallRoot != null &&
            !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("FASTGIT_BYPASS")))
            return Print(Result.Failure("cache management is disabled by FASTGIT_BYPASS."));
        if (route.Args is ["doctor", ..])
        {
            var report = Inspection.Run(route);
            if (report.Code != 0 || Git.InstallRoot == null) return Print(report);
            return Call(route);
        }

        if (Git.InstallRoot == null)
            return Print(Result.Failure("the cache service requires a FastGit-enabled Git for Windows installation."));
        if (route.Args is ["restart"])
        {
            int stop = Call(route with { Args = ["stop"] });
            return stop == 0 ? Call(route with { Args = ["start"] }) : stop;
        }
        if (route.Args is ["cache", "rebuild"])
        {
            int clear = Call(route with { Args = ["cache", "invalidate"] });
            if (clear != 0) return clear;
            int code = new Git(route.Root).Snapshot(discard: true);
            return code == 0 ? Print(Result.Text("Read-only Git status completed.")) : code;
        }
        return Call(route);
    }

    private static int Call(Route route) =>
        Service.Call(route) ?? Print(Result.Failure("the cache service declined this request."));

    internal static int Print(Result result)
    {
        if (result.Output.Length != 0) Console.OpenStandardOutput().Write(result.Output);
        if (result.Error.Length != 0) Console.OpenStandardError().Write(result.Error);
        return result.Code;
    }
}
