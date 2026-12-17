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
    private readonly Dictionary<string, (FileIdentity Id, long ChangeTime)> inputVersions =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<FileIdentity> inputIds = [];
    private readonly HashSet<string> worktreeInputs =
        new(StringComparer.OrdinalIgnoreCase);
    internal List<string> ExcludePaths { get; } = [];
    internal List<string> AttributePaths { get; } = [];
    private readonly MetadataInputs metadata;
    private readonly string? head;
    private readonly byte[]? rules;
    public bool RefDependentConfig { get; private set; }
    public bool HasPromisor { get; private set; }
    public string Root { get; }
    public string GitDir { get; }
    public string CommonDir { get; }
    public string IndexPath { get; }
    public int HashLength { get; }
    public bool QuotePath => Flag("core.quotepath", true);
    public bool TrustCTime => Flag("core.trustctime", true);
    public bool LongPaths => BooleanValue("core.longpaths", false) == true;
    // Both input and true require Git's index-aware CRLF check.
    public bool RawText => Get("core.autocrlf", "false") != "input" &&
        !Flag("core.autocrlf", false);
    public bool SimpleStat { get; }
    private string UntrackedSetting => Get("status.showuntrackedfiles", "normal");
    public bool CanRetainUntrackedCache => !MonitorConfigured && UntrackedSetting == "all";
    public string Untracked => UntrackedSetting switch
    {
        "normal" or "true" => "normal",
        "no" or "false" => "no",
        "all" => "all",
        _ => throw new NotSupportedException("unknown status.showUntrackedFiles")
    };
    private string StatusColor => Get("color.status", Get("color.ui", "auto"));
    public bool CanRender => !Flag("status.branch", false) && !Flag("status.showstash", false)
        && StatusColor != "always";
    public bool AutoColor => StatusColor is "auto" or "true" or "yes" or "on" or "1";
    internal bool HasExternalDiff { get; private set; }
    internal bool HasTextconv { get; private set; }
    public bool HasColumns => config.ContainsKey("column.ui") ||
        config.ContainsKey("column.status");
    public bool HasPager => config.ContainsKey("pager.status") || config.ContainsKey("pager.ls-files");
    internal bool HasSubmoduleSummary => config.ContainsKey("status.submodulesummary");
    public bool CanWrite { get; }
    public bool AmbiguousFilters => config.Keys.Any(k => k.StartsWith("filter.unset.", StringComparison.OrdinalIgnoreCase)
        || k.StartsWith("filter.unspecified.", StringComparison.OrdinalIgnoreCase));
    public bool HasCustomFilters { get; private set; }
    public bool NeedsExactEnvironment { get; }
    public bool StandardLfs => !NeedsExactEnvironment && !HasPromisor &&
        !config.ContainsKey("lfs.storage") &&
        config.GetValueOrDefault("filter.lfs.process") == "git-lfs filter-process";
    internal bool HasAttributeTree => config.ContainsKey("attr.tree");
    internal bool CustomMetadata => NeedsExactEnvironment || HasPromisor ||
        config.ContainsKey("lfs.storage") || HasAttributeTree;
    public bool MonitorConfigured { get; }
    public bool? FsCache => BooleanValue("core.fscache", false);
    public bool HasChanged => inputs.Any(x => Stamp.Read(x.Key) != x.Value) ||
        inputVersions.Any(x => FileIdentity.VersionAt(x.Key) != x.Value);

    internal bool IsInput(FileIdentity id) => inputIds.Contains(id);

    // A new watch cannot explain changes to the old inputs. Require the
    // same resolved layout, rules (including their paths) and options.
    internal bool SameListingInputs(RepositoryLayout previous) =>
        Root == previous.Root && GitDir == previous.GitDir &&
        CommonDir == previous.CommonDir && IndexPath == previous.IndexPath &&
        HashLength == previous.HashLength && QuotePath == previous.QuotePath &&
        head == previous.head && rules != null && previous.rules != null &&
        rules.AsSpan().SequenceEqual(previous.rules) &&
        inputs.SequenceEqual(previous.inputs) &&
        inputVersions.SequenceEqual(previous.inputVersions) &&
        config.SequenceEqual(previous.config) && !HasChanged &&
        RuleSignature() is { } current && rules.AsSpan().SequenceEqual(current);

    // A worktree notification is evidence even if an editor restored
    // the file's size and timestamps. DirectoryWatch uses forward slashes.
    public bool IsGitInput(string path) =>
        worktreeInputs.Contains(path.Replace('\\', '/'));

    internal bool IsMetadataInput(string root, string path, ChangeKind kind) =>
        metadata.Changed(root, path, kind);

    internal bool ContainsMetadataInput(string directory, FileIdentity identity) =>
        metadata.Contains(directory, identity);

    // Check only immediate parents, but account for inputs configured
    // through a different drive letter for the same physical directory.
    internal bool HasInputIn(string directory, FileIdentity identity) =>
        HasInputIn([(directory, identity)]);

    internal bool HasInputIn(ReadOnlySpan<(string Location, FileIdentity Id)> directories) =>
        HasInputIn(inputs.Keys, directories);

    internal static bool HasInputIn(IEnumerable<string> paths,
        ReadOnlySpan<(string Location, FileIdentity Id)> directories)
    {
        // Resolve each spelling once per batch. Distinct spellings can
        // point to distinct physical directories on case-sensitive paths.
        HashSet<string>? seen = directories.Length > 1 ? new(StringComparer.Ordinal) : null;
        foreach (string path in paths)
        {
            string? parent = Path.GetDirectoryName(path);
            if (parent == null || seen?.Add(parent) == false) continue;
            foreach (var directory in directories)
                if (directory.Location.Equals(parent, StringComparison.OrdinalIgnoreCase))
                    return true;
            if (FileIdentity.At(parent) is not { } id) continue;
            foreach (var directory in directories)
                if (directory.Id == id) return true;
        }
        return false;
    }

    // An input may be missing or use a different drive letter. Its nearest
    // existing directory must stay in place throughout the journal check.
    internal HashSet<UInt128>? InputAnchors(ulong volume) =>
        InputAnchors(inputs.Keys, volume);

    internal static HashSet<UInt128>? InputAnchors(IEnumerable<string> paths,
        ulong volume)
    {
        var anchors = new HashSet<UInt128>();
        foreach (string path in paths)
        {
            string? parent = Path.GetDirectoryName(path);
            while (true)
            {
                if (parent == null) return null;
                if (FileIdentity.At(parent) is { } id)
                {
                    if (id.Volume == volume) anchors.Add(id.Id);
                    break;
                }
                parent = Path.GetDirectoryName(parent);
            }
        }
        return anchors;
    }

    // Even an ignored directory can contain a configured rules file,
    // an included config or a linked worktree's Git directory.
    public bool ContainsGitInput(string directory)
    {
        string prefix = directory + Path.DirectorySeparatorChar;
        bool Inside(string path) =>
            path.Equals(directory, StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        return Inside(GitDir) || Inside(CommonDir) || inputs.Keys.Any(Inside);
    }

    private string Get(string key, string fallback) => config.GetValueOrDefault(key, fallback).ToLowerInvariant();
    private bool? BooleanValue(string key, bool fallback) =>
        Get(key, fallback ? "true" : "false") switch
    {
        "false" or "off" or "no" or "0" or "" => false,
        "true" or "on" or "yes" or "1" => true,
        _ => null
    };
    private bool Flag(string key, bool fallback) =>
        BooleanValue(key, fallback) ?? throw new NotSupportedException(
            $"unsupported configuration: {key}");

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
        Observe(Path.Combine(CommonDir, "info", "attributes"), AttributePaths);
        Observe(Path.Combine(CommonDir, "info", "exclude"), ExcludePaths);
        string home = HomeDirectory();
        string? xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        string? appData = Environment.GetEnvironmentVariable("APPDATA");
        string[] Defaults(string name) => DefaultFiles(name, home, xdg, appData);
        if (Environment.GetEnvironmentVariable("GIT_CONFIG_GLOBAL") is { } global)
            Observe(global);
        else
        {
            Observe(Path.Combine(home, ".gitconfig"));
            foreach (string path in Defaults("config")) Observe(path);
        }
        string etc = SystemDirectory(Git.Executable);
        if (SystemEnabled("GIT_CONFIG_NOSYSTEM"))
            Observe(Environment.GetEnvironmentVariable("GIT_CONFIG_SYSTEM") ??
                Path.Combine(etc, "gitconfig"));
        ReadConfig(git, home);
        if (Flag("core.sparsecheckout", false) || config.ContainsKey("extensions.refstorage") &&
            Get("extensions.refstorage", "files") != "files")
            throw new NotSupportedException("nonstandard worktree or ref storage");
        // A non-boolean FSMonitor setting can name an external hook.
        bool? monitor = BooleanValue("core.fsmonitor", false);
        // Our internal core.fsmonitor=false would hide Git's diagnostic
        // for the old boolean when no modern boolean takes precedence.
        if ((!config.ContainsKey("core.fsmonitor") || !monitor.HasValue) &&
            BooleanValue("core.usebuiltinfsmonitor", false) != false)
            throw new NotSupportedException("legacy FSMonitor setting");
        MonitorConfigured = monitor != false;
        NeedsExactEnvironment = HasCustomFilters || !monitor.HasValue;
        SimpleStat = !Flag("core.filemode", true) &&
            !Flag("core.ignorestat", false) && monitor.HasValue &&
            Get("core.checkstat", "default") == "default";
        CanWrite = SimpleStat && !File.Exists(hook) && !Flag("core.lockfilepid", false) &&
            !config.Keys.Any(k => k.StartsWith("hook.", StringComparison.OrdinalIgnoreCase)) &&
            !Flag("core.splitindex", false) && !config.ContainsKey("core.sharedrepository");

        ObserveRules("core.excludesfile", Defaults("ignore"), ExcludePaths);
        ObserveRules("core.attributesfile", Defaults("attributes"), AttributePaths);
        ObserveRules("diff.orderfile", []);
        if (SystemEnabled("GIT_ATTR_NOSYSTEM"))
            Observe(Path.Combine(etc, "gitattributes"), AttributePaths);
        metadata = new(inputs.Keys);

        if (head != null && !NeedsExactEnvironment) rules = RuleSignature();

        static bool SystemEnabled(string key) =>
            Environment.GetEnvironmentVariable(key)?.ToLowerInvariant() is not
                ("true" or "yes" or "on" or "1");

        void ObserveRules(string key, string[] defaults, List<string>? rulePaths = null)
        {
            foreach (var file in RuleFiles(config.GetValueOrDefault(key),
                home, defaults, Expand))
                Observe(file, rulePaths);

            // Ask this installation to expand its prefix or a named
            // user's home. Omit the optional marker so even a path
            // that does not exist yet is returned by Git.
            string Expand(string value)
            {
                var result = git.Read("-c", $"{key}={value}", "config",
                    "--path", "--null", "--get", key);
                if (result.Code != 0 || result.Error.Length != 0 ||
                    result.Output is not [.., 0])
                    throw new NotSupportedException(
                        "cannot resolve Git rules path");
                return result.Utf8[..^1];
            }
        }
    }

    // The launchers and the native Git binaries share one etc directory.
    internal static string SystemDirectory(string executable)
    {
        string dir = Path.GetDirectoryName(Path.GetFullPath(executable))!;
        if (dir.EndsWith(@"\ucrt64\bin", StringComparison.OrdinalIgnoreCase))
            return Path.GetFullPath(@"..\..\etc", dir);
        if (dir.EndsWith(@"\ucrt64\libexec\git-core", StringComparison.OrdinalIgnoreCase))
            return Path.GetFullPath(@"..\..\..\etc", dir);
        return Path.GetFullPath(@"..\etc", dir);
    }

    // xdg_config_home_for chooses each file separately. Watch both
    // candidates so Git can switch paths or warn when both exist.
    internal static string[] DefaultFiles(string name, string home,
        string? xdg, string? appData)
    {
        if (!string.IsNullOrEmpty(xdg)) return [Path.Combine(xdg, "git", name)];
        List<string> files = [];
        if (!string.IsNullOrEmpty(appData)) files.Add(Path.Combine(appData, "Git", name));
        if (home.Length > 0) files.Add(Path.Combine(home, ".config", "git", name));
        return [.. files];
    }

    // git_config_pathname falls back to XDG when an optional file
    // is absent. Keep watching the candidate as it can appear later.
    internal static string[] RuleFiles(string? value, string home,
        string[] defaults, Func<string, string> expand)
    {
        if (value == null) return defaults;
        const string marker = ":(optional)";
        bool optional = value.StartsWith(marker, StringComparison.Ordinal);
        if (optional) value = value[marker.Length..];
        if (value.StartsWith("~/", StringComparison.Ordinal) &&
            Path.IsPathFullyQualified(home) &&
            !Path.IsPathRooted(value.AsSpan(2)))
            value = Path.Combine(home, value[2..]);
        else if (value.StartsWith('~') ||
            value.StartsWith("%(prefix)/", StringComparison.Ordinal))
            value = expand(value);
        return optional ? [value, .. defaults] : [value];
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

    private void Observe(string? path, List<string>? paths = null)
    {
        if (string.IsNullOrEmpty(path)) return;
        string full = Path.GetFullPath(path, Root);
        paths?.Add(full);
        var stamp = Stamp.Read(full);
        if (!inputs.TryAdd(full, stamp)) return;
        if (WorktreeInput(Root, full) is { } relative)
            worktreeInputs.Add(relative);
        // Even inside a watched Git directory, a write through a hard
        // link can report only the other name and preserve the stamp.
        if (stamp == default) return;
        var version = FileIdentity.VersionAt(full) ??
            throw new NotSupportedException("cannot identify Git input");
        inputVersions.Add(full, version);
        inputIds.Add(version.Id);
    }

    internal static string? WorktreeInput(string root, string full)
    {
        string path = Path.GetRelativePath(root, full).Replace('\\', '/');
        return path is "." or ".." || path.StartsWith("../",
            StringComparison.Ordinal) || Path.IsPathRooted(path) ||
            path.Equals(".git", StringComparison.OrdinalIgnoreCase)
            ? null : path;
    }

    // Follow setup_windows_environment() when Git has to supply HOME.
    private static string HomeDirectory()
    {
        if (Environment.GetEnvironmentVariable("HOME") is { } home)
            return home;
        if (Environment.GetEnvironmentVariable("HOMEDRIVE") is { } drive &&
            Environment.GetEnvironmentVariable("HOMEPATH") is { } path)
        {
            string dir = drive + path;
            if (!dir.Equals(Environment.SystemDirectory,
                StringComparison.OrdinalIgnoreCase) && Directory.Exists(dir))
                return dir;
        }
        return Environment.GetEnvironmentVariable("USERPROFILE") ??
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    }

    private void ReadConfig(Git git, string home)
    {
        // 只读取会影响本工具行为的配置, 不收集其他配置的值.
        Result Read() => git.Read("config", "--null", "--show-origin", "--get-regexp",
            @"^(attr\.tree$|diff\.(orderfile|external|.*\.(command|textconv))$|index\.threads$|" +
            @"core\.(quotepath|filemode|checkstat|trustctime|ignorestat|longpaths|" +
            @"autocrlf|fsmonitor|usebuiltinfsmonitor|fscache|sparsecheckout|attributesfile|excludesfile|" +
            @"lockfilepid|sharedrepository|splitindex)|color\.(ui|status)|" +
            @"column\.(ui|status)$|" +
            @"filter\..*\.(clean|process)|lfs\.(storage|extension\..*\.clean)$|" +
            @"status\.|extensions\.|hook\.|" +
            @"remote\..*\.(promisor|partialclonefilter)$|" +
            @"include(if)?\.|pager\.(status|ls-files))");
        int known = inputs.Count;
        var result = Read();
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
                // Observe missing includes too, before they have an origin.
                if (value.StartsWith("~/", StringComparison.Ordinal) &&
                    Path.IsPathFullyQualified(home) &&
                    !Path.IsPathRooted(value.AsSpan(2)))
                    value = Path.Combine(home, value[2..]);
                if (value.StartsWith('~') || value.StartsWith('%'))
                    throw new NotSupportedException("expanded config include");
                Observe(Path.GetFullPath(value, Path.GetDirectoryName(Path.GetFullPath(origin, Root))!));
            }
            string key = parts[0].ToLowerInvariant();
            // git_status_config treats the two spellings as one option.
            if (key == "status.color") key = "color.status";
            if (key.StartsWith("diff.", StringComparison.Ordinal) && key != "diff.orderfile")
            {
                if (key.EndsWith(".textconv", StringComparison.Ordinal)) HasTextconv = true;
                else HasExternalDiff = true;
                continue;
            }
            if (key.StartsWith("lfs.extension.", StringComparison.Ordinal))
                HasCustomFilters = true;
            // Even a possible lazy fetch can depend on the caller.
            if (key == "extensions.partialclone" ||
                key.StartsWith("remote.", StringComparison.Ordinal))
            {
                HasPromisor = true;
                continue;
            }
            if (key.StartsWith("filter.", StringComparison.Ordinal) &&
                (key, value) is not
                    (("filter.lfs.clean", "git-lfs clean -- %f") or
                     ("filter.lfs.process", "git-lfs filter-process")))
                HasCustomFilters = true;
            if (key == "attr.tree") RefDependentConfig = true;
            config[key] = value;
        }
        // The in-memory listing does not enter do_read_index(). Leave
        // unusual numeric syntax and invalid settings to Git's parser.
        if (config.TryGetValue("index.threads", out var threads) &&
            !BooleanValue("index.threads", false).HasValue &&
            (threads.StartsWith('0') || !int.TryParse(threads,
                System.Globalization.NumberStyles.None, null, out _)))
            throw new NotSupportedException("unsupported index.threads setting");

        // The first read can discover an include only after parsing it.
        // Do not pair stale options with a newer version of that file.
        if (inputs.Count != known)
        {
            var check = Read();
            if (check.Code != result.Code || check.Error.Length != 0 ||
                !check.Output.AsSpan().SequenceEqual(result.Output))
                throw new NotSupportedException("configuration changed during discovery");
        }
    }
}

