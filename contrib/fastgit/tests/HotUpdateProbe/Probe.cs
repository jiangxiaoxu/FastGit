using FastGit.Update;

// Run only against the fixed child of a New-TestSandbox directory. All
// registration reads and writes stay in this process, including recovery.
internal static class Probe
{
    private sealed class Keys(Dictionary<string, string>? app, bool writable) : Installation.IKeys
    {
        public string? App(string name) => app?.GetValueOrDefault(name);

        public string? Git(string name) => app == null ? null : name switch
        {
            "InstallPath" => app["InstallLocation"],
            "LibexecPath" => Path.Combine(app["InstallLocation"], @"ucrt64\libexec\git-core"),
            "CurrentVersion" => Installation.GitVersion.Replace(".windows.", "."),
            _ => null
        };

        public void SetApp(string name, string value)
        {
            if (!writable || app == null || name is not ("DisplayName" or "DisplayVersion"))
                throw new ArgumentException("Unexpected registration write.");
            app[name] = value;
        }

        public void Dispose() { }
    }

    private static int Main(string[] args)
    {
        string sandbox = Directory.GetCurrentDirectory();
        const string prefix = "FastGit-test-";
        string name = Path.GetFileName(sandbox);
        if (args is not [var action, var payload, var digest, var version, var installed] ||
            !name.StartsWith(prefix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(name[prefix.Length..], "D", out _) ||
            !sandbox.Equals(Path.TrimEndingDirectorySeparator(Path.GetTempPath()),
                StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Expected an isolated hot update test.");

        string root = Path.Combine(sandbox, "Git under test");
        var app = new Dictionary<string, string>
        {
            ["InstallLocation"] = root,
            ["Inno Setup: App Path"] = root,
            ["Publisher"] = "jiangxiaoxu",
            ["DisplayName"] = "FastGit " + installed,
            ["DisplayVersion"] = installed
        };
        Installation.IKeys Open(bool machine, bool writable) =>
            new Keys(machine || installed == "none" ? null : app, writable);

        using var package = new UpdatePackage(File.OpenRead(payload), digest,
            version, Installation.GitVersion);
        Installation target;
        UpdateResult result;
        try
        {
            target = Installation.Locate(root, Open);
            if (action == "--interrupt")
            {
                // Stop after publishing the binaries but before publishing
                // the daemon fingerprint. A fresh process must undo this.
                var plan = package.Plan(target);
                if (plan.Files.Length < 2 ||
                    !plan.Files[^1].Path.EndsWith(".build", StringComparison.Ordinal))
                    throw new ArgumentException("Expected a new build and a final fingerprint.");
                var journal = UpdateTransaction.Prepare(root, plan, package.Open);
                foreach (var slot in journal.Files[..^1]) UpdateTransaction.Publish(slot);
                return 0;
            }
            result = FastGit.Update.Program.Run(target, package, action);
        }
        catch (Exception error) when (error is IOException or InvalidDataException
            or InvalidOperationException or UnauthorizedAccessException)
        {
            if (app["DisplayVersion"] != installed || app["DisplayName"] != "FastGit " + installed)
                throw new Exception("Failed update changed registration.", error);
            Console.Error.WriteLine(error.Message);
            return 1;
        }

        target.CheckVersion(action == "--apply" ? version : installed);
        if (action is "--apply" or "--check" && result.Changed != (version != installed))
            throw new Exception("Unexpected change result.");
        if (action == "--apply" && result.Changed && package.Plan(target).Files.Length != 0)
            throw new Exception("The new installation still needs an update.");
        Console.WriteLine($"Probe: changed={result.Changed} pending={result.PendingCleanup}");
        return 0;
    }
}
