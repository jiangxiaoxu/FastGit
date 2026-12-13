using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace FastGit.Benchmarks;

// Git for Windows 的 PATH 入口通常是启动器. 在进程创建时加入独立 job,
// 消除 Process.Start 和 AssignProcessToJobObject 之间漏掉短命子进程的窗口.
public sealed class CommandMeasurement
{
    public int ExitCode { get; private set; }
    public double WallMs { get; private set; }
    public double LauncherCpuMs { get; private set; }
    public double? TreeCpuMs { get; private set; }
    public uint? TreeProcesses { get; private set; }
    public uint? ActiveProcesses { get; private set; }

    public static CommandMeasurement Run(ProcessStartInfo start, Stream stdout, Stream stderr, bool measureTree)
    {
        // 只有脚本内置的固定选项使用此入口. 用户指定的程序路径和工作目录单独传入.
        var command = new StringBuilder().Append('"').Append(start.FileName).Append('"');
        foreach (string argument in start.ArgumentList)
        {
            if (argument.Length == 0 || argument.Contains('"') || argument.Any(char.IsWhiteSpace))
                throw new ArgumentException("Expected a single fixed benchmark option.");
            command.Append(' ').Append(argument);
        }
        var variables = start.Environment.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .Select(pair => pair.Key + "=" + pair.Value);
        var environment = Encoding.Unicode.GetBytes(string.Join("\0", variables) + "\0\0");

        // 首次查询可能启动 FastGit 或 FSMonitor 常驻服务. 只给正式计时轮次创建 job,
        // 不设置任何资源上限或 KILL_ON_JOB_CLOSE, 不影响仍在运行的服务.
        using var job = measureTree ? CreateJobObjectW(IntPtr.Zero, IntPtr.Zero) : null;
        if (job != null && job.IsInvalid) throw new Win32Exception();
        using var input = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
        using var output = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
        using var error = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
        var info = new StartupInfoEx
        {
            Size = Marshal.SizeOf<StartupInfoEx>(),
            Flags = 0x100, // STARTF_USESTDHANDLES
            Input = input.ClientSafePipeHandle.DangerousGetHandle(),
            Output = output.ClientSafePipeHandle.DangerousGetHandle(),
            Error = error.ClientSafePipeHandle.DangerousGetHandle()
        };

        var timer = new Stopwatch();
        var handles = Launch(start, command, environment, ref info, job, timer);
        var sample = new CommandMeasurement();
        using (var process = new SafeProcessHandle(handles.Process, true))
        using (var thread = new SafeWaitHandle(handles.Thread, true))
        {
            input.DisposeLocalCopyOfClientHandle();
            input.Dispose();
            output.DisposeLocalCopyOfClientHandle();
            error.DisposeLocalCopyOfClientHandle();
            var drain = Task.WhenAll(output.CopyToAsync(stdout), error.CopyToAsync(stderr));
            Check(WaitForSingleObject(process, uint.MaxValue) == 0);
            drain.GetAwaiter().GetResult();
            timer.Stop();
            Check(GetExitCodeProcess(process, out int exitCode));
            Check(GetProcessTimes(process, out _, out _, out long kernel, out long user));
            sample.ExitCode = exitCode;
            sample.WallMs = timer.Elapsed.TotalMilliseconds;
            sample.LauncherCpuMs = TimeSpan.FromTicks(kernel + user).TotalMilliseconds;
        }

        if (job != null)
        {
            Check(QueryInformationJobObject(job, 1, out var usage, Marshal.SizeOf<JobAccounting>(), IntPtr.Zero));
            sample.TreeProcesses = usage.TotalProcesses;
            sample.ActiveProcesses = usage.ActiveProcesses;
            // 后台服务重启等场景会留下活跃子进程, 此时不把部分区间的 CPU 当作整棵树的 CPU.
            if (usage.ActiveProcesses == 0)
                sample.TreeCpuMs = TimeSpan.FromTicks(usage.User + usage.Kernel).TotalMilliseconds;
        }
        return sample;
    }

    private static ProcessInfo Launch(ProcessStartInfo start, StringBuilder command, byte[] environment,
        ref StartupInfoEx info, SafeFileHandle job, Stopwatch timer)
    {
        const int HandleList = 0x20002, JobList = 0x2000D;
        const int ExtendedStartupInfo = 0x80000, UnicodeEnvironment = 0x400;
        int count = job == null ? 1 : 2;
        IntPtr size = IntPtr.Zero;
        InitializeProcThreadAttributeList(IntPtr.Zero, count, 0, ref size);
        Check(size != IntPtr.Zero);
        // 属性值的内存必须保留到 DeleteProcThreadAttributeList. 只传递本次标准流句柄.
        int bytes = size.ToInt32();
        info.Attributes = Marshal.AllocHGlobal(checked(bytes + 4 * IntPtr.Size));
        bool initialized = false;
        try
        {
            Check(InitializeProcThreadAttributeList(info.Attributes, count, 0, ref size));
            initialized = true;
            var list = IntPtr.Add(info.Attributes, bytes);
            Marshal.WriteIntPtr(list, 0, info.Input);
            Marshal.WriteIntPtr(list, IntPtr.Size, info.Output);
            Marshal.WriteIntPtr(list, 2 * IntPtr.Size, info.Error);
            Check(UpdateProcThreadAttribute(info.Attributes, 0, (IntPtr)HandleList, list,
                (IntPtr)(3 * IntPtr.Size), IntPtr.Zero, IntPtr.Zero));
            if (job != null)
            {
                var slot = IntPtr.Add(list, 3 * IntPtr.Size);
                Marshal.WriteIntPtr(slot, job.DangerousGetHandle());
                Check(UpdateProcThreadAttribute(info.Attributes, 0, (IntPtr)JobList, slot,
                    (IntPtr)IntPtr.Size, IntPtr.Zero, IntPtr.Zero));
            }
            timer.Start();
            Check(CreateProcessW(start.FileName, command, IntPtr.Zero, IntPtr.Zero, true,
                ExtendedStartupInfo | UnicodeEnvironment, environment, start.WorkingDirectory, ref info, out var result));
            return result;
        }
        finally
        {
            if (initialized) DeleteProcThreadAttributeList(info.Attributes);
            Marshal.FreeHGlobal(info.Attributes);
        }
    }

    private static void Check(bool success)
    {
        if (!success) throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx
    {
        public int Size;
        public IntPtr Reserved, Desktop, Title;
        public int X, Y, Width, Height, XChars, YChars, FillAttribute, Flags;
        public short ShowWindow, ReservedSize;
        public IntPtr ReservedBytes, Input, Output, Error, Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInfo
    {
        public IntPtr Process, Thread;
        public int ProcessId, ThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobAccounting
    {
        public long User, Kernel, PeriodUser, PeriodKernel;
        public uint PageFaults, TotalProcesses, ActiveProcesses, TerminatedProcesses;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeFileHandle CreateJobObjectW(IntPtr attributes, IntPtr name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref IntPtr size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(IntPtr list, int flags, IntPtr attribute, IntPtr value,
        IntPtr size, IntPtr previous, IntPtr outputSize);

    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(IntPtr list);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool CreateProcessW(string file, StringBuilder command, IntPtr processAttributes,
        IntPtr threadAttributes, bool inheritHandles, int flags, byte[] environment, string directory,
        ref StartupInfoEx start, out ProcessInfo result);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(SafeProcessHandle process, out int exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessTimes(SafeProcessHandle process, out long creation, out long exit,
        out long kernel, out long user);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool QueryInformationJobObject(SafeFileHandle job, int informationClass,
        out JobAccounting usage, int length, IntPtr returned);
}
