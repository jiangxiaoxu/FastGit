using System.ComponentModel;

namespace FastGit;

internal static class Program
{
    public static int Main(string[] args)
    {
        try
        {
            if (args is ["self", "__serve", var root] && Path.IsPathFullyQualified(root))
                return Service.Run(root);
            if (args is ["help", "self"]) args = ["self", "--help"];
            if (args is ["--help"] or ["-h"] or ["help"] || args.Length == 0)
                return Print(Help.Overview());

            var route = Route.Parse(args, !Console.IsOutputRedirected);
            if (route.Operation == Operation.Self)
            {
                if (Help.Local(route) is { } local) return Print(local);
                if (!route.Passive && !Route.IsRoot(route.Root))
                    return Print(Result.Failure("run self commands at the worktree root or use -C <root>."));
                if (Route.HasContextOverrides())
                    return Print(Result.Failure("custom Git environment detected. Use a standard worktree environment for self commands."));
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
                if (IndexLock.Before(route) is { } result) return Print(result);
                if (route.Operation == Operation.Forward) return Git.Forward(args);
                exit = Service.Call(route);
            } while (exit == Service.WaitForIndex);
            if (exit.HasValue) return exit.Value;
            if (route.Operation == Operation.Self)
                return Print(Result.Failure("the service could not handle this request. Check 'fastgit self doctor'."));
            // 慢查询期间可能出现新的外部写者. 只在原生命令启动前等待.
            return IndexLock.Before(route) is { } gate ? Print(gate) : Git.Forward(args);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception
            or InvalidDataException or NotSupportedException or ArgumentException or TimeoutException)
        {
            return Print(Result.Failure(error.Message, 128));
        }
    }

    internal static int Print(Result result)
    {
        if (result.Output.Length != 0) Console.OpenStandardOutput().Write(result.Output);
        if (result.Error.Length != 0) Console.OpenStandardError().Write(result.Error);
        return result.Code;
    }
}
