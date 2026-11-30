using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace CryptoScript.Model.Planning;

internal static class WorkerResources
{
    // Qualification values, not public source limits. A worker has no script execution path.
    private const uint RequiredJobFlags = 0x2000 | 0x100 | 0x8 | 0x2; // kill on close, process memory, one active process, CPU time
    private const int MemoryBytes = 384 * 1024 * 1024;
    internal static IDisposable? Attach(Process child)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var job = CreateJobObjectW(IntPtr.Zero,null);
        if (job.IsInvalid) throw new InvalidOperationException("Analysis job unavailable.");
        try
        {
            var limits = new ExtendedLimits();
            limits.Basic.Flags = RequiredJobFlags;
            limits.Basic.ActiveProcesses = 1;
            limits.Basic.ProcessTime = TimeSpan.FromSeconds(15).Ticks;
            limits.ProcessMemory = MemoryBytes;
            if (!SetInformationJobObject(job,9,ref limits,(uint)Marshal.SizeOf<ExtendedLimits>()) ||
                !AssignProcessToJobObject(job,child.Handle)) throw new InvalidOperationException("Analysis job limit unavailable.");
            return job;
        }
        catch { job.Dispose(); throw; }
    }

    internal static bool ConstrainChild()
    {
        using var self = Process.GetCurrentProcess();
        if (OperatingSystem.IsWindows())
            return QueryInformationJobObject(IntPtr.Zero, 9, out var limits, (uint)Marshal.SizeOf<ExtendedLimits>(), IntPtr.Zero)
                && (limits.Basic.Flags & RequiredJobFlags) == RequiredJobFlags && limits.Basic.ActiveProcesses == 1
                && limits.Basic.ProcessTime > 0 && limits.Basic.ProcessTime <= TimeSpan.FromSeconds(15).Ticks
                && limits.ProcessMemory is > 0 and <= MemoryBytes;
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return false;
        if (!int.TryParse(Environment.GetEnvironmentVariable("CWB_ANALYSIS_PARENT_PID"), out int parent) ||
            parent <= 1 || getppid() != parent) return false;
        if (OperatingSystem.IsLinux())
        {
            const int setParentDeathSignal = 1, killSignal = 9;
            if (prctl(setParentDeathSignal, killSignal, 0, 0, 0) != 0) return false;
        }
        else if (!MonitorDarwinParent(parent)) return false;
        if (getppid() != parent) return false;
        // The CLR already reserved its heap. Cap further virtual-address growth as well as the managed heap.
        int addressSpace = OperatingSystem.IsMacOS() ? 5 : 9;
        ulong mapped = (ulong)self.VirtualMemorySize64;
        return mapped > 0 && Limit(addressSpace,checked(mapped+MemoryBytes)) && Limit(0,15);
    }

    // Register synchronously before accepting a frame. The queue belongs to this short-lived child.
    private static bool MonitorDarwinParent(int parent)
    {
        int queue = kqueue();
        if (queue < 0) return false;
        var change = new KernelEvent { Ident = (nuint)parent, Filter = -5, Flags = 0x11, FilterFlags = 0x80000000 };
        if (RegisterEvent(queue, ref change, 1, IntPtr.Zero, 0, IntPtr.Zero) != 0)
        {
            close(queue);
            return false;
        }
        var watcher = new Thread(() =>
        {
            // An unexpected watcher failure also closes the worker. No processing can continue unsupervised.
            WaitEvent(queue, IntPtr.Zero, 0, out _, 1, IntPtr.Zero);
            Environment.Exit(25);
        }) { IsBackground = true };
        watcher.Start();
        return true;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct KernelEvent
    {
        internal nuint Ident; internal short Filter; internal ushort Flags; internal uint FilterFlags;
        internal nint Data; internal IntPtr UserData;
    }

    [DllImport("libc")] private static extern int getppid();
    [DllImport("libc")] private static extern int prctl(int option, nint a, nint b, nint c, nint d);
    [DllImport("libc")] private static extern int kqueue();
    [DllImport("libc")] private static extern int close(int descriptor);
    [DllImport("libc", EntryPoint = "kevent")] private static extern int RegisterEvent(int queue, ref KernelEvent input,
        int changes, IntPtr output, int events, IntPtr timeout);
    [DllImport("libc", EntryPoint = "kevent")] private static extern int WaitEvent(int queue, IntPtr input,
        int changes, out KernelEvent output, int events, IntPtr timeout);

    private static bool Limit(int resource, ulong value)
    {
        if (getrlimit(resource,out var old) != 0) return false;
        var limit = new ResourceLimit { Soft=Math.Min(value,old.Soft),Hard=Math.Min(value,old.Hard) };
        return setrlimit(resource,ref limit) == 0;
    }

    [StructLayout(LayoutKind.Sequential)] private struct ResourceLimit { public ulong Soft, Hard; }
    [StructLayout(LayoutKind.Sequential)] private struct BasicLimits
    {
        public long ProcessTime, JobTime; public uint Flags; public nuint MinWorkingSet, MaxWorkingSet;
        public uint ActiveProcesses; public nuint Affinity; public uint Priority, Scheduling;
    }
    [StructLayout(LayoutKind.Sequential)] private struct ExtendedLimits
    {
        public BasicLimits Basic;
        public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes;
        public nuint ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }

    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
    private static extern SafeFileHandle CreateJobObjectW(IntPtr attributes,string? name);
    [DllImport("kernel32.dll")] private static extern bool AssignProcessToJobObject(SafeFileHandle job,IntPtr process);
    [DllImport("kernel32.dll")] private static extern bool SetInformationJobObject(SafeFileHandle job,int kind,
        ref ExtendedLimits limits,uint length);
    [DllImport("kernel32.dll")] private static extern bool QueryInformationJobObject(IntPtr job, int kind,
        out ExtendedLimits limits, uint length, IntPtr returnedLength);
    [DllImport("libc")] private static extern int getrlimit(int resource,out ResourceLimit result);
    [DllImport("libc")] private static extern int setrlimit(int resource,ref ResourceLimit limit);
}
