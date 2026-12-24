using System.Text;

namespace FastGit;

public sealed class ActivityLogTests : IDisposable
{
	private readonly DirectoryInfo temp =
		Directory.CreateTempSubdirectory("fastgit-logs-");

	public void Dispose() => temp.Delete(recursive: true);

	private string Logs => Path.Combine(temp.FullName, "logs");
	private string Root(string name) =>
		temp.CreateSubdirectory(name).FullName;

	private static string Line(int n) => $"{{\"n\":{n}}}";
	private static bool Add(LogStore store, string root, int n) =>
		store.Append(root, Encoding.UTF8.GetBytes(Line(n)));

	[Fact]
	public void QueuedWriteSurvivesContentionThatDropsALockDiagnostic()
	{
		var store = new LogStore(Logs);
		string root = Root("main");
		var id = FileIdentity.At(root);
		Assert.NotNull(id);
		var hash = System.Security.Cryptography.SHA256.HashData(
			Encoding.UTF8.GetBytes(Logs.ToUpperInvariant()));
		using var gate = new Mutex(true, @"Global\FastGit.logs." + Convert.ToHexString(hash), out bool created);
		Assert.True(created);
		bool queued = false, immediate = false;
		var consumer = new Thread(() => queued = store.Append(root, Encoding.UTF8.GetBytes(Line(1)), id));
		var caller = new Thread(() => immediate = Add(store, root, 2));
		try
		{
			consumer.Start();
			Assert.True(SpinWait.SpinUntil(
				() => consumer.ThreadState.HasFlag(ThreadState.WaitSleepJoin), TimeSpan.FromSeconds(5)));
			caller.Start();
			Assert.True(caller.Join(TimeSpan.FromSeconds(5)));
			Assert.False(immediate);
		}
		finally { gate.ReleaseMutex(); }
		Assert.True(consumer.Join(TimeSpan.FromSeconds(5)));
		Assert.True(queued);
		Assert.Equal([Line(1)], store.Tail(root, 2));
	}

	[Fact]
	public void LoggingDoesNotCreateChangesInsideTheWatchedWorktree()
	{
		var store = new LogStore(Logs);
		Assert.False(Add(store, temp.FullName, 1));
		Assert.False(store.Append(temp.FullName, "{}"u8.ToArray(),
			FileIdentity.At(temp.FullName)));
		Assert.False(Directory.Exists(Logs));
	}

	[Fact]
	public void QueuedEventsKeepTheOriginalWorktreeWhenItsPathIsReused()
	{
		var store = new LogStore(Logs);
		string root = Root("main");
		var id = FileIdentity.At(root);
		Assert.NotNull(id);
		Add(store, root, 1);
		string moved = Path.Combine(temp.FullName, "moved");
		Directory.Move(root, moved);
		store.Append(root, Encoding.UTF8.GetBytes(Line(2)), id);
		Assert.Empty(store.Tail(root, 3));
		Directory.CreateDirectory(root);
		Add(store, root, 3);
		store.Append(root, Encoding.UTF8.GetBytes(Line(4)), id);

		Assert.Equal([Line(1), Line(2), Line(4)], store.Tail(moved, 3));
		Assert.Equal([Line(3)], store.Tail(root, 3));
	}

	[Fact]
	public void WorktreeIdentitiesSurviveMovesAndReadsDoNotCreateLogs()
	{
		var store = new LogStore(Logs);
		string root = Root("main");
		string path = store.PathFor(root);
		Assert.Matches(@"^fastgit-[0-9A-F]{64}\.jsonl$",
			Path.GetFileName(path));
		Assert.NotEqual(path, store.PathFor(Root("linked")));
		string moved = Path.Combine(temp.FullName, "moved");
		Directory.Move(root, moved);
		Assert.Equal(path, new LogStore(Logs).PathFor(moved));
		Assert.Empty(store.Tail(moved, 20));
		store.Clear(moved);
		Assert.False(Directory.Exists(Logs));
	}

