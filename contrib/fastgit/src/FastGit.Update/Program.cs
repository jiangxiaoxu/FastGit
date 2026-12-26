using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace FastGit.Update;

internal static partial class Program
{
    private static readonly Assembly Image = typeof(Program).Assembly;
    private static readonly string Version = Image.GetName().Version!.ToString(3);
    private static readonly string Title = "FastGit Update " + Version;

    private const string Usage = """
        Usage: fastgit-update [--check|--apply|--recover|--cleanup] [--dir <installation>]
               fastgit-update --apply --dir <installation> --machine --fastgit-usn
               fastgit-update --remove-fastgit-usn
               fastgit-update --verify|--version|--help

        With no arguments, confirm an update to the registered installation.
        --check     Check compatibility and installed files without changing them.
        --apply     Recover any interrupted update, then apply this package.
        --recover   Restore the previous version after an interrupted update.
        --cleanup   Retry removing backups released by old processes.
        --verify    Verify this package without opening an installation.
        --fastgit-usn         Install the optional machine-wide USN helper.
        --remove-fastgit-usn  Disable and remove the USN helper.

        Only registered FastGit installations with a matching Git base qualify.
        Use an elevated terminal for changes to an all-users installation.
        """;

    internal readonly record struct Options(string Action, string? Directory,
        bool? Machine, bool ProvisionUsn = false);

    internal static Options Parse(string[] args)
    {
        if (args is ["--remove-fastgit-usn"]) return new(args[0], null, true);
        if (args is ["--apply", "--dir", var root, "--machine", "--fastgit-usn"] &&
            !string.IsNullOrWhiteSpace(root)) return new(args[0], root, true, true);
        if (args is [] || args[0] is not ("--check" or "--apply" or
            "--recover" or "--cleanup")) throw new ArgumentException(Usage);
        if (args.Length == 1) return new(args[0], null, null);
        if (args is not [_, "--dir", var path, ..] ||
            string.IsNullOrWhiteSpace(path) || args.Length > 4)
            throw new ArgumentException(Usage);
        // Setup has already selected a particular registered scope.
        // Recheck it after elevation, which can change the user hive.
        bool? machine = args.Length == 3 ? null : args[3] switch
        {
            "--machine" => true,
            "--user" => false,
            _ => throw new ArgumentException(Usage)
        };
        return new(args[0], path, machine);
    }

    public static int Main(string[] args)
    {
        bool interactive = args.Length == 0;
        // The elevated child owns the result dialog. A hidden runas console
        // cannot relay rollback instructions or outstanding backups.
        bool dialog = interactive || args is ["--elevated", _];
        try
        {
            if (args is ["--help" or "-h"]) return Print(Usage);
            if (args is ["--version"]) return Print(Title);
            bool verify = args is ["--verify"];
            var options = args is ["--elevated", var root]
                ? new Options("--apply", root, true)
                : interactive || verify ? new Options("--apply", null, null) : Parse(args);
            string Metadata(string key) => Image.GetCustomAttributes<AssemblyMetadataAttribute>()
                .SingleOrDefault(a => a.Key == key)?.Value ??
                throw new InvalidDataException("This build does not contain an update package.");
            string digest = Metadata("PayloadSHA256");
            using var payload = Image.GetManifestResourceStream("FastGit.Payload.zip") ??
                throw new InvalidDataException("The update package is missing.");
            using var package = new UpdatePackage(payload, digest, Version, Metadata("GitForWindowsVersion"));
            if (verify) return Print($"{Title}\nPayload SHA256: {digest}");
            if (options.Action == "--remove-fastgit-usn")
            {
                if (IsUserAnAdmin() == 0)
                    throw new UnauthorizedAccessException("Run setup as administrator to remove the USN helper.");
                string? warning = UsnProvision.Remove();
                Print("FastGit USN helper disabled." + warning);
                return warning == null ? 0 : 1;
            }

            var target = Installation.Locate(options.Directory);
            if (options.Machine != null && target.Machine != options.Machine)
                throw new InvalidOperationException("FastGit installation scope changed.");
            bool elevate = target.Machine && IsUserAnAdmin() == 0;
            if (interactive)
            {
                string question = $"Update the FastGit installation in\n{target.Root}\n" +
                    $"to version {Version}?\n\nExisting commands can finish. " +
                    "Your settings and components will be kept.";
                if (MessageBoxW(0, question, Title, 0x24) != 6) return 0;
                if (elevate) return Elevate(target.Root);
            }
            else if (elevate && options.Action != "--check")
                throw new UnauthorizedAccessException(
                    "Run the updater as administrator for this all-users installation.");

            var result = Run(target, package, options);
            string message = options.Action switch
            {
                "--check" => result.Changed ? $"Ready to update to FastGit {Version}."
                    : $"FastGit {Version} is already installed.",
                "--recover" => result.Changed ? "Restored the previous FastGit version."
                    : "No interrupted update to recover.",
                "--cleanup" => "Finished checking FastGit backups.",
                _ => result.Changed ? $"Updated to FastGit {Version}."
                    : $"FastGit {Version} is already installed."
            };
            message += "\n" + target.Root;
            if (result.DaemonWarning != null) message += "\n" + result.DaemonWarning;
            if (result.PendingCleanup > 0)
                message += $"\n{result.PendingCleanup} old files remain. " +
                    "Retry /HOTUPDATE after the old commands exit, or let the next update retry.";
            if (result.UsnMessage != null) message += "\n" + result.UsnMessage;
            if (dialog) MessageBoxW(0, message, Title, 0x40);
            else Print(message);
            // Setup distinguishes a committed update from a failed transaction.
            return result.UsnRequiredFailed ? 3 : 0;
        }
        catch (Exception e)
        {
            if (dialog) MessageBoxW(0, e.Message, Title, 0x10);
            else Console.Error.WriteLine($"FastGit Update: {e.Message}");
            return e is ArgumentException ? 2 : 1;
        }
    }

