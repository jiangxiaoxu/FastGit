using static System.Buffers.Binary.BinaryPrimitives;

namespace FastGit;

public sealed class UsnDeviceTests
{
    [Fact]
    public void RootRequiresReFSAndTheFullVolumeSerial()
    {
        var (request, _) = IndexHistoryProofTests.Sample();
        var root = new FileIdentity(request.VolumeSerial, UInt128.One);
        Assert.True(UsnDevice.MatchesRoot(request, "ReFS\0", root));
        Assert.False(UsnDevice.MatchesRoot(request, "NTFS\0", root));
        Assert.False(UsnDevice.MatchesRoot(request, "ReFSX", root));
        Assert.False(UsnDevice.MatchesRoot(request, "ReFS\0", null));
        Assert.False(UsnDevice.MatchesRoot(request, "ReFS\0",
            root with { Volume = root.Volume ^ (1UL << 48) }));
    }

    [Fact]
    public void InvalidOrExpiredRequestsDoNotReachTheDevice()
    {
        var journal = new Journal { Expired = true };
        Assert.False(journal.Verify(out bool denied));
        Assert.False(denied);
        journal.Expired = false;
        journal.Request = journal.Request with { BudgetMs = 13 };
        Assert.False(journal.Verify(out denied));
        Assert.False(denied);
        Assert.Equal(0, journal.Queries);
        Assert.Equal(0, journal.Reads);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(18, true)]
    [InlineData(19, false)]
    public void ReusesAndClearsOnePageUntilTheReadLimit(int pages, bool expected)
    {
        var journal = new Journal();
        int offset = 8;
        journal.Read = (start, output) =>
        {
            var remaining = journal.Page.AsSpan(offset);
            Assert.Equal(ReadInt64LittleEndian(remaining[40..]), start);
            int length = journal.Reads == pages ? remaining.Length : ReadInt32LittleEndian(remaining);
            remaining[..length].CopyTo(output.AsSpan(8));
            offset += length;
            long next = offset == journal.Page.Length ? journal.Request.End :
                ReadInt64LittleEndian(journal.Page.AsSpan(offset + 40));
            WriteInt64LittleEndian(output, next);
            return (0, 8 + length);
        };
        Assert.Equal(expected, journal.Verify(out bool denied));
        Assert.False(denied);
        Assert.Equal(Math.Min(pages, 18), journal.Reads);
        Assert.Equal(expected ? 2 : 1, journal.Queries);
    }

    [Theory]
    [InlineData("rotated")]
    [InlineData("first")]
    [InlineData("lowest")]
    [InlineData("appended")]
    [InlineData("truncated")]
    [InlineData("v2")]
    [InlineData("v4")]
    [InlineData("short")]
    [InlineData("denied")]
    [InlineData("expired")]
    public void BothWatermarksMustCoverExactlyThisWindow(string failure)
    {
        foreach (int when in new[] { 1, 2 })
        {
            var journal = new Journal();
            var request = journal.Request;
            journal.Query = (round, mark) =>
            {
                if (round != when) return (0, 80);
                switch (failure)
                {
                    case "rotated": WriteUInt64LittleEndian(mark, request.Journal ^ (1UL << 56)); break;
                    case "first": WriteInt64LittleEndian(mark.AsSpan(8), request.First + 8); break;
                    case "lowest": WriteInt64LittleEndian(mark.AsSpan(24), request.First + 8); break;
                    case "appended": WriteInt64LittleEndian(mark.AsSpan(16), request.End + 8); break;
                    case "truncated": WriteInt64LittleEndian(mark.AsSpan(16), request.End - 8); break;
                    case "v2": WriteUInt16LittleEndian(mark.AsSpan(58), 2); break;
                    case "v4": WriteUInt16LittleEndian(mark.AsSpan(56), 4); break;
                    case "short": return (0, 59);
                    case "denied": return (5, 0);
                    case "expired": journal.Expired = true; break;
                }
                return (0, 80);
            };
            Assert.False(journal.Verify(out bool denied));
            Assert.False(denied);
            Assert.Equal(when, journal.Queries);
            Assert.Equal(when - 1, journal.Reads);
        }
    }

