using System.Security.Cryptography;

namespace FastGit;

internal readonly record struct Stamp(long Length, DateTime Modified, DateTime Created)
{
    public static Stamp Read(string path)
    {
        var file = new FileInfo(path);
        return file.Exists ? new(file.Length, file.LastWriteTimeUtc, file.CreationTimeUtc) : default;
    }
}

internal sealed class RepositoryLayout
{
    private readonly Dictionary<string, string> config = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Stamp> inputs = new(StringComparer.OrdinalIgnoreCase);
    private readonly string? head;
    private readonly byte[]? rules;
    public bool RefDependentConfig { get; private set; }
    public string Root { get; }
    public string GitDir { get; }
    public string CommonDir { get; }
    public string IndexPath { get; }
    public int HashLength { get; }
    public bool QuotePath => Flag("core.quotepath", true);
    public bool TrustCTime => Flag("core.trustctime", true);
    public bool RawText => !Flag("core.autocrlf", false);
    public bool SimpleStat => !Flag("core.filemode", true) && !Flag("core.ignorestat", false) &&
        !Flag("core.sparsecheckout", false) && Get("core.checkstat", "default") == "default" &&
        Get("core.fsmonitor", "false") is "true" or "false";
    public string Untracked => Get("status.showuntrackedfiles", "normal") switch
    {
        "normal" or "true" => "normal",
        "no" or "false" => "no",
        "all" => "all",
        _ => throw new NotSupportedException("unknown status.showUntrackedFiles")
    };
    public bool CanRender => !Flag("status.branch", false) && !Flag("status.showstash", false)
        && Get("color.status", Get("color.ui", "auto")) is not ("always" or "true");
    public bool AutoColor => Get("color.status", Get("color.ui", "auto")) == "auto";
    public bool HasPager => config.ContainsKey("pager.status") || config.ContainsKey("pager.ls-files");
    public bool CanWrite { get; }
    public bool AmbiguousFilters => config.Keys.Any(k => k.StartsWith("filter.unset.", StringComparison.OrdinalIgnoreCase)
        || k.StartsWith("filter.unspecified.", StringComparison.OrdinalIgnoreCase));
    public bool NeedsExactEnvironment { get; private set; }
    public bool MonitorConfigured => Get("core.fsmonitor", "false") is not ("false" or "no" or "0" or "off");
    public bool HasChanged => inputs.Any(x => Stamp.Read(x.Key) != x.Value);

    private string Get(string key, string fallback) => config.GetValueOrDefault(key, fallback).ToLowerInvariant();
    private bool Flag(string key, bool fallback) => Get(key, fallback ? "true" : "false") switch
    {
        "false" or "off" or "no" or "0" or "" => false,
        "true" or "on" or "yes" or "1" => true,
        _ => throw new NotSupportedException($"unsupported configuration: {key}")
    };

