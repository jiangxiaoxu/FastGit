using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Unicode;

namespace FastGit;

internal static class ActivityLog
{
	private static readonly LogStore Logs = new();

	internal static bool Append(string root, byte[] json, FileIdentity? rootId) =>
		Logs.Append(root, json, rootId);

	internal static string PathFor(string root) => Logs.PathFor(root);

	internal static IReadOnlyList<string> Tail(string root, int count) =>
		Logs.Tail(root, count);

	internal static void Clear(string root) => Logs.Clear(root);
}

internal sealed class LogStore(string? directory = null,
	int segmentBytes = 4 << 20, long totalBytes = 128 << 20)
{
	private const string Prefix = "fastgit-";
	private const int HashLength = 64;
	private const int LineBytes = 16 << 10;

	private static string LocalFolder()
	{
		static bool Local(string? path) =>
			path is [var drive, ':', ..] &&
			char.IsAsciiLetter(drive) &&
			Path.IsPathFullyQualified(path) &&
			new DriveInfo(path[..3]).DriveType is
				DriveType.Fixed or DriveType.Removable or
				DriveType.Ram;

		var path = Environment.GetEnvironmentVariable("LOCALAPPDATA");
		if (!Local(path))
		{
			path = Environment.GetFolderPath(
				Environment.SpecialFolder.LocalApplicationData);
			if (!Local(path))
				throw new IOException(
					"Local app data unavailable.");
		}
		return Path.Combine(Path.GetFullPath(path!), "FastGit", "Logs");
	}

	private static string Digest(string value) =>
		Convert.ToHexString(SHA256.HashData(
			Encoding.UTF8.GetBytes(value)));

	internal string PathFor(string root, FileIdentity? rootId = null)
	{
		// Queued daemon events belong to the original worktree even if its
		// path has disappeared or been reused before the writer runs.
		string key = (rootId ?? FileIdentity.At(root)) is { } id
			? $"{id.Volume:X16}{id.Id:X32}"
			: Path.TrimEndingDirectorySeparator(
				Path.GetFullPath(root)).ToUpperInvariant();
		return Path.Combine(directory ?? LocalFolder(),
			Prefix + Digest(key) + ".jsonl");
	}

	private static string Previous(string path) =>
		Path.ChangeExtension(path, ".1.jsonl");

	private static bool Owned(string name)
	{
		int end = Prefix.Length + HashLength;
		return name.Length > end &&
			name.StartsWith(Prefix, StringComparison.Ordinal) &&
			name.AsSpan(end) is ".jsonl" or ".1.jsonl" &&
			!name.AsSpan(Prefix.Length, HashLength)
				.ContainsAnyExcept("0123456789ABCDEF");
	}

	// A queued daemon write can wait for another worktree to rotate its
	// log. Only Git's synchronous lock diagnostic needs the short timeout.
	private enum Access { Synchronous, Queued, Explicit }

	private static bool Locked(string path, Access access, Action action)
	{
		string folder = Path.GetDirectoryName(path)!;
		using var gate = new Mutex(false, @"Global\FastGit.logs." +
			Digest(folder.ToUpperInvariant()));
		try
		{
			if (!gate.WaitOne(access == Access.Synchronous ? 5 : 1000))
			{
				if (access != Access.Explicit) return false;
				throw new TimeoutException("Logs busy.");
			}
		}
		catch (AbandonedMutexException) { }
		try { action(); }
		finally { gate.ReleaseMutex(); }
		return true;
	}

	private static Dictionary<string, FileInfo> Files(string path)
	{
		var folder = new DirectoryInfo(Path.GetDirectoryName(path)!);
		try
		{
			return folder.EnumerateFiles(Prefix + "*.jsonl")
				.Where(f => Owned(f.Name))
				.ToDictionary(f => f.FullName);
		}
		catch (DirectoryNotFoundException)
			when (!File.Exists(folder.FullName))
		{
			return [];
		}
	}

	private Dictionary<string, FileInfo> Prepare(string path,
		int incoming = 0)
	{
		var files = Files(path);
		string previous = Previous(path);
		bool Remove(FileInfo file)
		{
			try { file.Delete(); }
			catch (Exception e) when (file.FullName != path &&
				file.FullName != previous &&
				e is IOException or UnauthorizedAccessException)
			{
				// Retry a busy unrelated segment next time.
				return false;
			}
			return files.Remove(file.FullName);
		}

		var now = DateTime.UtcNow;
		var cutoff = now.AddDays(-14);
		foreach (var file in files.Values)
			if (file.CreationTimeUtc <= cutoff ||
				file.LastWriteTimeUtc <= cutoff ||
				file.Length > segmentBytes)
				Remove(file);

		// An occasional event must not keep a segment alive forever.
		// A week per segment keeps recent events past the rollover.
		if (incoming > 0 && files.TryGetValue(path, out var active) &&
			(active.Length > segmentBytes - incoming ||
			 active.CreationTimeUtc <= now.AddDays(-7)))
		{
			var created = active.CreationTimeUtc;
			active.MoveTo(previous, files.ContainsKey(previous));
			active.CreationTimeUtc = created;
			files.Remove(path);
			files[previous] = active;
		}

		long bytes = files.Values.Sum(f => f.Length) + incoming;
		if (bytes <= totalBytes) return files;
		foreach (var file in files.Values.OrderBy(
			f => f.LastWriteTimeUtc))
		{
			if (incoming > 0 && file.FullName == path) continue;
			long size = file.Length;
			if (Remove(file)) bytes -= size;
			if (bytes <= totalBytes) return files;
		}
		if (incoming > 0)
			throw new IOException("Log quota unavailable.");
		return files;
	}

	internal bool Append(string root, byte[] json, FileIdentity? rootId = null)
	{
		try
		{
			if (json.Length is 0 or >= LineBytes ||
				json.Length >= segmentBytes ||
				json.AsSpan().ContainsAny(
					(byte)'\r', (byte)'\n'))
				return false;
			string path = PathFor(root, rootId);
			// A repository can contain LOCALAPPDATA. Don't let the log
			// itself keep invalidating the directory view it describes.
			if (RepositoryLayout.WorktreeInput(root, path) != null)
				return false;
			// The service supplies the root identity captured at startup.
			var access = rootId.HasValue ? Access.Queued : Access.Synchronous;
			return Locked(path, access, () => Write(path, json));
		}
		catch (Exception)
		{
			// Logging must never change the command's result.
			return false;
		}
	}

	private void Write(string path, byte[] json)
	{
		Directory.CreateDirectory(Path.GetDirectoryName(path)!);
		bool exists = Prepare(path, json.Length + 1).ContainsKey(path);
		var mode = exists ? FileMode.Open : FileMode.CreateNew;
		using var file = File.Open(path, mode,
			FileAccess.ReadWrite, FileShare.Read);
		// Windows may reuse a recent file's creation time by name.
		if (!exists)
			File.SetCreationTimeUtc(file.SafeFileHandle,
				DateTime.UtcNow);
		// Discard an interrupted write before adding a complete line.
		if (file.Length > 0)
		{
			file.Seek(-1, SeekOrigin.End);
			if (file.ReadByte() != '\n')
			{
				var bytes = new byte[file.Length];
				file.Position = 0;
				file.ReadExactly(bytes);
				int last = Array.LastIndexOf(bytes, (byte)'\n');
				file.SetLength(last + 1);
			}
		}
		file.Position = file.Length;
		file.Write(json);
		file.WriteByte((byte)'\n');
	}

	internal void Clear(string root)
	{
		string path = PathFor(root);
		Locked(path, Access.Explicit, () =>
		{
			var files = Files(path);
			files.GetValueOrDefault(path)?.Delete();
			files.GetValueOrDefault(Previous(path))?.Delete();
		});
	}

	internal IReadOnlyList<string> Tail(string root, int count)
	{
		string path = PathFor(root);
		List<byte[]> segments = [];
		Locked(path, Access.Explicit, () =>
		{
			var files = Prepare(path);
			foreach (string name in new[] { path, Previous(path) })
				if (files.ContainsKey(name))
					segments.Add(File.ReadAllBytes(name));
		});

		// Parse newest first outside the gate and skip a torn tail.
		List<string> lines = [];
		foreach (var bytes in segments)
		{
			int end = Array.LastIndexOf(bytes, (byte)'\n');
			while (end > 0 && lines.Count < count)
			{
				int start = Array.LastIndexOf(bytes,
					(byte)'\n', end - 1) + 1;
				var line = bytes.AsMemory(start, end - start);
				end = start - 1;
				if (Valid(line))
					lines.Add(Encoding.UTF8.GetString(
						line.Span));
			}
		}
		lines.Reverse();
		return lines;
	}

	private static bool Valid(ReadOnlyMemory<byte> line)
	{
		if (line.Length is 0 or >= LineBytes ||
			!Utf8.IsValid(line.Span))
			return false;
		try
		{
			using var json = JsonDocument.Parse(line);
			return json.RootElement.ValueKind ==
				JsonValueKind.Object;
		}
		catch (JsonException) { return false; }
	}
}
