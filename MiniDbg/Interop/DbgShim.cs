using System.Runtime.InteropServices;
using System.Text;

namespace MiniDbg.Interop;

// dbgshim.dll is the launcher shim shipped by the runtime. it can start a process
// suspended and tell us the moment a clr appears inside it, handing back ICorDebug.
public static class DbgShim
{
    const string Lib = "dbgshim";

    // called on a dbgshim worker thread once the runtime in the target is ready
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    public delegate void RuntimeStartupCallback(IntPtr pCordb, IntPtr parameter, int hr);

    [DllImport(Lib, CharSet = CharSet.Unicode, PreserveSig = true)]
    public static extern int CreateProcessForLaunch(
        string lpCommandLine,
        bool bSuspendProcess,
        IntPtr lpEnvironment,
        string? lpCurrentDirectory,
        out uint pProcessId,
        out IntPtr pResumeHandle);

    [DllImport(Lib, PreserveSig = true)]
    public static extern int ResumeProcess(IntPtr hResumeHandle);

    [DllImport(Lib, PreserveSig = true)]
    public static extern int CloseResumeHandle(IntPtr hResumeHandle);

    [DllImport(Lib, PreserveSig = true)]
    public static extern int RegisterForRuntimeStartup(
        uint dwProcessId,
        RuntimeStartupCallback pfnCallback,
        IntPtr parameter,
        out IntPtr ppUnregisterToken);

    [DllImport(Lib, PreserveSig = true)]
    public static extern int UnregisterForRuntimeStartup(IntPtr pUnregisterToken);

    // "K=V\0K=V\0\0". the encoding is not a free choice: dbgshim calls CreateProcessW
    // without CREATE_UNICODE_ENVIRONMENT, so its block must be single-byte or the call
    // fails with ERROR_INVALID_PARAMETER. our own launcher does pass that flag, so it
    // needs utf-16. caller frees with Marshal.FreeHGlobal.
    public static IntPtr BuildEnvironmentBlock(IDictionary<string, string> vars, bool unicode = false)
    {
        var sb = new StringBuilder();
        foreach (var kv in vars)
        {
            if (string.IsNullOrEmpty(kv.Key) || kv.Key.Contains('=')) continue;
            sb.Append(kv.Key).Append('=').Append(kv.Value).Append('\0');
        }
        sb.Append('\0');

        if (unicode) return Marshal.StringToHGlobalUni(sb.ToString());

        var bytes = Encoding.UTF8.GetBytes(sb.ToString());
        var ptr = Marshal.AllocHGlobal(bytes.Length);
        Marshal.Copy(bytes, 0, ptr, bytes.Length);
        return ptr;
    }

    public static void ThrowIfFailed(int hr, string what)
    {
        if (hr < 0) throw new InvalidOperationException($"{what} failed with hr=0x{hr:X8}");
    }
}