    public RepositoryLayout(string root, Git git)
    {
        Root = root;
        var layout = git.Read("rev-parse", "--path-format=absolute", "--show-toplevel", "--git-dir",
            "--git-common-dir", "--git-path", "index", "--show-object-format",
            "--git-path", "hooks/post-index-change", "--verify", "--quiet",
            "HEAD");
        string[] paths = layout.Utf8.TrimEnd('\n').Split('\n');
        if (layout.Error.Length > 0 ||
            (layout.Code, paths.Length) is not ((0, 7) or (1, 6)) ||
            !Path.GetFullPath(paths[0]).Equals(root, StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException("Git did not confirm the worktree root.");
        head = layout.Code == 0 ? paths[6] : null;
        GitDir = Path.GetFullPath(paths[1]);
        CommonDir = Path.GetFullPath(paths[2]);
        IndexPath = Path.GetFullPath(paths[3]);
        HashLength = paths[4] switch { "sha1" => 20, "sha256" => 32, _ => throw new NotSupportedException("unknown object format") };
        string hook = Path.GetFullPath(paths[5]);
        Observe(hook);
        Observe(Path.Combine(Root, ".git"));
        Observe(Path.Combine(CommonDir, "config"));
        Observe(Path.Combine(GitDir, "config.worktree"));
        Observe(Path.Combine(CommonDir, "info", "attributes"));
        Observe(Path.Combine(CommonDir, "info", "exclude"));
        ReadConfig(git);
        if (Flag("core.sparsecheckout", false) || config.ContainsKey("extensions.refstorage") &&
            Get("extensions.refstorage", "files") != "files")
            throw new NotSupportedException("nonstandard worktree or ref storage");
        CanWrite = SimpleStat && !File.Exists(hook) && !Flag("core.lockfilepid", false) &&
            !config.Keys.Any(k => k.StartsWith("hook.", StringComparison.OrdinalIgnoreCase)) &&
            !Flag("core.splitindex", false) && !config.ContainsKey("core.sharedrepository");

        string driveHome = Environment.GetEnvironmentVariable("HOMEDRIVE") + Environment.GetEnvironmentVariable("HOMEPATH");
        string home = Environment.GetEnvironmentVariable("HOME") ??
            (Directory.Exists(driveHome) ? driveHome : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        string xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") ?? Path.Combine(home, ".config");
        Observe(Path.Combine(home, ".gitconfig"));
        Observe(Path.Combine(xdg, "git", "config"));
        Observe(Environment.GetEnvironmentVariable("GIT_CONFIG_GLOBAL"));
        Observe(Environment.GetEnvironmentVariable("GIT_CONFIG_SYSTEM"));
        Observe(Path.Combine(Path.GetDirectoryName(Git.Executable)!, "..", "etc", "gitconfig"));
        Observe(Resolve(config.GetValueOrDefault("core.excludesfile", Path.Combine(xdg, "git", "ignore"))));
        Observe(Resolve(config.GetValueOrDefault("core.attributesfile", Path.Combine(xdg, "git", "attributes"))));
        Observe(Path.Combine(Path.GetDirectoryName(Git.Executable)!, "..", "etc", "gitattributes"));

        if (head != null && !NeedsExactEnvironment) rules = RuleSignature();

        string Resolve(string path) => path.StartsWith("~/", StringComparison.Ordinal)
            ? Path.Combine(home, path[2..]) : path;
    }

    // Global rules and a linked worktree's current branch can live
    // outside the volume covered by the worktree journal. Recheck them
    // only at the renewal boundary. Keep no configuration file contents.
    public bool ConfirmQuietBaseline(Git git)
    {
        if (rules == null || RuleSignature() is not { } current ||
            !rules.AsSpan().SequenceEqual(current)) return false;
        var commit = git.Read("rev-parse", "--verify", "--quiet", "HEAD");
        return commit.Code == 0 && commit.Error.Length == 0 &&
            commit.Utf8.TrimEnd('\n') == head;
    }

    private byte[]? RuleSignature()
    {
        try
        {
            using var hash = IncrementalHash.CreateHash(
                HashAlgorithmName.SHA256);
            long remaining = 4 * 1024 * 1024;
            foreach (var (path, stamp) in inputs)
            {
                if (stamp == default) continue;
                if (stamp.Length > remaining) return null;
                using var file = new FileStream(path, FileMode.Open,
                    FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (file.Length != stamp.Length) return null;
                hash.AppendData(SHA256.HashData(file));
                remaining -= stamp.Length;
            }
            return hash.GetHashAndReset();
        }
        catch (Exception e) when (e is IOException or
            UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    private void Observe(string? path)
    {
        if (string.IsNullOrEmpty(path)) return;
        string full = Path.GetFullPath(path, Root);
        inputs.TryAdd(full, Stamp.Read(full));
    }

    private void ReadConfig(Git git)
    {
        // 只读取会影响本工具行为的配置, 不收集其他配置的值.
        var result = git.Read("config", "--null", "--show-origin", "--get-regexp",
            @"^(attr\.tree$|" +
            @"core\.(quotepath|filemode|checkstat|trustctime|ignorestat|" +
            @"autocrlf|fsmonitor|sparsecheckout|attributesfile|excludesfile|" +
            @"lockfilepid|sharedrepository|splitindex)|color\.(ui|status)|" +
            @"filter\..*\.(clean|process)|status\.|extensions\.|hook\.|" +
            @"include(if)?\.|pager\.(status|ls-files))");
        if (result.Code is not (0 or 1) || result.Error.Length > 0)
            throw new NotSupportedException("cannot resolve Git configuration");
        string[] fields = result.Utf8.Split('\0');
        for (int i = 0; i < fields.Length - 1; i += 2)
        {
            if (!fields[i].StartsWith("file:", StringComparison.Ordinal))
                throw new NotSupportedException("non-file Git configuration");
            string origin = fields[i][5..];
            Observe(origin);
            string[] parts = fields[i + 1].Split('\n', 2);
            string value = parts.Length == 2 ? parts[1] : "true";
            if (parts[0].StartsWith("include", StringComparison.OrdinalIgnoreCase))
            {
                if (parts[0].StartsWith("includeif.onbranch:",
                    StringComparison.OrdinalIgnoreCase))
                    RefDependentConfig = true;
                if (value.StartsWith('~') || value.StartsWith('%'))
                    throw new NotSupportedException("expanded config include");
                Observe(Path.GetFullPath(value, Path.GetDirectoryName(Path.GetFullPath(origin, Root))!));
            }
            string key = parts[0].ToLowerInvariant();
            if ((key.StartsWith("filter.", StringComparison.Ordinal) &&
                    (key, value) is not (("filter.lfs.clean", "git-lfs clean -- %f") or
                        ("filter.lfs.process", "git-lfs filter-process"))) ||
                (key == "core.fsmonitor" && value is not ("true" or "false")))
                NeedsExactEnvironment = true;
            if (key == "attr.tree") RefDependentConfig = true;
            config[key] = value;
        }
    }
}
