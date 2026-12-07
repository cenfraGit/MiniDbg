using System.Diagnostics;
using System.Runtime.InteropServices;

namespace MiniDbg.Interop;

/// the private working set is what task manager's Memory column shows: pages only this
/// process uses. the plain working set also counts shared pages such as the runtime's own
/// dlls, so it is always bigger and does not match what people compare it against.
public static class ProcessMemory
{
    // PROCESS_MEMORY_COUNTERS_EX2, which windows 10 2004 and later fill in
    [StructLayout(LayoutKind.Sequential)]
    struct Counters
    {
        public uint Cb, PageFaultCount;
        public nuint PeakWorkingSetSize, WorkingSetSize,
            QuotaPeakPagedPoolUsage, QuotaPagedPoolUsage,
            QuotaPeakNonPagedPoolUsage, QuotaNonPagedPoolUsage,
            PagefileUsage, PeakPagefileUsage, PrivateUsage, PrivateWorkingSetSize;
        public ulong SharedCommitUsage;
    }

    [DllImport("kernel32.dll", EntryPoint = "K32GetProcessMemoryInfo")]
    static extern bool GetProcessMemoryInfo(IntPtr process, ref Counters counters, uint size);

    public static long? PrivateWorkingSet(Process process)
    {
        try
        {
            var counters = new Counters { Cb = (uint)Marshal.SizeOf<Counters>() };
            return GetProcessMemoryInfo(process.Handle, ref counters, counters.Cb)
                ? (long)counters.PrivateWorkingSetSize
                : null;
        }
        catch { return null; }
    }
}
