using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace FastGit;

internal static class LogCommand
{
	public static Result Run(Route route)
	{
		string command = route.Args[0];
		bool report = command == "report";
		var args = route.Args.AsSpan(1);
		var query = Query(args, report);
		if (query == null && (report || args is not ["--clear" or "--path"]))
			return Result.Failure($"invalid {(report ? "report" : "log")} options. " +
				$"See '{Help.Command} {command} --help'.", 2);

		string root = route.Root;
		if (!Route.IsRoot(root))
			return Result.Failure($"run '{Help.Command} {command}' at " +
				"the worktree root or use -C <root>.");
		if (query is { } read)
		{
			var lines = ActivityLog.Tail(root, read.Limit);
			return report
				? ActivityReport.Format(lines, read.Limit, read.Json)
				: Format(lines, read.Json);
		}
		if (args is ["--clear"])
		{
			ActivityLog.Clear(root);
			return Result.Text("Cleared logs for this worktree.");
		}
		return Result.Text(ActivityLog.PathFor(root));
	}

	internal static (bool Json, int Limit)? Query(ReadOnlySpan<string> args,
		bool report)
	{
		bool json = args is ["--json", ..] or [.., "--json"];
		if (json) args = args[0] == "--json" ? args[1..] : args[..^1];
		if (args.IsEmpty) return (json, report ? 1000 : 20);
		if (args is ["--limit", var n] &&
			int.TryParse(n, NumberStyles.None,
				CultureInfo.InvariantCulture, out int limit) &&
			limit is >= 1 and <= 1000)
			return (json, limit);
		return null;
	}

	internal static Result Format(IReadOnlyList<string> lines, bool json)
	{
		var items = new List<string>(lines.Count);
		Read(lines, entry => items.Add(json ? Encode(entry) : Summary(entry)));
		if (json)
			return Result.Text("[" + string.Join(',', items) + "]");
		return Result.Text(items.Count == 0
			? "No events recorded for this worktree."
			: string.Join('\n', items));
	}

	internal static void Read(IReadOnlyList<string> lines, Action<JsonElement> read)
	{
		foreach (var line in lines)
		{
			try
			{
				using var doc = JsonDocument.Parse(line);
				var entry = doc.RootElement;
				if (entry.ValueKind != JsonValueKind.Object)
					continue;
				read(entry);
			}
			catch (Exception e) when (e is JsonException or
				InvalidOperationException)
			{
				// Skip bad rows and unpaired surrogates.
			}
		}
	}

	// Encode each object separately so malformed strings cannot leave
	// partial JSON or unescaped terminal controls in the output.
	private static string Encode(JsonElement entry)
	{
		var bytes = new ArrayBufferWriter<byte>();
		using (var writer = new Utf8JsonWriter(bytes))
			entry.WriteTo(writer);
		return Encoding.UTF8.GetString(bytes.WrittenSpan);
	}

	private static string Summary(JsonElement entry)
	{
		string Field(string name, string fallback = "-")
		{
			if (!entry.TryGetProperty(name, out var value) ||
				value.ValueKind is not (JsonValueKind.String or
					JsonValueKind.Number)) return fallback;
			string text = value.ToString();
			return text.Length <= 256 && text.All(Printable)
				? text : "?";
		}

		string reason = Field("reason", "");
		return $"{Field("timeUtc")}  {Field("elapsedMs"),7} ms  " +
			$"{Field("kind")} {Field("command")}" +
			(reason.Length == 0 ? "" : $"  {reason}");
	}

	private static bool Printable(char c) =>
		char.GetUnicodeCategory(c) is not (UnicodeCategory.Control or
			UnicodeCategory.Format or UnicodeCategory.LineSeparator
			or UnicodeCategory.ParagraphSeparator);
}
