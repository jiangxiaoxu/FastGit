using static System.Buffers.Binary.BinaryPrimitives;

namespace FastGit;

public sealed class CpuAffinityTests
{
    // A single Windows x64 RelationProcessorCore record. Include SMT
    // siblings, non-contiguous CPU numbers and nonzero lowest classes.
    private static byte[] Core(byte level, ulong mask)
    {
        byte[] record = new byte[48];
        WriteInt32LittleEndian(record.AsSpan(4), record.Length);
        record[9] = level;
        record[30] = 1;
        WriteUInt64LittleEndian(record.AsSpan(32), mask);
        return record;
    }

    [Theory]
    [InlineData(255, 133)]
    [InlineData(14, 4)]
    [InlineData(128, 128)]
    [InlineData(122, 0)]
    [InlineData(0, 0)]
    public void IntersectsOnlyTheLowestSystemClass(int allowed, int expected)
    {
        byte[] cores = [.. Core(7, 10), .. Core(2, 5), .. Core(4, 112), .. Core(2, 128)];
        Assert.Equal((nuint)expected, CpuAffinity.EfficiencyMask(cores, (nuint)allowed));
    }

    [Fact]
    public void LeavesAmbiguousOrIncompleteTopologiesAlone()
    {
        byte[] same = [.. Core(4, 1), .. Core(4, 2)];
        Assert.Equal((nuint)0, CpuAffinity.EfficiencyMask(same, 3));
        byte[] cores = [.. Core(1, 1), .. Core(0, 2)];
        Assert.Equal((nuint)0, CpuAffinity.EfficiencyMask(cores[..^1], 3));
        cores[40] = 1;
        Assert.Equal((nuint)0, CpuAffinity.EfficiencyMask(cores, 3));
        cores[40] = 0;
        cores[30] = 2;
        Assert.Equal((nuint)0, CpuAffinity.EfficiencyMask(cores, 3));
    }
}
