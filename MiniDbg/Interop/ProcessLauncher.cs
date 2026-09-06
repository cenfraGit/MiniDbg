using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace MiniDbg.Interop;

/// starts the debuggee suspended with its stdio on pipes we own.
///
/// dbgshim's CreateProcessForLaunch takes no STARTUPINFO, so it cannot redirect the
/// child's handles - the child just inherits our console. doing the CreateProcess call
/// ourselves is the only way to separate program output from debugger output, and to
/// feed the program stdin. dbgshim is still used for the runtime-startup notification;
/// only the process creation moves here.
public sealed class LaunchedProcess : IDisposable
{
    public uint Pid { get; init; }
    public StreamReader? StdOut { get; init; }
    public StreamReader? StdErr { get; init; }
    public StreamWriter? StdIn { get; init; }

    internal IntPtr ProcessHandle { get; init; }
    internal IntPtr ThreadHandle { get; init; }

    public void Resume()
    {
        if (ThreadHandle != IntPtr.Zero && ProcessLauncher.ResumeThread(ThreadHandle) == unchecked((uint)-1))
            throw new InvalidOperationException($"ResumeThread failed: {Marshal.GetLastWin32Error()}");
    }

    public void Dispose()
    {
        StdOut?.Dispose();
        StdErr?.Dispose();
        try { StdIn?.Dispose(); } catch { }
        if (ThreadHandle != IntPtr.Zero) ProcessLauncher.CloseHandle(ThreadHandle);
        if (ProcessHandle != IntPtr.Zero) ProcessLauncher.CloseHandle(ProcessHandle);
    }
}

public static class ProcessLauncher
{
    const uint CREATE_SUSPENDED = 0x00000004;
    const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
    const uint STARTF_USESTDHANDLES = 0x00000100;
    const uint HANDLE_FLAG_INHERIT = 0x00000001;

    [StructLayout(LayoutKind.Sequential)]
    struct SECURITY_ATTRIBUTES
    {
        public int nLength;
        public IntPtr lpSecurityDescriptor;
        public int bInheritHandle;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct STARTUPINFO
    {
        public int cb;
        public IntPtr lpReserved, lpDesktop, lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute;
        public uint dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PROCESS_INFORMATION
    {
        public IntPtr hProcess, hThread;
        public uint dwProcessId, dwThreadId;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CreateProcessW(
        string? lpApplicationName,
        System.Text.StringBuilder lpCommandLine,
        IntPtr lpProcessAttributes,
        IntPtr lpThreadAttributes,
        bool bInheritHandles,
        uint dwCreationFlags,
        IntPtr lpEnvironment,
        string? lpCurrentDirectory,
        ref STARTUPINFO lpStartupInfo,
        out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CreatePipe(out IntPtr hReadPipe, out IntPtr hWritePipe, ref SECURITY_ATTRIBUTES sa, uint nSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetHandleInformation(IntPtr hObject, uint dwMask, uint dwFlags);

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern uint ResumeThread(IntPtr hThread);

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern bool CloseHandle(IntPtr hObject);

    public static LaunchedProcess Start(
        string commandLine,
        string workingDirectory,
        IDictionary<string, string> environment,
        bool redirectStdio)
    {
        IntPtr outRead = default, outWrite = default;
        IntPtr errRead = default, errWrite = default;
        IntPtr inRead = default, inWrite = default;

        var sa = new SECURITY_ATTRIBUTES
        {
            nLength = Marshal.SizeOf<SECURITY_ATTRIBUTES>(),
            bInheritHandle = 1,
        };

        var si = new STARTUPINFO();
        si.cb = Marshal.SizeOf<STARTUPINFO>();

        if (redirectStdio)
        {
            if (!CreatePipe(out outRead, out outWrite, ref sa, 0)) throw Win32("CreatePipe(stdout)");
            if (!CreatePipe(out errRead, out errWrite, ref sa, 0)) throw Win32("CreatePipe(stderr)");
            if (!CreatePipe(out inRead, out inWrite, ref sa, 0)) throw Win32("CreatePipe(stdin)");

            // our ends must not leak into the child, or the pipes never report eof
            SetHandleInformation(outRead, HANDLE_FLAG_INHERIT, 0);
            SetHandleInformation(errRead, HANDLE_FLAG_INHERIT, 0);
            SetHandleInformation(inWrite, HANDLE_FLAG_INHERIT, 0);

            si.dwFlags = STARTF_USESTDHANDLES;
            si.hStdOutput = outWrite;
            si.hStdError = errWrite;
            si.hStdInput = inRead;
        }

        // we call CreateProcessW ourselves here, so unlike the dbgshim path the
        // environment block is utf-16 and needs CREATE_UNICODE_ENVIRONMENT
        var envBlock = DbgShim.BuildEnvironmentBlock(environment, unicode: true);

        try
        {
            // lpCommandLine is written to in place by CreateProcessW, so it cannot be a
            // literal string; a StringBuilder gives it a writable buffer
            var cmd = new System.Text.StringBuilder(commandLine, commandLine.Length + 1);

            var ok = CreateProcessW(
                null, cmd, IntPtr.Zero, IntPtr.Zero,
                bInheritHandles: redirectStdio,
                dwCreationFlags: CREATE_SUSPENDED | CREATE_UNICODE_ENVIRONMENT,
                lpEnvironment: envBlock,
                lpCurrentDirectory: workingDirectory,
                ref si,
                out var pi);

            if (!ok) throw Win32("CreateProcess");

            if (redirectStdio)
            {
                // the child owns the write ends now; if we keep them open we never see eof
                CloseHandle(outWrite);
                CloseHandle(errWrite);
                CloseHandle(inRead);
            }

            return new LaunchedProcess
            {
                Pid = pi.dwProcessId,
                ProcessHandle = pi.hProcess,
                ThreadHandle = pi.hThread,
                StdOut = redirectStdio ? Reader(outRead) : null,
                StdErr = redirectStdio ? Reader(errRead) : null,
                StdIn = redirectStdio ? Writer(inWrite) : null,
            };
        }
        finally
        {
            Marshal.FreeHGlobal(envBlock);
        }
    }

    static StreamReader Reader(IntPtr handle) =>
        new(new FileStream(new SafeFileHandle(handle, ownsHandle: true), FileAccess.Read),
            System.Text.Encoding.UTF8);

    static StreamWriter Writer(IntPtr handle) =>
        new(new FileStream(new SafeFileHandle(handle, ownsHandle: true), FileAccess.Write),
            System.Text.Encoding.UTF8) { AutoFlush = true };

    static Exception Win32(string what) =>
        new InvalidOperationException($"{what} failed: win32 error {Marshal.GetLastWin32Error()}");
}
