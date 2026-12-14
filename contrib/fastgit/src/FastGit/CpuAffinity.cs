using System.Runtime.InteropServices;
using static System.Buffers.Binary.BinaryPrimitives;

namespace FastGit;

internal static unsafe partial class CpuAffinity
{
    // A process mask describes only one group. Report what Windows
    // actually granted, including any narrower mask inherited at launch.
    private static nuint Allowed() =>
        OperatingSystem.IsWindows() && GetActiveProcessorGroupCount() == 1 &&
        GetProcessAffinityMask(GetCurrentProcess(), out var mask, out _) != 0
            ? mask : 0;

    internal static (string? Mask, bool? EfficiencyOnly) Current()
    {
        nuint mask = Allowed();
        if (mask == 0) return default;
        nuint efficient = ReadEfficiencyMask(nuint.MaxValue);
        return ($"0x{mask:X}", efficient == 0 ? null : (mask & efficient) == mask);
    }

    // Packaged Git already applies this policy in fastgit_initialize().
    // The standalone frontend has no native Git parent. Narrow its mask
    // before launching any readers or the daemon so both inherit it.
    internal static void ConfigureStandalone()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("FASTGIT_AFFINITY"),
                "efficiency", StringComparison.OrdinalIgnoreCase))
            return;
        nuint allowed = Allowed();
        nuint limit = ReadEfficiencyMask(allowed);
        if (limit != 0 && limit != allowed)
            SetProcessAffinityMask(GetCurrentProcess(), limit);
    }

    private static nuint ReadEfficiencyMask(nuint allowed)
    {
        if (allowed == 0 || !Environment.Is64BitProcess) return 0;
        const int processorCore = 0;
        uint size = 64 * CoreSize;
        byte* data = stackalloc byte[(int)size];
        if (GetLogicalProcessorInformationEx(processorCore, data, ref size) == 0)
            return 0;
        return EfficiencyMask(new(data, (int)size), allowed);
    }

    // Windows x64 SYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX with one
    // PROCESSOR_RELATIONSHIP and its GROUP_AFFINITY.
    private const int CoreSize = 48;
    internal static nuint EfficiencyMask(ReadOnlySpan<byte> cores, nuint allowed)
    {
        byte lowest = byte.MaxValue, highest = 0;
        nuint mask = 0;
        while (!cores.IsEmpty)
        {
            if (cores.Length < CoreSize || ReadUInt32LittleEndian(cores) != 0 ||
                ReadUInt16LittleEndian(cores[30..]) != 1 ||
                ReadUInt16LittleEndian(cores[40..]) != 0) return 0;
            int size = ReadInt32LittleEndian(cores[4..]);
            if (size < CoreSize || size > cores.Length) return 0;
            byte level = cores[9];
            if (level < lowest)
            {
                lowest = level;
                mask = 0;
            }
            if (level == lowest) mask |= (nuint)ReadUInt64LittleEndian(cores[32..]);
            highest = Math.Max(highest, level);
            cores = cores[size..];
        }
        return lowest < highest ? mask & allowed : 0;
    }

    [LibraryImport("kernel32.dll")]
    private static partial ushort GetActiveProcessorGroupCount();

    [LibraryImport("kernel32.dll")]
    private static partial nint GetCurrentProcess();

    [LibraryImport("kernel32.dll")]
    private static partial int GetProcessAffinityMask(nint process,
        out nuint allowed, out nuint system);

    [LibraryImport("kernel32.dll")]
    private static partial int SetProcessAffinityMask(nint process, nuint mask);

    [LibraryImport("kernel32.dll")]
    private static partial int GetLogicalProcessorInformationEx(int relationship,
        byte* buffer, ref uint length);
}