	[Fact]
	public void RotateAtByteBoundaryAndClearOnlyThisWorktree()
	{
		// Each record including LF is exactly eight bytes.
		var store = new LogStore(Logs, 16);
		string root = Root("main"), linked = Root("linked");
		for (int i = 1; i <= 4; i++) Add(store, root, i);
		Assert.Equal([Line(2), Line(3), Line(4)],
			store.Tail(root, 3));
		Assert.True(Add(store, root, 5));
		Assert.False(store.Append(root, new byte[16]));
		Assert.False(store.Append(root, "{}\n{}"u8.ToArray()));
		Assert.Equal([Line(3), Line(4), Line(5)],
			store.Tail(root, 20));
		Assert.Equal(2, Directory.GetFiles(Logs).Length);
		Add(store, linked, 6);
		store.Clear(root);
		Assert.Empty(store.Tail(root, 20));
		Assert.Equal([Line(6)], store.Tail(linked, 20));
		Assert.Single(Directory.GetFiles(Logs));
	}

	[Fact]
	public void ExpiryRunsOnReadAndWriteAndIgnoresUnownedFiles()
	{
		var store = new LogStore(Logs, 8, 16);
		string root = Root("main"), linked = Root("linked");
		Add(store, root, 1);
		Add(store, root, 2);
		string previous = Path.ChangeExtension(store.PathFor(root),
			".1.jsonl");
		var old = DateTime.UtcNow.AddDays(-15);
		File.SetLastWriteTimeUtc(previous, old);
		string id = new('A', 64);
		string[] foreign =
		[
			"other.jsonl", $"fastgit-{id}.2.jsonl",
			$"fastgit-{id[1..]}.jsonl", $"fastgit-{id}F.jsonl",
			$"fastgit-Z{id[1..]}.jsonl", $"fastgit-{id}.jsonl.bak",
			$"fastgit-{id.ToLowerInvariant()}.jsonl"
		];
		foreach (string name in foreign)
		{
			string path = Path.Combine(Logs, name);
			File.WriteAllText(path, "unrelated");
			File.SetLastWriteTimeUtc(path, old);
		}
		Assert.Equal([Line(2)], store.Tail(root, 20));
		Assert.False(File.Exists(previous));
		File.SetLastWriteTimeUtc(store.PathFor(root), old);
		Add(store, linked, 3);
		Assert.False(File.Exists(store.PathFor(root)));
		store.Clear(linked);
		foreach (string name in foreign)
			Assert.Equal("unrelated",
				File.ReadAllText(Path.Combine(Logs, name)));
	}

	[Fact]
	public void OccasionalWritesCannotExtendRetentionIndefinitely()
	{
		var store = new LogStore(Logs);
		string root = Root("main");
		string path = store.PathFor(root);
		string previous = Path.ChangeExtension(path, ".1.jsonl");
		Add(store, root, 1);
		var now = DateTime.UtcNow;
		File.SetCreationTimeUtc(path, now.AddDays(-8));
		Add(store, root, 2);
		Add(store, root, 3);
		Assert.Equal(Line(1) + "\n", File.ReadAllText(previous));
		Assert.True(File.GetCreationTimeUtc(previous) <
			now.AddDays(-7));
		Assert.True(File.GetCreationTimeUtc(path) > now.AddDays(-1));
		File.SetCreationTimeUtc(previous, now.AddDays(-15));
		File.SetLastWriteTimeUtc(previous, now);
		Assert.Equal([Line(2), Line(3)], store.Tail(root, 20));
		Assert.False(File.Exists(previous));
	}

	[Fact]
	public void UnownedCaseVariantCannotBeOverwrittenOrCleared()
	{
		var store = new LogStore(Logs);
		string root = Root("main");
		Directory.CreateDirectory(Logs);
		string other = Path.ChangeExtension(store.PathFor(root),
			".JSONL");
		File.WriteAllText(other, "leave this file alone");
		Add(store, root, 1);
		store.Clear(root);
		Assert.Equal("leave this file alone", File.ReadAllText(other));
	}

	[Fact]
	public void BusyExpiredSegmentDoesNotStopOtherWorktrees()
	{
		var store = new LogStore(Logs);
		string root = Root("main"), other = Root("other");
		Add(store, other, 1);
		string busy = store.PathFor(other);
		File.SetLastWriteTimeUtc(busy, DateTime.UtcNow.AddDays(-15));
		using (File.Open(busy, FileMode.Open, FileAccess.Read,
			FileShare.None))
		{
			Add(store, root, 2);
			Assert.Equal([Line(2)], store.Tail(root, 2));
		}
		Assert.Equal([Line(2)], store.Tail(root, 2));
		Assert.False(File.Exists(busy));
	}

