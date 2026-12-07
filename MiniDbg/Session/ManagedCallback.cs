using System.Runtime.InteropServices;
using MiniDbg.Interop;

namespace MiniDbg.Session;

// the runtime calls into this on its own debugger thread. every event leaves the
// debuggee stopped, so each handler must Continue or the target hangs forever.
// the one exception is Breakpoint, where staying stopped is the whole point.
[ComVisible(true)]
[ClassInterface(ClassInterfaceType.None)]
public sealed class ManagedCallback : ICorDebugManagedCallback, ICorDebugManagedCallback2
{
    readonly DebugSession _session;

    public ManagedCallback(DebugSession session) => _session = session;

    static void Trace(string what)
    {
        if (DebugSession.Verbose) Console.WriteLine($"[cb] {what}");
    }

    static void Resume(ICorDebugAppDomain ad)
    {
        try { ad.Continue(0); } catch (Exception ex) { Trace($"continue(ad) failed: {ex.Message}"); }
    }

    static void Resume(ICorDebugProcess p)
    {
        try { p.Continue(0); } catch (Exception ex) { Trace($"continue(proc) failed: {ex.Message}"); }
    }

    public void Breakpoint(ICorDebugAppDomain pAppDomain, ICorDebugThread pThread, ICorDebugBreakpoint pBreakpoint)
    {
        // deliberately does not continue on success. on failure it must, or the debuggee
        // is left stopped with nothing on the repl side waiting to resume it.
        try
        {
            // a disabled breakpoint, or a condition that did not hold, means carry on
            if (!_session.OnBreakpointHit(pAppDomain, pThread, pBreakpoint)) Resume(pAppDomain);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[minidbg] breakpoint handler failed: {ex.Message}");
            Resume(pAppDomain);
        }
    }

    public void StepComplete(ICorDebugAppDomain pAppDomain, ICorDebugThread pThread, ICorDebugStepper pStepper, int reason)
    {
        // same contract as Breakpoint: staying stopped is the point, but not if we threw
        try { if (!_session.OnStepComplete(pAppDomain, pThread, pStepper)) Resume(pAppDomain); }
        catch (Exception ex)
        {
            Console.WriteLine($"[minidbg] step handler failed: {ex.Message}");
            Resume(pAppDomain);
        }
    }

    public void CreateProcess(ICorDebugProcess pProcess)
    {
        Trace("CreateProcess");
        _session.SetProcess(pProcess);
        Resume(pProcess);
    }

    public void ExitProcess(ICorDebugProcess pProcess) => _session.OnExited();

    public void LoadModule(ICorDebugAppDomain pAppDomain, ICorDebugModule pModule)
    {
        Trace("LoadModule");
        try { _session.OnModuleLoaded(pModule); }
        catch (Exception ex) { Console.WriteLine($"[minidbg] module load error: {ex.Message}"); }
        Resume(pAppDomain);
    }

    public void CreateAppDomain(ICorDebugProcess pProcess, ICorDebugAppDomain pAppDomain)
    {
        Trace("CreateAppDomain");
        try { pAppDomain.Attach(); } catch (Exception ex) { Trace($"attach failed: {ex.Message}"); }
        Resume(pProcess);
    }

    public void DebuggerError(ICorDebugProcess pProcess, int errorHR, uint errorCode)
    {
        Console.WriteLine($"[minidbg] debugger error hr=0x{errorHR:X8} code={errorCode}");
        Resume(pProcess);
    }

    public void BreakpointSetError(ICorDebugAppDomain pAppDomain, ICorDebugThread pThread, ICorDebugBreakpoint pBreakpoint, uint dwError)
    {
        Console.WriteLine($"[minidbg] breakpoint set error {dwError}");
        Resume(pAppDomain);
    }

    // everything below is uninteresting for a minimal debugger: just keep going

