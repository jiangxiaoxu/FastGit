using System.Diagnostics;

namespace FastGit;

public sealed class IndexQueueTests : IDisposable
{
	private readonly DirectoryInfo root =
		Directory.CreateTempSubdirectory("fastgit-queue-");

	public void Dispose() => root.Delete(recursive: true);

	private IndexQueue Join(string child = "main")
	{
		string path = root.CreateSubdirectory(child).FullName;
		return Assert.IsType<IndexQueue>(IndexQueue.Join(
			Path.Combine(path, "index"), Stopwatch.StartNew(),
			Timeout.Infinite));
	}

	[Fact]
	public void CancellingAMiddleTicketCannotAdmitItsSuccessor()
	{
		using var head = Join();
		using var second = Join();
		using var cancelled = Join();
		using var last = Join();
		Assert.False(head.Waiting);
		Assert.True(second.Waiting);
		Assert.True(cancelled.Waiting);
		Assert.True(last.Waiting);

		cancelled.Dispose();
		head.Dispose();
		Assert.True(second.WaitTurn(Stopwatch.StartNew(), 5000));
		var elapsed = Stopwatch.StartNew();
		Assert.False(last.WaitTurn(elapsed, 30));
		Assert.True(elapsed.ElapsedMilliseconds >= 30);
		last.Dispose();

		using var next = Join();
		Assert.True(next.Waiting);
		second.Dispose();
		Assert.True(next.WaitTurn(Stopwatch.StartNew(), 5000));
	}

	[Fact]
	public void ANewPathForTheSameDirectoryKeepsItsPlace()
	{
		using var head = Join();
		Directory.Move(Path.Combine(root.FullName, "main"),
			Path.Combine(root.FullName, "other"));
		using var same = Join("other");
		using var independent = Join();
		Assert.True(same.Waiting);
		Assert.False(independent.Waiting);
		head.Dispose();
		Assert.True(same.WaitTurn(Stopwatch.StartNew(), 5000));
		Assert.Empty(root.EnumerateFiles("*",
			SearchOption.AllDirectories));
	}

	[Fact]
	public void ALongRunOfCancelledTicketsDoesNotStrandTheTail()
	{
		using var head = Join();
		for (int i = 0; i < 150; i++)
		{
			using var cancelled = Join();
			Assert.True(cancelled.Waiting);
		}
		using var tail = Join();
		Assert.True(tail.Waiting);
		head.Dispose();
		Assert.True(tail.WaitTurn(Stopwatch.StartNew(), 5000));
	}
}