	[Fact]
	public void ReserveIncomingBytesBeforeExceedingTheGlobalQuota()
	{
		var store = new LogStore(Logs, 16, 32);
		string a = Root("a"), b = Root("b");
		Add(store, a, 1);
		Add(store, b, 2);
		Add(store, Root("c"), 3);
		Add(store, Root("d"), 4);
		var now = DateTime.UtcNow;
		File.SetLastWriteTimeUtc(store.PathFor(a), now.AddDays(-2));
		File.SetLastWriteTimeUtc(store.PathFor(b), now.AddDays(-1));
		Add(store, a, 5);
		Assert.False(File.Exists(store.PathFor(b)));
		Assert.Equal(32, new DirectoryInfo(Logs).GetFiles()
			.Sum(f => f.Length));
		Assert.Equal([Line(1), Line(5)], store.Tail(a, 20));
	}

	[Fact]
	public void UnavailableQuotaRejectsTheWriteAndKeepsTheActiveSegment()
	{
		var store = new LogStore(Logs, 16, 16);
		string root = Root("main"), other = Root("other");
		Assert.True(Add(store, root, 1));
		Assert.True(Add(store, other, 2));
		using (File.Open(store.PathFor(other), FileMode.Open,
			FileAccess.Read, FileShare.None))
			Assert.False(Add(store, root, 3));
		Assert.Equal([Line(1)], store.Tail(root, 2));
		Assert.True(Add(store, root, 4));
		Assert.Equal([Line(1), Line(4)], store.Tail(root, 2));
	}

	[Fact]
	public void SkipCorruptAndTornRecordsWithoutLosingTheNextWrite()
	{
		var store = new LogStore(Logs);
		string root = Root("main");
		Add(store, root, 1);
		string path = store.PathFor(root);
		File.AppendAllBytes(path,
			[.. "{bad}\n42\n[]\n{\"v\":\""u8, 0xff,
			 .. "\"}\n{\"n\":2}\n{\"n\":"u8]);
		Assert.Equal([Line(1), Line(2)], store.Tail(root, 20));
		const string unicode = "{\"key\":\"\u6587\u5b57\"}";
		store.Append(root, Encoding.UTF8.GetBytes(unicode));
		Assert.Equal([Line(2), unicode], store.Tail(root, 2));
		Assert.EndsWith(unicode + "\n", File.ReadAllText(path));
	}

	[Fact]
	public void LineLimitIncludesTheTerminator()
	{
		var store = new LogStore(Logs);
		string root = Root("main");
		string line = "{\"x\":\"" + new string('a', 16384 - 9) + "\"}";
		Assert.True(store.Append(root, Encoding.UTF8.GetBytes(line)));
		Assert.False(store.Append(root, Encoding.UTF8.GetBytes(line + " ")));
		Assert.Equal(16384, new FileInfo(store.PathFor(root)).Length);
		Assert.Equal([line], store.Tail(root, 20));
	}

	[Fact]
	public void OnlyImplicitLoggingSwallowsAccessFailures()
	{
		var store = new LogStore(Logs);
		string root = Root("main");
		File.WriteAllText(Logs, "occupied");
		Assert.False(Add(store, root, 1));
		Assert.Equal("occupied", File.ReadAllText(Logs));
		Assert.ThrowsAny<IOException>(() => store.Tail(root, 2));
		File.Delete(Logs);
		Assert.True(Add(store, root, 2));
		using (File.Open(store.PathFor(root), FileMode.Open,
			FileAccess.ReadWrite, FileShare.None))
		{
			Assert.False(Add(store, root, 3));
			Assert.ThrowsAny<IOException>(
				() => store.Tail(root, 2));
			Assert.ThrowsAny<IOException>(() => store.Clear(root));
		}
		Assert.Equal([Line(2)], store.Tail(root, 2));
	}

	[Fact]
	public void ConcurrentWritersOnlyLeaveCompleteEvents()
	{
		string root = Root("main");
		var store = new LogStore(Logs);
		var written = new bool[100];
		Parallel.For(0, written.Length, new() { MaxDegreeOfParallelism = 6 },
			i => written[i] = Add(new LogStore(Logs), root, i));
		var lines = File.ReadAllLines(store.PathFor(root));
		Assert.NotEmpty(lines);
		Assert.Equal(Enumerable.Range(0, written.Length)
			.Where(i => written[i]).Select(Line).Order(), lines.Order());
		Assert.Equal(lines, store.Tail(root, 100));
	}
}
