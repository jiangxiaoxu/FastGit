using System.Buffers;
using System.Text;
using System.Text.Json;

namespace FastGit;

// These explicit comparisons run in the caller's environment. Only
// the foreground Git is allowed to query the worktree data cache.
internal sealed class Inspection(string root)
{
    private readonly Git git = new(root);

    internal static Result Run(Route route) =>
        new Inspection(route.Root).Run(route.Args);

    private Result Run(string[] args)
    {
        if (args is ["check", "--", var file]) return CheckFile(file);
        if (args is ["index", "plan"])
        {
            // diff-files reports possible changes without refreshing the
            // index. Only Git's eventual refresh can decide what to write.
            var candidates = git.Read([.. Git.DiskOptions, "diff-files", "--name-status",
                "--no-renames", "--no-ext-diff", "--no-textconv", "--"]);
            if (candidates.Code != 0) return candidates;
            return new(0, [.. "Git diff-files candidates. No index written.\n"u8,
                .. candidates.Output], candidates.Error);
        }

        var layout = git.Read("rev-parse", "--path-format=absolute",
            "--show-toplevel", "--git-path", "index", "--show-object-format");
        if (Failed(layout) is { } failure) return failure;
        string[] fields = layout.Utf8.TrimEnd('\n').Split('\n');
        if (fields is not [var top, var filePath, "sha1" or "sha256"] ||
            !Path.TrimEndingDirectorySeparator(Path.GetFullPath(top))
                .Equals(root, StringComparison.OrdinalIgnoreCase) ||
            !Path.IsPathFullyQualified(filePath))
            return Result.Failure("Git did not confirm the worktree and index paths.");

        string path = Path.GetFullPath(filePath);
        string hash = fields[2];
        if (args is ["doctor", ..]) return Doctor(path, hash, args.Contains("--json"));

        var before = FileIdentity.VersionAt(path);
        var index = File.Exists(path) ? GitIndex.Read(path, hash == "sha1" ? 20 : 32) : null;
        if (args is ["index", "inspect", ..])
            return index == null ? Result.Failure("there is no index to inspect.") :
                Inspect(path, index, args.Contains("--json"));

        var result = Verify(index, args[0] == "verify", args.Contains("--full"));
        if (before != FileIdentity.VersionAt(path))
            return Result.Failure("the index changed during verification. Try again.");
        return result;
    }

    private Result Doctor(string path, string hash, bool json)
    {
        // In the distribution, Program asks the service for current
        // statistics after the repository check above succeeds.
        if (Git.InstallRoot != null) return Result.Ok([]);
        if (!json)
            return Result.Text($"""
                Git: {Git.Executable}
                Worktree: {root}
                Index: {path}
                Hash: {hash}
                Cache: unavailable with this Git installation.
                """);
        using var output = new MemoryStream();
        using (var writer = new Utf8JsonWriter(output))
        {
            writer.WriteStartObject();
            writer.WriteBoolean("running", false);
            writer.WriteString("clientVersion", Program.Version);
            writer.WriteNull("daemonVersion");
            writer.WriteString("git", Git.Executable);
            writer.WriteString("root", root);
            writer.WriteString("indexPath", path);
            writer.WriteString("hash", hash);
            writer.WriteEndObject();
        }
        output.WriteByte((byte)'\n');
        return Result.Ok(output.ToArray());
    }

    private static Result Inspect(string path, GitIndex index, bool json)
    {
        var info = new IndexReport(index.Version, index.HashLength == 20 ? "sha1" : "sha256",
            index.ChecksumPresent, index.Entries.Length,
            index.Extensions.Select(e => e.Signature).ToArray());
        if (json) return Result.Text(JsonSerializer.Serialize(info, Reports.Default.IndexReport));
        return Result.Text($"""
            Index: {path}
            Version: {info.Version}
            Entries: {info.Entries}
            Hash: {info.Hash}
            Checksum: {(info.ChecksumPresent ? "verified" : "skipped by Git")}
            Extensions: {string.Join(", ", info.Extensions)}
            """);
    }