    [Theory]
    [InlineData("short")]
    [InlineData("empty")]
    [InlineData("oversized")]
    [InlineData("stalled")]
    [InlineData("truncated")]
    [InlineData("denied")]
    [InlineData("invalid parameter")]
    [InlineData("exception")]
    [InlineData("expired")]
    [InlineData("late denial")]
    public void OnlyNamedReadAccessDeniedCanRequestApproval(string failure)
    {
        var journal = new Journal();
        journal.Read = (start, output) =>
        {
            switch (failure)
            {
                case "short": return (0, 7);
                case "empty": return (0, 8);
                case "oversized": return (0, output.Length + 1);
                case "stalled": WriteInt64LittleEndian(output, start); break;
                case "truncated": return (0, journal.Page.Length - 1);
                case "denied": return (5, 0);
                case "invalid parameter": return (87, 0);
                case "exception": throw new IOException();
                case "expired": journal.Expired = true; break;
                case "late denial": journal.Expired = true; return (5, 0);
            }
            return (0, journal.Page.Length);
        };
        Assert.False(journal.Verify(out bool denied));
        Assert.Equal(failure == "denied", denied);
        Assert.Equal(1, journal.Reads);
        Assert.Equal(1, journal.Queries);
    }

    private sealed class Journal
    {
        internal ReFSIndexHistoryRequest Request;
        internal readonly byte[] Page;
        internal int Queries, Reads;
        internal bool Expired;
        internal Func<int, byte[], (int Error, int Size)>? Query;
        internal Func<long, byte[], (int Error, int Size)>? Read;
        private byte[]? buffer;

        internal Journal() => (Request, Page) = IndexHistoryProofTests.Sample();

        internal bool Verify(out bool denied)
        {
            bool proven = UsnDevice.VerifyJournal(Request, Control, () => Expired, out denied);
            if (buffer != null) Assert.False(buffer.AsSpan().ContainsAnyExcept((byte)0));
            return proven;
        }

        private int Control(uint code, ReadOnlySpan<byte> input, byte[] output, out int size)
        {
            int error;
            if (code == 0x900f4)
            {
                Assert.True(input.IsEmpty);
                Queries++;
                WriteUInt64LittleEndian(output, Request.Journal);
                WriteInt64LittleEndian(output.AsSpan(8), Request.First);
                WriteInt64LittleEndian(output.AsSpan(16), Request.End);
                WriteInt64LittleEndian(output.AsSpan(24), Request.First);
                WriteUInt16LittleEndian(output.AsSpan(56), 2);
                WriteUInt16LittleEndian(output.AsSpan(58), 4);
                (error, size) = Query?.Invoke(Queries, output) ?? (0, 80);
                return error;
            }

            Assert.Equal(0x900bbu, code);
            Assert.Equal(48, input.Length);
            long start = ReadInt64LittleEndian(input);
            Assert.Equal(uint.MaxValue, ReadUInt32LittleEndian(input[8..]));
            Assert.False(input[12..32].ContainsAnyExcept((byte)0));
            Assert.Equal(Request.Journal, ReadUInt64LittleEndian(input[32..]));
            Assert.Equal(0x00030003u, ReadUInt32LittleEndian(input[40..]));
            Assert.Equal(0u, ReadUInt32LittleEndian(input[44..]));
            Assert.Equal(64 * 1024, output.Length);
            if (buffer == null) Assert.Equal(Request.First, start);
            else Assert.Same(buffer, output);
            buffer = output;
            Reads++;
            output.AsSpan().Fill(0xa5);
            Page.CopyTo(output, 0);
            (error, size) = Read?.Invoke(start, output) ?? (0, Page.Length);
            return error;
        }
    }
}
