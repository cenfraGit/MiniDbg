using System.Diagnostics;
using System.Runtime.InteropServices;

namespace MiniDbg.Interop;

public sealed record OsThread(uint Id, string? Name, TimeSpan Cpu, string State);

/// what the operating system knows about a process's threads. none of this needs the
/// target to be stopped, and it includes threads the runtime does not manage.
public static class OsThreads
{
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr OpenThread(uint access, bool inherit, uint threadId);

    [DllImport("kernel32.dll")]
    static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll")]
    static extern int GetThreadDescription(IntPtr thread, out IntPtr description);

    [DllImport("kernel32.dll")]
    static extern IntPtr LocalFree(IntPtr memory);

    public static List<OsThread> Read(uint pid)
    {
        var result = new List<OsThread>();
        try
        {
            using var process = Process.GetProcessById((int)pid);
            foreach (ProcessThread t in process.Threads)
            {
                var cpu = TimeSpan.Zero;
                var state = "?";
                try
                {
                    cpu = t.TotalProcessorTime;
                    state = t.ThreadState == System.Diagnostics.ThreadState.Wait
                        ? "wait " + t.WaitReason
                        : t.ThreadState.ToString().ToLowerInvariant();
                }
                catch { }

                result.Add(new OsThread((uint)t.Id, Describe((uint)t.Id), cpu, state));
            }
        }
        catch { }
        return result;
    }

    // the runtime names its own helper threads (".NET Finalizer" and friends) through
    // SetThreadDescription, which is where these labels come from
    static string? Describe(uint threadId)
    {
        const uint QueryLimitedInformation = 0x0800;
        var handle = OpenThread(QueryLimitedInformation, false, threadId);
        if (handle == IntPtr.Zero) return null;

        try
        {
            if (GetThreadDescription(handle, out var text) < 0 || text == IntPtr.Zero) return null;
            try
            {
                var name = Marshal.PtrToStringUni(text);
                return string.IsNullOrEmpty(name) ? null : name;
            }
            finally { LocalFree(text); }
        }
        finally { CloseHandle(handle); }
    }
}
