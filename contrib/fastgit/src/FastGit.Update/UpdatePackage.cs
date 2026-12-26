using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace FastGit.Update;

internal sealed class UpdatePackage : IDisposable
{
    private const string Git = "ucrt64/bin/git.exe";
    private const string Client = "ucrt64/bin/fastgit-client.dll";
    internal const string Daemon = "ucrt64/libexec/fastgit/fastgit-daemon.exe";
    private const string Lfs = "ucrt64/bin/git-lfs.exe";
    private const string Build = "ucrt64/libexec/fastgit/fastgit-daemon.build";
    private const string Guide = "ucrt64/bin/git-update-git-for-windows";
    private const string Core = "ucrt64/libexec/git-core/";
    private const string Share = "usr/share/fastgit/";

    // Fingerprint order is shared with Build-Runtime.ps1. Only these
    // fixed entries can be installed. Publish the daemon key last.
    private static readonly string[] Components = [Git, Client, Daemon, Lfs];
    private static readonly string[] Entries =
    [
        .. Components, Core + "git-merge-one-file",
        Guide, Core + "git-update", Core + "git-update-git-for-windows",
        Share + "README.md", Share + "COPYING", Share + "source.zip",
        Share + "dotnet/LICENSE.TXT", Share + "dotnet/THIRD-PARTY-NOTICES.TXT",
        Share + "lfs/LICENSE.md", Share + "lfs/git-lfs-vendor-v3.8.1.tar.gz",
        "ReleaseNotes.html", Build
    ];

    // Inno installs a second real Git binary, then creates four hard links.
    private static readonly (string Path, string Entry, bool Link)[] Aliases =
    [
        (Core + "git.exe", Git, false),
        ("ucrt64/bin/git-upload-archive.exe", Git, true),
        ("ucrt64/bin/git-upload-pack.exe", Git, true),
        ("ucrt64/bin/git-receive-pack.exe", Git, true),
        (Core + "fastgit-client.dll", Client, true)
    ];

    internal static bool IsTargetPath(string relativePath) =>
        Entries.Contains(relativePath) || Aliases.Any(alias => alias.Path == relativePath);

    private readonly ZipArchive archive;
    private readonly Dictionary<string, string> hashes = new(StringComparer.Ordinal);
    private readonly string target;

    internal UpdatePackage(Stream payload, string expectedHash, string targetVersion,
        string gitVersion)
    {
        try
        {
            if (!Installation.IsVersion(targetVersion) || gitVersion != Installation.GitVersion)
                throw new InvalidDataException("Unsupported FastGit update version.");
            target = targetVersion;
            payload.Position = 0;
            if (!string.Equals(Hash(payload), expectedHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Invalid FastGit update payload SHA-256.");
            payload.Position = 0;
            archive = new ZipArchive(payload, ZipArchiveMode.Read);
            if (archive.Entries.Count != Entries.Length)
                throw new InvalidDataException("Unexpected FastGit update payload entries.");
            foreach (var item in archive.Entries)
            {
                if (!Entries.Contains(item.FullName) || hashes.ContainsKey(item.FullName))
                    throw new InvalidDataException("Unexpected or duplicate FastGit update entry.");
                using var stream = item.Open();
                hashes.Add(item.FullName, Digest(stream, item.Length, item.FullName, target));
            }
            CheckFingerprint(hashes);
        }
        catch
        {
            archive?.Dispose();
            payload.Dispose();
            throw;
        }
    }

    public void Dispose() => archive.Dispose();

    internal string DaemonHash => hashes[Daemon];

    internal Stream Open(string entry) =>
        archive.GetEntry(entry)?.Open() ?? throw new InvalidDataException("Missing FastGit update entry.");

    private static string Hash(Stream stream) => Convert.ToHexString(SHA256.HashData(stream));

    private static string Digest(Stream stream, long size, string path, string version)
    {
        if (size is <= 0 or >= 100 * 1024 * 1024)
            throw new InvalidDataException($"Invalid file size for {path}.");
        // Git's PE resources identify the upstream base. Its FastGit version
        // is the string printed by help.c. Never run an installed executable.
        if (path != Git && path != Guide) return Hash(stream);
        var bytes = new byte[(int)size];
        stream.ReadExactly(bytes);
        string marker = path == Git ? $" (FastGit {version})" : $"'FastGit {version}'";
        if (bytes.AsSpan().IndexOf(Encoding.ASCII.GetBytes(marker)) < 0)
            throw new InvalidDataException($"Unexpected FastGit version in {path}.");
        return Convert.ToHexString(SHA256.HashData(bytes));
    }

    private static void CheckFingerprint(Dictionary<string, string> digests)
    {
        string expected = string.Join('\n', Components.Select(name => digests[name])) + "\n";
        if (digests[Build] != Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(expected))))
            throw new InvalidDataException("FastGit binaries do not match fastgit-daemon.build.");
        if (digests[Guide] != digests[Core + "git-update"] ||
            digests[Guide] != digests[Core + "git-update-git-for-windows"])
            throw new InvalidDataException("Inconsistent FastGit update commands.");
    }