    private Result CheckFile(string file)
    {
        string full = Path.GetFullPath(file, root);
        string path = Path.GetRelativePath(root, full).Replace('\\', '/');
        if (path is "." or ".." || path.StartsWith("../", StringComparison.Ordinal) ||
            Path.IsPathRooted(path) || path.Split('/').Contains(".git", StringComparer.OrdinalIgnoreCase) ||
            path.Contains(':'))
            return Result.Failure("specify a single worktree file.", 2);

        var probe = PathProbe.Read(full);
        var entry = git.Read("--literal-pathspecs", "ls-files", "--stage", "--", path);
        if (Failed(entry) is { } entryFailure) return entryFailure;
        string[] args = ["--literal-pathspecs", "status", "--porcelain=v1", "-uall", "--", path];
        var actual = git.ReadWithCache(args);
        if (Failed(actual) is { } actualFailure) return actualFailure;
        var configured = Git.InstallRoot == null ? actual : git.Read(args);
        if (Failed(configured) is { } configFailure) return configFailure;
        var disk = git.Read([.. Git.DiskOptions, .. args]);
        if (Failed(disk) is { } diskFailure) return diskFailure;

        string open = probe.IsDirectory ? "directory" :
            probe.Opened ? $"present ({probe.Bytes} bytes)" : "missing";
        string listing = probe.IsDirectory ? "directory" : probe.Listed ? "present" : "missing";
        bool disagree = (probe.Opened || probe.IsDirectory) != probe.Listed ||
            !actual.Output.AsSpan().SequenceEqual(disk.Output) ||
            !configured.Output.AsSpan().SequenceEqual(disk.Output);
        return Result.Text($"""
            Worktree: {root}
            Path: {GitPath.Quote(path, false)}
            Index: {(entry.Output.Length == 0 ? "not tracked" : entry.Utf8.TrimEnd('\n'))}
            Direct open: {open}
            Directory listing: {listing}
            Git: {Display(actual)}
            Configured Git: {Display(configured)}
            Uncached Git: {Display(disk)}
            Comparison: {(disagree ? "disagreement" : "consistent")}
            """, disagree ? 1 : 0);

        static string Display(Result r) => r.Output.Length == 0 ?
            "(no change reported)" : r.Utf8.TrimEnd('\n');
    }

    private Result Verify(GitIndex? index, bool status, bool full)
    {
        bool matches = false;
        var listing = git.ReadIndex(stream => matches = MatchesIndex(index, stream));
        if (Failed(listing) is { } failure) return failure;
        if (!matches) return Result.Failure("Git index comparison failed.");

        string summary = $"Verified {index?.Entries.Length ?? 0} index entries";
        if (!status) return Result.Text(summary + ".");

        // Keep Git's own quoting for readable discrepancy reports.
        string[] args = ["status", "--porcelain=v2", "--no-show-stash"];
        if (full) args = [.. args, "-uall"];
        var actual = git.ReadWithCache(args);
        if (Failed(actual) is { } actualFailure) return actualFailure;
        var disk = git.Read([.. Git.DiskOptions, .. args]);
        if (Failed(disk) is { } diskFailure) return diskFailure;
        if (!actual.Output.AsSpan().SequenceEqual(disk.Output))
            return Result.Failure("Git status comparison failed." + Differences(disk, actual));

        string note = "";
        if (full && Git.InstallRoot != null)
        {
            var configured = git.Read(args);
            if (Failed(configured) is { } configFailure) return configFailure;
            if (!configured.Output.AsSpan().SequenceEqual(disk.Output))
                note = "\nWarning: configured Git status disagrees with the disk check." +
                    Differences(disk, configured);
        }
        return Result.Text(summary + $" and {(full ? "all" : "default")} status against uncached Git." + note);
    }

    // Validate the decoded entries independently, including conflict
    // stages and the exact UTF-8 bytes of every NUL-terminated path.
    internal static bool MatchesIndex(GitIndex? index, Stream listing)
    {
        if (index == null) return listing.ReadByte() < 0;
        int end = 7 + index.HashLength * 2;
        Span<byte> oid = stackalloc byte[32];
        byte[] buffer = new byte[2048];
        foreach (ref readonly var entry in index.Entries.AsSpan())
        {
            int pathLength = Encoding.UTF8.GetByteCount(entry.Path);
            int length = end + 3 + pathLength + 1;
            if (length + pathLength > buffer.Length)
                buffer = new byte[length + pathLength];
            var row = buffer.AsSpan(0, length);
            if (listing.ReadAtLeast(row, length, throwOnEndOfStream: false) != length ||
                row[6] != ' ' || row[end] != ' ' || row[end + 1] != '0' + entry.Stage ||
                row[end + 2] != '\t' || row[^1] != 0)
                return false;
            uint mode = 0;
            foreach (byte b in row[..6])
            {
                if (b is < (byte)'0' or > (byte)'7') return false;
                mode = mode * 8 + (uint)(b - '0');
            }
            if (mode != entry.Mode ||
                Convert.FromHexString(row[7..end], oid, out _, out int size) != OperationStatus.Done ||
                !oid[..size].SequenceEqual(index.ObjectId(entry)))
                return false;

            var path = buffer.AsSpan(length, pathLength);
            Encoding.UTF8.GetBytes(entry.Path, path);
            if (!row[(end + 3)..^1].SequenceEqual(path)) return false;
        }
        return listing.ReadByte() < 0;
    }

    private static Result? Failed(Result reply) =>
        reply.Code != 0 ? reply : reply.Error.Length != 0 ? new(1, [], reply.Error) : null;

    private static string Differences(Result disk, Result other)
    {
        var left = disk.Utf8.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var right = other.Utf8.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var lines = left.Except(right).Take(10).Select(x => $"Disk only: {x}")
            .Concat(right.Except(left).Take(10).Select(x => $"Configured Git only: {x}"));
        return "\n" + string.Join('\n', lines);
    }
}