    private static int Print(string text)
    {
        Console.WriteLine(text);
        return 0;
    }

    private static int Elevate(string root)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden,
            ArgumentList = { "--elevated", root }
        };
        try
        {
            using var process = Process.Start(start) ??
                throw new IOException("Unable to start the elevated updater.");
            process.WaitForExit();
            return process.ExitCode;
        }
        catch (Win32Exception e) when (e.NativeErrorCode == 1223) { return 1; }
    }

    // Keep the name in sync with RequireIdleFastGit in HotUpdate.iss.
    internal static string SetupMarker(string root)
    {
        // Inno's Uppercase folds ASCII only. Both sides start with
        // the registered InstallPath, even after an explicit --dir.
        var path = Path.TrimEndingDirectorySeparator(root).ToCharArray();
        for (int i = 0; i < path.Length; i++)
            if (path[i] is >= 'a' and <= 'z') path[i] = char.ToUpperInvariant(path[i]);
        return @"Global\FastGit.full-setup." +
            Convert.ToHexString(SHA256.HashData(Encoding.Unicode.GetBytes(path)));
    }

    private static void CheckSetup(string root)
    {
        if (Mutex.TryOpenExisting(SetupMarker(root), out var marker))
        {
            marker.Dispose();
            throw new IOException("FastGit setup or uninstall is in progress.");
        }
    }

    internal static UpdateResult Run(Installation target, UpdatePackage package, Options options)
    {
        string action = options.Action;
        string root = target.Root;
        string state = Path.Combine(root, UpdateJournal.DirectoryName);
        string gate = Path.Combine(state, "lock");
        if (action == "--check")
        {
            CheckSetup(root);
            if (File.Exists(gate)) throw new IOException(
                "Wait for the other update to finish. If it was interrupted, run --recover.");
            if (UpdateTransaction.HasPendingRecovery(root))
                throw new IOException("An interrupted FastGit update needs --recover.");
            return new(package.Plan(target).Files.Length != 0, 0);
        }

        Directory.CreateDirectory(state);
        try
        {
            // Exclusive sharing also permits recovery of an abandoned
            // lock file after an unexpected system shutdown.
            using var lease = new FileStream(gate, FileMode.OpenOrCreate, FileAccess.Write,
                FileShare.None, 1, FileOptions.DeleteOnClose);
            // Setup first holds its marker, then checks for our lock.
            CheckSetup(root);
            if (action == "--recover") return UpdateTransaction.Recover(root, target.SetVersion);
            if (action == "--cleanup") return new(false, UpdateTransaction.Cleanup(root));
            if (action != "--apply") throw new ArgumentException(Usage);
            if (UpdateTransaction.HasPendingRecovery(root))
                UpdateTransaction.Recover(root, target.SetVersion);
            var plan = package.Plan(target);
            var committed = UpdateTransaction.Apply(root, plan, package.Open, target.SetVersion);
            // Keep the installation lock during provisioning. A same-version
            // retry must work even when Apply had no Git files to replace.
            return UsnProvision.AfterCommit(committed, target.Machine, options.ProvisionUsn,
                () => UsnProvision.Publish(target, plan.NewVersion, package, options.ProvisionUsn));
        }
        finally
        {
            // Remove only an empty workspace. Another updater may already
            // own the next lock, or an old process may still map a backup.
            try { Directory.Delete(state); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    [LibraryImport("shell32.dll")]
    private static partial int IsUserAnAdmin();

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int MessageBoxW(nint owner, string text, string caption, uint type);
}
