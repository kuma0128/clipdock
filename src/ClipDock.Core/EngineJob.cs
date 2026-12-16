using System.Diagnostics;
using System.Runtime.InteropServices;

namespace ClipDock.Core;

// Windows ends the engine together with ClipDock, however that ends. One that went on after a crash would keep its files
// open, and the retry at the next launch would fail on them.
public static class EngineJob
{
    private const int ExtendedLimitInformation = 9;
    private const uint KillOnJobClose = 0x2000;
    // Never closed by ClipDock: the system closes it with the process.
    private static readonly nint Job = OperatingSystem.IsWindows() ? Create() : 0;

    private static nint Create()
    {
        var job = CreateJobObject(0, null);
        if (job == 0) return 0;
        var limits = new ExtendedLimits { Basic = new BasicLimits { LimitFlags = KillOnJobClose } };
        return SetInformationJobObject(job, ExtendedLimitInformation, ref limits, Marshal.SizeOf<ExtendedLimits>()) ? job : 0;
    }

    // Right after the start, before the engine has started anything itself; what it starts later belongs to the job as well.
    public static void Add(Process engine)
    {
        if (Job == 0) return;
        try { AssignProcessToJobObject(Job, engine.Handle); }
        catch (InvalidOperationException) { /* It has ended already. */ }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimits
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass, SchedulingClass;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimits
    {
        public BasicLimits Basic;
        public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes;
        public nuint ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }
    [DllImport("kernel32.dll", EntryPoint = "CreateJobObjectW", CharSet = CharSet.Unicode)] private static extern nint CreateJobObject(nint security, string? name);
    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetInformationJobObject(nint job, int kind, ref ExtendedLimits limits, int size);
    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool AssignProcessToJobObject(nint job, nint process);
}
