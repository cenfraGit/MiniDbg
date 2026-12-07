namespace MiniDbg.Session;

// the engine describes what happened; it never decides how that looks. the cli renderer
// is one consumer, a dap server would be another.

public enum StopKind { Breakpoint, Step, Interrupt, Exception, Exited, Error }

public enum DiagnosticLevel { Info, Warning, Error, Trace }

public sealed record SourceLocation(string File, int Line, uint MethodToken, uint IlOffset);

public sealed record StackFrame(
    int Index,
    string Method,
    string File,
    int Line,
    uint MethodToken,
    uint IlOffset,
    bool IsManaged);

public sealed record LocalVariable(string Name, string Value, bool IsArgument);

public sealed record InspectResult(string Path, string Value, IReadOnlyList<LocalVariable> Children);

/// how much the debugger should care about exceptions in the target
public enum ExceptionMode
{
    /// stop only when nothing in the program will catch it
    Unhandled,
    /// stop the moment anything is thrown, caught or not
    Thrown,
    /// never stop
    Off,
}

public sealed record ExceptionInfo(string TypeName, string Message, bool Unhandled);

/// Id is the os thread id. a thread the runtime manages also has an Entry; the rest
/// (runtime helpers, native threads) only have what the os can tell us. Name comes from
/// the os thread description, which is where Thread.Name ends up too.
public sealed record ThreadInfo(
    uint Id,
    uint UserState,
    bool IsCurrent,
    bool IsManaged = false,
    string? Name = null,
    string? Entry = null,
    TimeSpan Cpu = default,
    string OsState = "",
    long Allocated = 0);

public sealed record BreakpointInfo(
    int Id,
    string File,
    int RequestedLine,
    int BoundLine,
    bool Bound,
    int Locations,
    bool Enabled,
    bool OneShot,
    string? Condition,
    int HitCount);

public abstract record DebugEvent;

public sealed record LaunchedEvent(uint Pid) : DebugEvent;

public sealed record AttachedEvent : DebugEvent;

public sealed record ModuleLoadedEvent(string Path, bool HasSymbols) : DebugEvent;

public sealed record BreakpointBoundEvent(int Id, string File, int Line, int Locations) : DebugEvent;

public sealed record BreakpointFailedEvent(int Id, string Message) : DebugEvent;

/// text the debuggee wrote to its own stdout/stderr, captured through a pipe
public sealed record DebuggeeOutputEvent(string Text, bool IsError) : DebugEvent;

public sealed record StoppedEvent(StopKind Kind, SourceLocation? Location) : DebugEvent;

public sealed record ExitedEvent : DebugEvent;

public sealed record DiagnosticEvent(string Message, DiagnosticLevel Level) : DebugEvent;