    public void Break(ICorDebugAppDomain pAppDomain, ICorDebugThread pThread) => Resume(pAppDomain);
    // the v1 callback carries no detail; the v2 one below is the real handler
    public void Exception(ICorDebugAppDomain pAppDomain, ICorDebugThread pThread, int unhandled) => Resume(pAppDomain);
    public void EvalComplete(ICorDebugAppDomain pAppDomain, ICorDebugThread pThread, IntPtr pEval) => Resume(pAppDomain);
    public void EvalException(ICorDebugAppDomain pAppDomain, ICorDebugThread pThread, IntPtr pEval) => Resume(pAppDomain);
    public void CreateThread(ICorDebugAppDomain pAppDomain, ICorDebugThread thread) => Resume(pAppDomain);
    public void ExitThread(ICorDebugAppDomain pAppDomain, ICorDebugThread thread) => Resume(pAppDomain);
    public void UnloadModule(ICorDebugAppDomain pAppDomain, ICorDebugModule pModule) => Resume(pAppDomain);
    public void LoadClass(ICorDebugAppDomain pAppDomain, IntPtr c) => Resume(pAppDomain);
    public void UnloadClass(ICorDebugAppDomain pAppDomain, IntPtr c) => Resume(pAppDomain);
    public void LogMessage(ICorDebugAppDomain pAppDomain, ICorDebugThread pThread, int lLevel, string pLogSwitchName, string pMessage) => Resume(pAppDomain);
    public void LogSwitch(ICorDebugAppDomain pAppDomain, ICorDebugThread pThread, int lLevel, uint ulReason, string pLogSwitchName, string pParentName) => Resume(pAppDomain);
    public void ExitAppDomain(ICorDebugProcess pProcess, ICorDebugAppDomain pAppDomain) => Resume(pProcess);
    public void LoadAssembly(ICorDebugAppDomain pAppDomain, IntPtr pAssembly) => Resume(pAppDomain);
    public void UnloadAssembly(ICorDebugAppDomain pAppDomain, IntPtr pAssembly) => Resume(pAppDomain);
    public void ControlCTrap(ICorDebugProcess pProcess) => Resume(pProcess);
    public void NameChange(ICorDebugAppDomain pAppDomain, ICorDebugThread pThread) => Resume(pAppDomain);
    public void UpdateModuleSymbols(ICorDebugAppDomain pAppDomain, ICorDebugModule pModule, IntPtr pSymbolStream) => Resume(pAppDomain);
    public void EditAndContinueRemap(ICorDebugAppDomain pAppDomain, ICorDebugThread pThread, IntPtr pFunction, int fAccurate) => Resume(pAppDomain);

    // ICorDebugManagedCallback2
    public void FunctionRemapOpportunity(ICorDebugAppDomain pAppDomain, ICorDebugThread pThread, IntPtr pOldFunction, IntPtr pNewFunction, uint oldILOffset) => Resume(pAppDomain);
    public void CreateConnection(ICorDebugProcess pProcess, uint dwConnectionId, string pConnName) => Resume(pProcess);
    public void ChangeConnection(ICorDebugProcess pProcess, uint dwConnectionId) => Resume(pProcess);
    public void DestroyConnection(ICorDebugProcess pProcess, uint dwConnectionId) => Resume(pProcess);
    public void Exception(ICorDebugAppDomain pAppDomain, ICorDebugThread pThread, IntPtr pFrame, uint nOffset, int dwEventType, uint dwFlags)
    {
        try
        {
            // staying stopped is the point when we do surface one
            if (_session.OnException(pAppDomain, pThread, (CorDebugExceptionCallbackType)dwEventType)) return;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[minidbg] exception handler failed: {ex.Message}");
        }

        Resume(pAppDomain);
    }
    public void ExceptionUnwind(ICorDebugAppDomain pAppDomain, ICorDebugThread pThread, int dwEventType, uint dwFlags) => Resume(pAppDomain);
    public void FunctionRemapComplete(ICorDebugAppDomain pAppDomain, ICorDebugThread pThread, IntPtr pFunction) => Resume(pAppDomain);
    public void MDANotification(ICorDebugController pController, ICorDebugThread pThread, IntPtr pMDA)
    {
        try { pController.Continue(0); } catch { }
    }
}
