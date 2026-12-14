using System.Diagnostics;
using System.IO.MemoryMappedFiles;

namespace FastGit;

// Admit one contender to Git's first exclusive create. This queue is a
// scheduling hint only. The real lock always decides who may write.
internal sealed class IndexQueue : IDisposable
{
	private const int Head = 0, Next = sizeof(long);
	private const int RescueMs = 250;
	private const int MaxSpan = 4096;
	private const int Batch = 64;
	private readonly string name;
	private readonly Mutex gate;
	private readonly MemoryMappedFile map;
	private readonly MemoryMappedViewAccessor counters;
	private EventWaitHandle? wake;
	private long ticket;
	private bool admitted, disposed;

	internal bool Waiting { get; private set; }

	private IndexQueue(FileIdentity directory)
	{
		name = @"Local\FastGit.index-queue.v1." +
			$"{directory.Volume:X16}.{directory.Id:X32}";
		gate = new Mutex(false, name);
		try
		{
			const int size = 2 * sizeof(long);
			map = MemoryMappedFile.CreateOrOpen(
				name + ".tickets", size);
			counters = map.CreateViewAccessor(0, size);
		}
		catch
		{
			map?.Dispose();
			gate.Dispose();
			throw;
		}
	}

	internal static IndexQueue? Join(string index, Stopwatch elapsed,
		int timeout)
	{
		IndexQueue? queue = null;
		try
		{
			string parent = Path.GetDirectoryName(index)!;
			if (FileIdentity.At(parent) is not { } dir)
				return null;
			queue = new IndexQueue(dir);
			queue.admitted = queue.AtHead(elapsed, timeout);
			queue.Waiting = !queue.admitted;
			return queue;
		}
		catch (Exception)
		{
			// The caller checks its budget even on fallback.
			queue?.Dispose();
			return null;
		}
	}

	private static int Slice(Stopwatch elapsed, int timeout) =>
		timeout < 0 ? RescueMs : (int)Math.Clamp(
			timeout - elapsed.ElapsedMilliseconds, 0, RescueMs);

	internal bool WaitTurn(Stopwatch elapsed, int timeout)
	{
		try
		{
			while (!admitted)
			{
				int ms = Slice(elapsed, timeout);
				if (ms == 0) return false;
				wake!.WaitOne(ms);
				// A wakeup can also be a cancellation.
				admitted = AtHead(elapsed, timeout);
			}
		}
		catch (Exception)
		{
			Dispose();
		}
		return Slice(elapsed, timeout) != 0;
	}

	private bool AtHead(Stopwatch elapsed, int timeout)
	{
		try
		{
			if (!gate.WaitOne(Slice(elapsed, timeout)))
				throw new TimeoutException();
		}
		catch (AbandonedMutexException)
		{
			// We own the gate. Each counter is published
			// separately and a dead client's event is gone.
		}
		try
		{
			long head = counters.ReadInt64(Head);
			long next = counters.ReadInt64(Next);
			if (head < 0 || head > next || next - head > MaxSpan)
				throw new InvalidDataException();
			if (wake == null)
			{
				if (next == long.MaxValue ||
				    next - head == MaxSpan)
					throw new InvalidDataException();
				// Publish only after the ticket is live.
				ticket = next;
				wake = new EventWaitHandle(false,
					EventResetMode.AutoReset,
					TicketName(next), out bool created);
				if (!created) throw new IOException();
				counters.Write(Next, next + 1);
			}
			else if (ticket < head || ticket >= next)
				throw new InvalidDataException();

			long live = FindLive(head, ticket, false);
			if (live != head) counters.Write(Head, live);
			if (live - head == Batch && live < ticket)
				wake.Set();
			return live == ticket;
		}
		finally { gate.ReleaseMutex(); }
	}

	private string TicketName(long id) => $"{name}.{id:X16}";

	// Only the ticket holder keeps its event open. Skip timeouts
	// and killed clients in bounded batches, even for a bad map.
	private long FindLive(long first, long end, bool notify)
	{
		for (int i = 0; i < Batch && first < end; i++, first++)
		{
			if (!EventWaitHandle.TryOpenExisting(
				TicketName(first), out var signal))
				continue;
			using (signal)
				if (notify || i > 0) signal.Set();
			break;
		}
		return first;
	}

	public void Dispose()
	{
		if (disposed) return;
		disposed = true;
		try
		{
			// Never wait on the gate while holding index.lock.
			// The successor verifies its position under it.
			using (gate)
			using (map)
			using (counters)
			{
				if (wake == null) return;
				wake.Dispose();
				FindLive(ticket + 1, counters.ReadInt64(Next),
					true);
			}
		}
		catch (Exception) { } // Peers recheck after RescueMs.
	}
}