    // Inno removes the optional LFS binary but retains the full release
    // fingerprint. Only its fourth line lacks a local binary to hash.
    private static string OmittedLfsHash(FileStream manifest)
    {
        const int lineSize = 64 + 1;
        if (manifest.Length != lineSize * Components.Length)
            throw new InvalidDataException("Invalid FastGit release fingerprint.");
        Span<byte> bytes = stackalloc byte[64];
        manifest.Seek(-lineSize, SeekOrigin.End);
        manifest.ReadExactly(bytes);
        manifest.Position = 0;
        string hash = Encoding.ASCII.GetString(bytes);
        if (!hash.All(char.IsAsciiHexDigitUpper))
            throw new InvalidDataException("Invalid Git LFS release fingerprint.");
        return hash;
    }

    internal UpdatePlan Plan(Installation installation) => Plan(installation, BinaryVersion.Read);

    internal UpdatePlan Plan(Installation installation, Func<string, BinaryVersion> readVersion)
    {
        string PathOf(string path) => Path.Combine(installation.Root, path);
        if (!installation.IncludesLfs && (File.Exists(PathOf(Lfs)) ||
            File.Exists(PathOf("cmd/git-lfs.exe")) || File.Exists(PathOf(Core + "git-lfs.exe"))))
            throw new InvalidDataException("Installed Git LFS files do not match the setup options.");
        string previous = InstalledVersion(path => readVersion(PathOf(path)), installation.IncludesLfs);
        installation.CheckVersion(previous);
        if (Version.Parse(previous) > Version.Parse(target))
            throw new InvalidOperationException("FastGit hot updates cannot downgrade an installation.");

        var current = new Dictionary<string, string>(StringComparer.Ordinal);
        var changes = new List<UpdateFile>();
        void Add(string path, string entry, bool link = false)
        {
            using var file = File.Open(PathOf(path), FileMode.Open, FileAccess.Read,
                FileShare.Read | FileShare.Delete);
            if (path == Build && !installation.IncludesLfs)
                current.Add(Lfs, OmittedLfsHash(file));
            string old = Digest(file, file.Length, path, previous);
            current.Add(path, old);
            if (path != entry && (old != current[entry] ||
                Installation.SameFile(PathOf(path), PathOf(entry)) != link))
                throw new InvalidDataException($"Unexpected FastGit copy or hard link at {path}.");
            if (old != hashes[entry])
                changes.Add(new(path, entry, old, hashes[entry], link ? entry : null));
        }

        foreach (string entry in Entries)
            if (entry != Build && (entry != Lfs || installation.IncludesLfs))
                Add(entry, entry);
        foreach (var alias in Aliases)
            Add(alias.Path, alias.Entry, alias.Link);
        Add(Build, Build);
        CheckFingerprint(current);
        if (previous == target && changes.Count != 0)
            throw new InvalidDataException("Installed files differ from this FastGit release. Use full setup.");
        return new(previous, target, changes.ToArray());
    }

    // Build-Update.ps1 verifies the new PE versions before embedding the
    // payload. Check the installed versions without trusting the registry.
    internal readonly record struct BinaryVersion(string? Product, string? ProductVersion, string? FileVersion)
    {
        internal static BinaryVersion Read(string path)
        {
            var info = FileVersionInfo.GetVersionInfo(path);
            return new(info.ProductName, info.ProductVersion, info.FileVersion);
        }
    }

    private static string InstalledVersion(Func<string, BinaryVersion> read, bool includesLfs)
    {
        foreach (string path in new[] { "cmd/git.exe", "bin/git.exe", Git })
        {
            var git = read(path);
            if (git.Product != "Git" || git.ProductVersion != Installation.GitVersion)
                throw new InvalidDataException($"Incompatible Git for Windows base at {path}.");
        }
        if (includesLfs)
        {
            var lfs = read(Lfs);
            if (lfs.Product != "Git Large File Storage (LFS)" || lfs.ProductVersion != "3.8.1")
                throw new InvalidDataException("Incompatible Git LFS version.");
        }
        var client = read(Client);
        var daemon = read(Daemon);
        string? version = daemon.ProductVersion?.Split('+')[0];
        if (version == null || !Installation.IsVersion(version) ||
            daemon.Product != "FastGit" || client.Product != "fastgit-client" ||
            client.ProductVersion != daemon.ProductVersion ||
            daemon.FileVersion != version + ".0" || client.FileVersion != daemon.FileVersion)
            throw new InvalidDataException("Incompatible FastGit daemon or client version.");
        return version;
    }
}