// Either metadata watch may report a config or rule file. A directory
// swap can report just one of its ancestors, even for a missing include.
internal sealed class MetadataInputs
{
    private readonly Dictionary<string, List<(string Path, bool Directory)>> byName =
        new(StringComparer.OrdinalIgnoreCase);

    internal MetadataInputs(IEnumerable<string> files)
    {
        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string file in files)
        {
            Add(file, false);
            for (string? dir = Path.GetDirectoryName(file);
                dir != null && directories.Add(dir); dir = Path.GetDirectoryName(dir))
                Add(dir, true);
        }

        void Add(string path, bool directory)
        {
            string name = Path.GetFileName(path);
            if (name.Length == 0) return;
            if (!byName.TryGetValue(name, out var paths))
                byName[name] = paths = [];
            paths.Add((path, directory));
        }
    }

    internal bool Changed(string root, string path, ChangeKind kind)
    {
        if (!byName.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(
            Path.GetFileName(path.AsSpan()), out var paths)) return false;

        // The input may use another drive for the same location. Compare
        // parents because the named entry may already have disappeared.
        string? full = null;
        FileIdentity? parent = null;
        foreach (var (candidate, directory) in paths)
        {
            if (directory && kind == ChangeKind.Modified) continue;
            full ??= Path.GetFullPath(path, root);
            if (candidate.Equals(full, StringComparison.OrdinalIgnoreCase)) return true;
            parent ??= FileIdentity.At(Path.GetDirectoryName(full)!);
            if (parent != null && FileIdentity.At(Path.GetDirectoryName(candidate)!) == parent)
                return true;
        }
        return false;
    }

    internal bool Contains(string directory, FileIdentity identity)
    {
        if (!byName.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(
            Path.GetFileName(directory.AsSpan()), out var paths)) return false;
        foreach (var (candidate, isDirectory) in paths)
            if (isDirectory && (candidate.Equals(directory, StringComparison.OrdinalIgnoreCase) ||
                FileIdentity.At(candidate) == identity))
                return true;
        return false;
    }
}
