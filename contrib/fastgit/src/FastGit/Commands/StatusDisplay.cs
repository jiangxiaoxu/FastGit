using System.Diagnostics;

namespace FastGit;

// Share the worktree view, not the formatted text. The local pipe
// accepts only indices into this table and a bounded column count.
internal sealed class StatusDisplay
{
    // Keep existing positions. Each value uses one decimal digit.
    private static readonly string?[] Locales =
        [null, "", "C", "POSIX", "C.UTF-8", "C.utf8", "en_US.UTF-8",
         "zh_CN.UTF-8", "zh_CN.utf8", "zh_TW.UTF-8"];
    private static readonly (string Name, string?[] Values)[] Fields =
    [
        ("LC_ALL", Locales),
        ("LC_CTYPE", Locales),
        ("LANG", Locales),
        ("TERM", [null, "", "dumb", "cygwin", "xterm", "xterm-256color",
                  "screen-256color", "tmux-256color"]),
        ("NO_COLOR", [null, "", "1", "0"])
    ];

    public string Key { get; }
    private StatusDisplay(string key) => Key = key;
    public bool Dumb => Value(3) == "dumb";

    // Version 0.5.5 accepts locale digits 0-6, TERM 0-5 and NO_COLOR
    // 0-3. The optional width suffix uses the same encoding throughout.
    public bool RequiresExtendedTable =>
        Key[0] > '6' || Key[1] > '6' || Key[2] > '6' ||
        Key[3] > '5' || Key[4] > '3';

    private string? Value(int i) => Fields[i].Values[Key[i] - '0'];

    private static bool ValidWidth(ReadOnlySpan<char> width) =>
        width.Length is > 0 and <= 4 && width[0] != '0' &&
        !width.ContainsAnyExceptInRange('0', '9');

    public static StatusDisplay? Capture(IDictionary<string, string?> env)
    {
        if (env.ContainsKey("LANGUAGE") || env.Keys.Any(k =>
            k.StartsWith("LC_", StringComparison.OrdinalIgnoreCase) &&
            k.ToUpperInvariant() is not ("LC_ALL" or "LC_CTYPE")))
            return null;
        Span<char> digits = stackalloc char[Fields.Length];
        for (int i = 0; i < Fields.Length; i++)
        {
            var (name, values) = Fields[i];
            env.TryGetValue(name, out string? value);
            int n = Array.IndexOf(values, value);
            if (n < 0) return null;
            digits[i] = (char)('0' + n);
        }
        env.TryGetValue("COLUMNS", out var width);
        if (width != null && !ValidWidth(width)) return null;
        return new StatusDisplay(new string(digits) + width);
    }

    public static StatusDisplay? Decode(string key)
    {
        if (key.Length < Fields.Length || key.Length > Fields.Length &&
            !ValidWidth(key.AsSpan(Fields.Length))) return null;
        for (int i = 0; i < Fields.Length; i++)
            if ((uint)(key[i] - '0') >= Fields[i].Values.Length)
                return null;
        return new StatusDisplay(key);
    }

    public void Apply(ProcessStartInfo start)
    {
        var env = start.Environment;
        foreach (string name in env.Keys.Where(k =>
            k.StartsWith("LC_", StringComparison.OrdinalIgnoreCase))
            .ToArray()) env.Remove(name);
        env.Remove("LANGUAGE");
        if (Key.Length > Fields.Length) env["COLUMNS"] = Key[Fields.Length..];
        else env.Remove("COLUMNS");
        for (int i = 0; i < Fields.Length; i++)
        {
            if (Value(i) is { } value) env[Fields[i].Name] = value;
            else env.Remove(Fields[i].Name);
        }
    }
}
