using System.Runtime.InteropServices;

namespace MiniDbg.Interop;

// subset of cordebug.idl. every interface is declared flat: inherited methods are
// repeated in vtable order first, because com interop in c# does not inherit vtable
// slots. slots we never call are declared as _Unused placeholders to keep the layout.

public enum CorElementType
{
    Void = 0x01, Boolean = 0x02, Char = 0x03, I1 = 0x04, U1 = 0x05,
    I2 = 0x06, U2 = 0x07, I4 = 0x08, U4 = 0x09, I8 = 0x0a, U8 = 0x0b,
    R4 = 0x0c, R8 = 0x0d, String = 0x0e, Ptr = 0x0f, ByRef = 0x10,
    ValueType = 0x11, Class = 0x12, Var = 0x13, Array = 0x14,
    GenericInst = 0x15, TypedByRef = 0x16, I = 0x18, U = 0x19,
    FnPtr = 0x1b, Object = 0x1c, SzArray = 0x1d, MVar = 0x1e,
}

public enum CorDebugThreadState { Run = 0, Suspend = 1 }

public enum CorDebugExceptionCallbackType
{
    FirstChance = 1,
    UserFirstChance = 2,
    CatchHandlerFound = 3,
    Unhandled = 4,
}

[ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[Guid("3d6f5f61-7538-11d3-8d5b-00104b35e7ef")]
public interface ICorDebug
{
    void Initialize();
    void Terminate();
    void SetManagedHandler([MarshalAs(UnmanagedType.Interface)] ICorDebugManagedCallback pCallback);
    void SetUnmanagedHandler(IntPtr pCallback);
    void _UnusedCreateProcess();
    void DebugActiveProcess(uint id, int win32Attach, [MarshalAs(UnmanagedType.Interface)] out ICorDebugProcess ppProcess);
    void _UnusedEnumerateProcesses();
    void GetProcess(uint dwProcessId, [MarshalAs(UnmanagedType.Interface)] out ICorDebugProcess ppProcess);
    void _UnusedCanLaunchOrAttach();
}

[ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[Guid("3d6f5f60-7538-11d3-8d5b-00104b35e7ef")]
public interface ICorDebugManagedCallback
{
    void Breakpoint(ICorDebugAppDomain pAppDomain, ICorDebugThread pThread, ICorDebugBreakpoint pBreakpoint);
    void StepComplete(ICorDebugAppDomain pAppDomain, ICorDebugThread pThread, ICorDebugStepper pStepper, int reason);
    void Break(ICorDebugAppDomain pAppDomain, ICorDebugThread pThread);
    void Exception(ICorDebugAppDomain pAppDomain, ICorDebugThread pThread, int unhandled);
    void EvalComplete(ICorDebugAppDomain pAppDomain, ICorDebugThread pThread, IntPtr pEval);
    void EvalException(ICorDebugAppDomain pAppDomain, ICorDebugThread pThread, IntPtr pEval);
    void CreateProcess(ICorDebugProcess pProcess);
    void ExitProcess(ICorDebugProcess pProcess);
    void CreateThread(ICorDebugAppDomain pAppDomain, ICorDebugThread thread);
    void ExitThread(ICorDebugAppDomain pAppDomain, ICorDebugThread thread);
    void LoadModule(ICorDebugAppDomain pAppDomain, ICorDebugModule pModule);
    void UnloadModule(ICorDebugAppDomain pAppDomain, ICorDebugModule pModule);
    void LoadClass(ICorDebugAppDomain pAppDomain, IntPtr c);
    void UnloadClass(ICorDebugAppDomain pAppDomain, IntPtr c);
    void DebuggerError(ICorDebugProcess pProcess, int errorHR, uint errorCode);
    void LogMessage(ICorDebugAppDomain pAppDomain, ICorDebugThread pThread, int lLevel,
        [MarshalAs(UnmanagedType.LPWStr)] string pLogSwitchName,
        [MarshalAs(UnmanagedType.LPWStr)] string pMessage);
    void LogSwitch(ICorDebugAppDomain pAppDomain, ICorDebugThread pThread, int lLevel, uint ulReason,
        [MarshalAs(UnmanagedType.LPWStr)] string pLogSwitchName,
        [MarshalAs(UnmanagedType.LPWStr)] string pParentName);
    void CreateAppDomain(ICorDebugProcess pProcess, ICorDebugAppDomain pAppDomain);
    void ExitAppDomain(ICorDebugProcess pProcess, ICorDebugAppDomain pAppDomain);
    void LoadAssembly(ICorDebugAppDomain pAppDomain, IntPtr pAssembly);
    void UnloadAssembly(ICorDebugAppDomain pAppDomain, IntPtr pAssembly);
    void ControlCTrap(ICorDebugProcess pProcess);
    void NameChange(ICorDebugAppDomain pAppDomain, ICorDebugThread pThread);
    void UpdateModuleSymbols(ICorDebugAppDomain pAppDomain, ICorDebugModule pModule, IntPtr pSymbolStream);
    void EditAndContinueRemap(ICorDebugAppDomain pAppDomain, ICorDebugThread pThread, IntPtr pFunction, int fAccurate);
    void BreakpointSetError(ICorDebugAppDomain pAppDomain, ICorDebugThread pThread, ICorDebugBreakpoint pBreakpoint, uint dwError);
}

[ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[Guid("250E5EEA-DB5C-4C76-B6F3-8C46F12E3203")]
public interface ICorDebugManagedCallback2
{
    void FunctionRemapOpportunity(ICorDebugAppDomain pAppDomain, ICorDebugThread pThread, IntPtr pOldFunction, IntPtr pNewFunction, uint oldILOffset);
    void CreateConnection(ICorDebugProcess pProcess, uint dwConnectionId, [MarshalAs(UnmanagedType.LPWStr)] string pConnName);
    void ChangeConnection(ICorDebugProcess pProcess, uint dwConnectionId);
    void DestroyConnection(ICorDebugProcess pProcess, uint dwConnectionId);
    void Exception(ICorDebugAppDomain pAppDomain, ICorDebugThread pThread, IntPtr pFrame, uint nOffset, int dwEventType, uint dwFlags);
    void ExceptionUnwind(ICorDebugAppDomain pAppDomain, ICorDebugThread pThread, int dwEventType, uint dwFlags);
    void FunctionRemapComplete(ICorDebugAppDomain pAppDomain, ICorDebugThread pThread, IntPtr pFunction);
    void MDANotification(ICorDebugController pController, ICorDebugThread pThread, IntPtr pMDA);
}

[ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[Guid("3d6f5f62-7538-11d3-8d5b-00104b35e7ef")]
public interface ICorDebugController
{
    void Stop(uint dwTimeoutIgnored);
    void Continue(int fIsOutOfBand);
    void IsRunning(out int pbRunning);
    void HasQueuedCallbacks(ICorDebugThread? pThread, out int pbQueued);
    void EnumerateThreads(out ICorDebugThreadEnum ppThreads);
    void SetAllThreadsDebugState(CorDebugThreadState state, ICorDebugThread? pExceptThisThread);
    void Detach();
    void Terminate(uint exitCode);
    void _UnusedCanCommitChanges();
    void _UnusedCommitChanges();
}

[ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[Guid("3d6f5f64-7538-11d3-8d5b-00104b35e7ef")]
public interface ICorDebugProcess
{
    // ICorDebugController
    void Stop(uint dwTimeoutIgnored);
    void Continue(int fIsOutOfBand);
    void IsRunning(out int pbRunning);
    void HasQueuedCallbacks(ICorDebugThread? pThread, out int pbQueued);
    void EnumerateThreads(out ICorDebugThreadEnum ppThreads);
    void SetAllThreadsDebugState(CorDebugThreadState state, ICorDebugThread? pExceptThisThread);
    void Detach();
    void Terminate(uint exitCode);
    void _UnusedCanCommitChanges();
    void _UnusedCommitChanges();
    // ICorDebugProcess
    void GetID(out uint pdwProcessId);
    void _UnusedGetHandle();
    void GetThread(uint dwThreadId, out ICorDebugThread ppThread);
    void _UnusedEnumerateObjects();
    void _UnusedIsTransitionStub();
    void _UnusedIsOSSuspended();
    void _UnusedGetThreadContext();
    void _UnusedSetThreadContext();
    void _UnusedReadMemory();
    void _UnusedWriteMemory();
    void _UnusedClearCurrentException();
    void _UnusedEnableLogMessages();
    void _UnusedModifyLogSwitch();
    void _UnusedEnumerateAppDomains();
    void _UnusedGetObject();
    void _UnusedThreadForFiberCookie();
    void _UnusedGetHelperThreadID();
}

[ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[Guid("3d6f5f63-7538-11d3-8d5b-00104b35e7ef")]
public interface ICorDebugAppDomain
{
    // ICorDebugController
    void Stop(uint dwTimeoutIgnored);
    void Continue(int fIsOutOfBand);
    void IsRunning(out int pbRunning);
    void HasQueuedCallbacks(ICorDebugThread? pThread, out int pbQueued);
    void EnumerateThreads(out ICorDebugThreadEnum ppThreads);
    void SetAllThreadsDebugState(CorDebugThreadState state, ICorDebugThread? pExceptThisThread);
    void Detach();
    void Terminate(uint exitCode);
    void _UnusedCanCommitChanges();
    void _UnusedCommitChanges();
    // ICorDebugAppDomain
    void GetProcess(out ICorDebugProcess ppProcess);
    void _UnusedEnumerateAssemblies();
    void _UnusedGetModuleFromMetaDataInterface();
    void _UnusedEnumerateBreakpoints();
    void _UnusedEnumerateSteppers();
    void _UnusedIsAttached();
    void GetName(uint cchName, out uint pcchName, [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] char[]? szName);
    void _UnusedGetObject();
    void Attach();
    void GetID(out uint pId);
}

[ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[Guid("dba2d8c1-e5c5-4069-8c13-10a7c6abf43d")]
public interface ICorDebugModule
{
    void GetProcess(out ICorDebugProcess ppProcess);
    void GetBaseAddress(out ulong pAddress);
    void _UnusedGetAssembly();
    void GetName(uint cchName, out uint pcchName, [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] char[]? szName);
    void EnableJITDebugging(int bTrackJITInfo, int bAllowJitOpts);
    void EnableClassLoadCallbacks(int bClassLoadCallbacks);
    void GetFunctionFromToken(uint methodDef, out ICorDebugFunction ppFunction);
    void _UnusedGetFunctionFromRVA();
    [PreserveSig]
    int GetClassFromToken(uint typeDef, out ICorDebugClass? ppClass);
    void _UnusedCreateBreakpoint();
    void _UnusedGetEditAndContinueSnapshot();
    void _UnusedGetMetaDataInterface();
    void GetToken(out uint pToken);
    void IsDynamic(out int pDynamic);
    void _UnusedGetGlobalVariableValue();
    void GetSize(out uint pcBytes);
    void IsInMemory(out int pInMemory);
}

[ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[Guid("CC7BCAF3-8A68-11d2-983C-0000F808342D")]
public interface ICorDebugFunction
{
    void GetModule(out ICorDebugModule ppModule);
    void _UnusedGetClass();
    void GetToken(out uint pMethodDef);
    void GetILCode(out ICorDebugCode ppCode);
    void _UnusedGetNativeCode();
    void CreateBreakpoint(out ICorDebugFunctionBreakpoint ppBreakpoint);
    void _UnusedGetLocalVarSigToken();
    void _UnusedGetCurrentVersionNumber();
}

[ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[Guid("CC7BCAF4-8A68-11d2-983C-0000F808342D")]
public interface ICorDebugCode
{
    void IsIL(out int pbIL);
    void GetFunction(out ICorDebugFunction ppFunction);
    void GetAddress(out ulong pStart);
    void GetSize(out uint pcBytes);
    [PreserveSig]
    int CreateBreakpoint(uint offset, [MarshalAs(UnmanagedType.IUnknown)] out object ppBreakpoint);
    void _UnusedGetCode();
    void _UnusedGetVersionNumber();
    void _UnusedGetILToNativeMapping();
    void _UnusedGetEnCRemapSequencePoints();
}

[ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[Guid("CC7BCAE8-8A68-11d2-983C-0000F808342D")]
public interface ICorDebugBreakpoint
{
    void Activate(int bActive);
    void IsActive(out int pbActive);
}

[ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[Guid("CC7BCAE9-8A68-11d2-983C-0000F808342D")]
public interface ICorDebugFunctionBreakpoint
{
    void Activate(int bActive);
    void IsActive(out int pbActive);
    void GetFunction(out ICorDebugFunction ppFunction);
    void GetOffset(out uint pnOffset);
}

[ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[Guid("938c6d66-7fb6-4f69-b389-425b8987329b")]
public interface ICorDebugThread
{
    void GetProcess(out ICorDebugProcess ppProcess);
    void GetID(out uint pdwThreadId);
    void _UnusedGetHandle();
    void GetAppDomain(out ICorDebugAppDomain ppAppDomain);
    void SetDebugState(CorDebugThreadState state);
    void GetDebugState(out CorDebugThreadState pState);
    void GetUserState(out uint pState);
    [PreserveSig]
    int GetCurrentException(out ICorDebugValue? ppExceptionObject);
    void _UnusedClearCurrentException();
    void CreateStepper(out ICorDebugStepper ppStepper);
    void EnumerateChains(out ICorDebugChainEnum ppChains);
    void GetActiveChain(out ICorDebugChain ppChain);
    [PreserveSig]
    int GetActiveFrame(out ICorDebugFrame? ppFrame);
    void _UnusedGetRegisterSet();
    void _UnusedCreateEval();
    void _UnusedGetObject();
}

[ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[Guid("CC7BCAEF-8A68-11d2-983C-0000F808342D")]
public interface ICorDebugFrame
{
    void _UnusedGetChain();
    void GetCode(out ICorDebugCode ppCode);
    void GetFunction(out ICorDebugFunction ppFunction);
    void GetFunctionToken(out uint pToken);
    void _UnusedGetStackRange();
    [PreserveSig]
    int GetCaller(out ICorDebugFrame? ppFrame);
    void _UnusedGetCallee();
    void _UnusedCreateStepper();
}

[ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[Guid("03E26311-4F76-11d3-88C6-006097945418")]
public interface ICorDebugILFrame
{
    // ICorDebugFrame
    void _UnusedGetChain();
    void GetCode(out ICorDebugCode ppCode);
    void GetFunction(out ICorDebugFunction ppFunction);
    void GetFunctionToken(out uint pToken);
    void _UnusedGetStackRange();
    void _UnusedGetCaller();
    void _UnusedGetCallee();
    void _UnusedCreateStepper();
    // ICorDebugILFrame
    void GetIP(out uint pnOffset, out int pMappingResult);
    void SetIP(uint nOffset);
    void EnumerateLocalVariables(out ICorDebugValueEnum ppValueEnum);
    [PreserveSig]
    int GetLocalVariable(uint dwIndex, out ICorDebugValue? ppValue);
    void EnumerateArguments(out ICorDebugValueEnum ppValueEnum);
    [PreserveSig]
    int GetArgument(uint dwIndex, out ICorDebugValue? ppValue);
    void _UnusedGetStackDepth();
    void _UnusedGetStackValue();
    void _UnusedCanSetIP();
}

[ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[Guid("5E0B54E7-D88A-4626-9420-A691E0A78B49")]
public interface ICorDebugValue2
{
    void GetExactType(out ICorDebugType ppType);
}

[ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[Guid("D613F0BB-ACE1-4C19-BD72-E4C08D5DA7F5")]
public interface ICorDebugType
{
    void GetType(out CorElementType ty);
    void GetClass(out ICorDebugClass ppClass);
    void EnumerateTypeParameters(out ICorDebugTypeEnum ppTyParEnum);
}

[ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[Guid("10F27499-9DF2-43CE-8333-A321D7C99CB4")]
public interface ICorDebugTypeEnum
{
    void Skip(uint celt);
    void Reset();
    void Clone(out IntPtr ppEnum);
    void GetCount(out uint pcelt);
    [PreserveSig]
    int Next(uint celt, [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] ICorDebugType[] types, out uint pceltFetched);
}

[ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[Guid("CC7BCB0A-8A68-11d2-983C-0000F808342D")]
public interface ICorDebugValueEnum
{
    // ICorDebugEnum
    void Skip(uint celt);
    void Reset();
    void Clone(out IntPtr ppEnum);
    void GetCount(out uint pcelt);
    // ICorDebugValueEnum
    [PreserveSig]
    int Next(uint celt, [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] ICorDebugValue[] values, out uint pceltFetched);
}

[ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[Guid("CC7BCB06-8A68-11d2-983C-0000F808342D")]
public interface ICorDebugThreadEnum
{
    void Skip(uint celt);
    void Reset();
    void Clone(out IntPtr ppEnum);
    void GetCount(out uint pcelt);
    [PreserveSig]
    int Next(uint celt, [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] ICorDebugThread[] threads, out uint pceltFetched);
}

[ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[Guid("CC7BCAF7-8A68-11d2-983C-0000F808342D")]
public interface ICorDebugValue
{
    void GetElementType(out CorElementType pType);
    void GetSize(out uint pSize);
    void GetAddress(out ulong pAddress);
    void _UnusedCreateBreakpoint();
}

[ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[Guid("CC7BCAF8-8A68-11d2-983C-0000F808342D")]
public interface ICorDebugGenericValue
{
    void GetElementType(out CorElementType pType);
    void GetSize(out uint pSize);
    void GetAddress(out ulong pAddress);
    void _UnusedCreateBreakpoint();
    void GetValue(IntPtr pTo);
    void SetValue(IntPtr pFrom);
}

[ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[Guid("CC7BCAF9-8A68-11d2-983C-0000F808342D")]
public interface ICorDebugReferenceValue
{
    void GetElementType(out CorElementType pType);
    void GetSize(out uint pSize);
    void GetAddress(out ulong pAddress);
    void _UnusedCreateBreakpoint();
    void IsNull(out int pbNull);
    void GetValue(out ulong pValue);
    void SetValue(ulong value);
    [PreserveSig]
    int Dereference(out ICorDebugValue? ppValue);
    void _UnusedDereferenceStrong();
}

[ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[Guid("CC7BCAFD-8A68-11d2-983C-0000F808342D")]
public interface ICorDebugStringValue
{
    // ICorDebugValue
    void GetElementType(out CorElementType pType);
    void GetSize(out uint pSize);
    void GetAddress(out ulong pAddress);
    void _UnusedCreateBreakpoint();
    // ICorDebugHeapValue
    void _UnusedIsValid();
    void _UnusedCreateRelocBreakpoint();
    // ICorDebugStringValue
    void GetLength(out uint pcchString);
    void GetString(uint cchString, out uint pcchString, [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] char[] szString);
}

[StructLayout(LayoutKind.Sequential)]
public struct COR_DEBUG_STEP_RANGE
{
    public uint startOffset;
    public uint endOffset;
}

public enum CorDebugUnmappedStop { STOP_NONE = 0x0, STOP_ALL = 0xffff }

[ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[Guid("CC7BCAEC-8A68-11d2-983C-0000F808342D")]
public interface ICorDebugStepper
{
    void IsActive(out int pbActive);
    void Deactivate();
    void _UnusedSetInterceptMask();
    void SetUnmappedStopMask(CorDebugUnmappedStop mask);
    void Step(int bStepIn);
    void StepRange(int bStepIn,
        [In, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 2)] COR_DEBUG_STEP_RANGE[] ranges,
        uint cRangeCount);
    void StepOut();
    void SetRangeIL(int bIL);
}

[ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[Guid("CC7BCAEE-8A68-11d2-983C-0000F808342D")]
public interface ICorDebugChain
{
    void GetThread(out ICorDebugThread ppThread);
    void _UnusedGetStackRange();
    void _UnusedGetContext();
    void _UnusedGetCaller();
    void _UnusedGetCallee();
    void _UnusedGetPrevious();
    void _UnusedGetNext();
    void IsManaged(out int pManaged);
    void EnumerateFrames(out ICorDebugFrameEnum ppFrames);
    [PreserveSig]
    int GetActiveFrame(out ICorDebugFrame? ppFrame);
    void _UnusedGetRegisterSet();
    void _UnusedGetReason();
}

[ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[Guid("CC7BCB08-8A68-11d2-983C-0000F808342D")]
public interface ICorDebugChainEnum
{
    void Skip(uint celt);
    void Reset();
    void Clone(out IntPtr ppEnum);
    void GetCount(out uint pcelt);
    [PreserveSig]
    int Next(uint celt, [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] ICorDebugChain[] chains, out uint pceltFetched);
}

[ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[Guid("CC7BCB07-8A68-11d2-983C-0000F808342D")]
public interface ICorDebugFrameEnum
{
    void Skip(uint celt);
    void Reset();
    void Clone(out IntPtr ppEnum);
    void GetCount(out uint pcelt);
    [PreserveSig]
    int Next(uint celt, [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] ICorDebugFrame[] frames, out uint pceltFetched);
}

[ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[Guid("CC7BCAF5-8A68-11d2-983C-0000F808342D")]
public interface ICorDebugClass
{
    void GetModule(out ICorDebugModule ppModule);
    void GetToken(out uint pTypeDef);
    void _UnusedGetStaticFieldValue();
}

[ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[Guid("18AD3D6E-B7D2-11d2-BD04-0000F80849BD")]
public interface ICorDebugObjectValue
{
    // ICorDebugValue
    void GetElementType(out CorElementType pType);
    void GetSize(out uint pSize);
    void GetAddress(out ulong pAddress);
    void _UnusedCreateBreakpoint();
    // ICorDebugObjectValue
    void GetClass(out ICorDebugClass ppClass);
    [PreserveSig]
    int GetFieldValue(ICorDebugClass pClass, uint fieldDef, out ICorDebugValue? ppValue);
    void _UnusedGetVirtualMethod();
    void _UnusedGetContext();
    void IsValueClass(out int pbIsValueClass);
    void _UnusedGetManagedCopy();
    void _UnusedSetFromManagedCopy();
}

[ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[Guid("0405B0DF-A660-11d2-BD02-0000F80849BD")]
public interface ICorDebugArrayValue
{
    // ICorDebugValue
    void GetElementType(out CorElementType pType);
    void GetSize(out uint pSize);
    void GetAddress(out ulong pAddress);
    void _UnusedCreateBreakpoint();
    // ICorDebugHeapValue
    void _UnusedIsValid();
    void _UnusedCreateRelocBreakpoint();
    // ICorDebugArrayValue
    void GetElementTypeOfArray(out CorElementType pType);
    void GetRank(out uint pnRank);
    void GetCount(out uint pnCount);
    void GetDimensions(uint cdim, IntPtr dims);
    void _UnusedHasBaseIndicies();
    void _UnusedGetBaseIndicies();
    void _UnusedGetElement();
    [PreserveSig]
    int GetElementAtPosition(uint nPosition, out ICorDebugValue? ppValue);
}

[ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[Guid("CC7BCAFC-8A68-11d2-983C-0000F808342D")]
public interface ICorDebugBoxValue
{
    // ICorDebugValue
    void GetElementType(out CorElementType pType);
    void GetSize(out uint pSize);
    void GetAddress(out ulong pAddress);
    void _UnusedCreateBreakpoint();
    // ICorDebugHeapValue
    void _UnusedIsValid();
    void _UnusedCreateRelocBreakpoint();
    // ICorDebugBoxValue
    [PreserveSig]
    int GetObject(out ICorDebugObjectValue? ppObject);
}
