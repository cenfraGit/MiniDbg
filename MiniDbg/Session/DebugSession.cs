using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using MiniDbg.Expressions;
using MiniDbg.Interop;
using MiniDbg.Symbols;

namespace MiniDbg.Session;

public sealed class Breakpoint
{
    public int Id;
    public string File = "";
    public int RequestedLine;
    public int BoundLine;
    public bool Bound;
    public bool Enabled = true;
    public bool OneShot;
    /// set when the breakpoint was requested by method name instead of file:line
    public string? MethodSpec;
    public string? Condition;
    public int HitCount;
    public readonly List<ICorDebugBreakpoint> Native = new();
}

public sealed class DebugSession : IDisposable
{
    readonly List<Breakpoint> _breakpoints = new();
    readonly List<SymbolReader> _symbols = new();
    readonly List<ICorDebugModule> _modules = new();
    readonly SemaphoreSlim _stopSignal = new(0);
    readonly ConcurrentQueue<StopKind> _stops = new();

    // the runtime startup callback is invoked from native code, so the delegate must
    // outlive the p/invoke or the gc will collect it out from under dbgshim
    DbgShim.RuntimeStartupCallback? _startupCallback;
    IntPtr _unregisterToken;
    uint _pid;
    // kept open so the exit code can still be read after the process is gone
    IntPtr _proc;
    LaunchedProcess? _child;
    bool _attached;
    bool _detached;
    int _modulesSeen;

    // _cordbg and _stepper look unused but are load-bearing: they are the only managed
    // roots keeping those rcws alive. letting one be collected releases the underlying
    // com object out from under the runtime, cancelling an in-flight step or detaching.
    ICorDebug? _cordbg;
    ICorDebugStepper? _stepper;

    ICorDebugProcess? _process;
    volatile ICorDebugAppDomain? _stoppedAppDomain;
    volatile ICorDebugThread? _stoppedThread;

    public static readonly bool Verbose = Environment.GetEnvironmentVariable("MINIDBG_VERBOSE") == "1";

    ValueExplorer? _explorer;

    /// default matches what people expect from a debugger: do not interrupt for
    /// exceptions the program handles itself, but never lose an unhandled one
    public ExceptionMode ExceptionMode { get; set; } = ExceptionMode.Unhandled;

    // which frame the user is inspecting; -1 means "not chosen yet", which is resolved
    // to the innermost frame that actually has source the first time it is needed
    int _selectedFrame = -1;

    int _nextBpId = 1;
    volatile bool _running;
    volatile bool _exited;

    /// the engine's only output channel. it never writes to the console itself.
    public event Action<DebugEvent>? Event;

    /// gc and allocation figures for the running target
    public GcMonitor Gc { get; } = new();

    public bool IsRunning => _running;
    public bool HasExited => _exited;

    /// how the target ended, once it has. null while it runs or when it could not be read.
    public int? ExitCode
    {
        get
        {
            // read on demand: the process cannot finish dying while we are still inside the
            // exit callback, so waiting for it there would only time out
            // (the process object in the framework refuses processes it did not start)
            if (_exitCode == null && _exited && _proc != IntPtr.Zero
                && WaitForSingleObject(_proc, 2000) == 0 && GetExitCodeProcess(_proc, out var code))
                _exitCode = unchecked((int)code);
            return _exitCode;
        }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    static extern bool GetExitCodeProcess(IntPtr handle, out uint code);

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    static extern uint WaitForSingleObject(IntPtr handle, uint ms);

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    static extern bool CloseHandle(IntPtr handle);

    void CloseProc()
    {
        if (_proc != IntPtr.Zero) CloseHandle(_proc);
        _proc = IntPtr.Zero;
    }

    int? _exitCode;
    public bool IsStopped => _stoppedThread != null;

    void Emit(DebugEvent e) => Event?.Invoke(e);

    void Trace(string message)
    {
        if (Verbose) Emit(new DiagnosticEvent(message, DiagnosticLevel.Trace));
    }

    public IReadOnlyList<BreakpointInfo> GetBreakpoints() =>
        _breakpoints
            .Select(b => new BreakpointInfo(b.Id, b.File, b.RequestedLine, b.BoundLine, b.Bound,
                b.Native.Count, b.Enabled, b.OneShot, b.Condition, b.HitCount))
            .ToList();

    public IReadOnlyList<string> GetSourceFiles() =>
        _symbols.ToArray().SelectMany(s => s.Documents()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    public bool SetBreakpointEnabled(int id, bool enabled)
    {
        var bp = _breakpoints.FirstOrDefault(b => b.Id == id);
        if (bp == null) return false;

        bp.Enabled = enabled;
        foreach (var native in bp.Native)
        {
            try { native.Activate(enabled ? 1 : 0); } catch { }
        }
        return true;
    }

    public bool DeleteBreakpoint(int id)
    {
        var bp = _breakpoints.FirstOrDefault(b => b.Id == id);
        if (bp == null) return false;

        foreach (var native in bp.Native)
        {
            try { native.Activate(0); } catch { }
        }
        _breakpoints.Remove(bp);
        return true;
    }

    public int DeleteAllBreakpoints()
    {
        var count = _breakpoints.Count;
        foreach (var bp in _breakpoints.ToList()) DeleteBreakpoint(bp.Id);
        return count;
    }

    public Breakpoint AddBreakpoint(string file, int line, bool oneShot = false, string? condition = null)
    {
        var bp = new Breakpoint
        {
            Id = _nextBpId++,
            File = file,
            RequestedLine = line,
            OneShot = oneShot,
            Condition = condition,
        };
        _breakpoints.Add(bp);
        // if modules are already loaded, try to bind right away
        TryBindAll();
        return bp;
    }

    public void Launch(string targetPath, IEnumerable<string> args, bool redirectStdio = true)
    {
        if (_running) throw new InvalidOperationException("already running");
        ForgetPreviousProcess();

        var cmdline = BuildCommandLine(targetPath, args);
        var workDir = Path.GetDirectoryName(Path.GetFullPath(targetPath))!;

        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Collections.DictionaryEntry e in Environment.GetEnvironmentVariables())
            env[(string)e.Key] = (string?)e.Value ?? "";
        // must not be 0 or the runtime refuses debugger/diagnostics attach
        env["DOTNET_EnableDiagnostics"] = "1";

        Trace($"cmdline: {cmdline}");
        Trace($"workdir: {workDir}");

        _child = ProcessLauncher.Start(cmdline, workDir, env, redirectStdio);
        _pid = _child.Pid;
        _proc = OpenProcess(0x101000, false, _pid);
        Emit(new LaunchedEvent(_pid));

        if (redirectStdio)
        {
            PumpOutput(_child.StdOut, isError: false);
            PumpOutput(_child.StdErr, isError: true);
        }

        var ready = new SemaphoreSlim(0);
        Exception? startupError = null;

        _startupCallback = (pCordb, _, hr) =>
        {
            try
            {
                if (hr < 0) throw new InvalidOperationException($"runtime startup hr=0x{hr:X8}");
                _cordbg = (ICorDebug)Marshal.GetObjectForIUnknown(pCordb);
                _cordbg.Initialize();
                _cordbg.SetManagedHandler(new ManagedCallback(this));
                // this is what actually attaches and starts the event stream;
                // without it we hold an ICorDebug that never calls us back
                _cordbg.DebugActiveProcess(_pid, 0, out var process);
                _process = process;
            }
            catch (Exception ex) { startupError = ex; }
            finally { ready.Release(); }
        };

        DbgShim.ThrowIfFailed(
            DbgShim.RegisterForRuntimeStartup(_pid, _startupCallback, IntPtr.Zero, out _unregisterToken),
            "RegisterForRuntimeStartup");

        // let the suspended process actually start so a clr can spin up in it
        _child.Resume();

        if (!ready.Wait(TimeSpan.FromSeconds(30)))
            throw new TimeoutException("runtime never started in the target process");
        if (startupError != null) throw startupError;

        _running = true;
        Emit(new AttachedEvent());
        Gc.Start(_pid);
    }

    /// a second run is a new process: modules, symbols and native breakpoints from the
    /// last one are dead handles. breakpoints themselves are kept and rebind as modules load.
    void ForgetPreviousProcess()
    {
        _modules.Clear();
        foreach (var s in _symbols) s.Dispose();
        _symbols.Clear();
        _modulesSeen = 0;
        _exited = false;
        _exitCode = null;
        CloseProc();
        _child?.Dispose();
        _child = null;

        foreach (var bp in _breakpoints)
        {
            bp.Native.Clear();
            bp.Bound = false;
        }
    }

    /// attaches to a process that is already running. dbgshim's RegisterForRuntimeStartup
    /// also covers runtimes that have already started, so the handshake is the same as
    /// launch minus the process creation. the target keeps its own console, so there is
    /// no redirected output to tag.
    public void Attach(uint pid)
    {
        if (_running) throw new InvalidOperationException("already running");

        using (var probe = System.Diagnostics.Process.GetProcessById((int)pid)) { }
        ForgetPreviousProcess();

        _pid = pid;
        _proc = OpenProcess(0x101000, false, _pid);
        _attached = true;

        var ready = new SemaphoreSlim(0);
        Exception? startupError = null;

        _startupCallback = (pCordb, _, hr) =>
        {
            try
            {
                if (hr < 0) throw new InvalidOperationException($"runtime startup hr=0x{hr:X8}");
                _cordbg = (ICorDebug)Marshal.GetObjectForIUnknown(pCordb);
                _cordbg.Initialize();
                _cordbg.SetManagedHandler(new ManagedCallback(this));
                _cordbg.DebugActiveProcess(_pid, 0, out var process);
                _process = process;
            }
            catch (Exception ex) { startupError = ex; }
            finally { ready.Release(); }
        };

        DbgShim.ThrowIfFailed(
            DbgShim.RegisterForRuntimeStartup(_pid, _startupCallback, IntPtr.Zero, out _unregisterToken),
            "RegisterForRuntimeStartup");

        if (!ready.Wait(TimeSpan.FromSeconds(30)))
            throw new TimeoutException("no clr reported in that process (is it a .net process?)");
        if (startupError != null) throw startupError;

        _running = true;

        // attaching replays the module loads for everything already in the process, but
        // asynchronously. without waiting for that to settle the first backtrace has no
        // symbols and shows raw method tokens.
        WaitForModulesToSettle();

        Emit(new AttachedEvent());
        Gc.Start(_pid);
    }

    void WaitForModulesToSettle(int quietMs = 400, int maxMs = 5000)
    {
        var deadline = Environment.TickCount64 + maxMs;
        var last = -1;

        while (Environment.TickCount64 < deadline)
        {
            var seen = Volatile.Read(ref _modulesSeen);
            if (seen > 0 && seen == last) return;
            last = seen;
            Thread.Sleep(quietMs);
        }
    }

    void PumpOutput(StreamReader? reader, bool isError)
    {
        if (reader == null) return;

        _ = Task.Run(async () =>
        {
            try
            {
                while (await reader.ReadLineAsync() is { } line)
                    Emit(new DebuggeeOutputEvent(line, isError));
            }
            catch { /* pipe closed along with the process */ }
        });
    }

    /// forwards a line to the debuggee's stdin, for programs that read input
    public bool SendInput(string line)
    {
        if (_child?.StdIn == null) return false;
        try { _child.StdIn.WriteLine(line); return true; }
        catch { return false; }
    }

    static string BuildCommandLine(string targetPath, IEnumerable<string> args)
    {
        var full = Path.GetFullPath(targetPath);
        var parts = new List<string> { Quote(full) };
        // a bare dll is not executable, so run it through the muxer
        if (full.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            parts.Insert(0, Quote(FindDotnetHost()));
        parts.AddRange(args.Select(Quote));
        return string.Join(' ', parts);
    }

    static string Quote(string s) => s.Contains(' ') ? $"\"{s}\"" : s;

    static string FindDotnetHost()
    {
        var root = Environment.GetEnvironmentVariable("DOTNET_ROOT");
        if (!string.IsNullOrEmpty(root) && File.Exists(Path.Combine(root, "dotnet.exe")))
            return Path.Combine(root, "dotnet.exe");
        var pf = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "dotnet.exe");
        return File.Exists(pf) ? pf : "dotnet";
    }

    // ---- callback plumbing, called from the debugger callback thread ----

    internal void OnModuleLoaded(ICorDebugModule module)
    {
        _modules.Add(module);

        // non-optimized jit + jit tracking, otherwise locals are mostly unavailable
        try { module.EnableJITDebugging(1, 0); } catch { }

        var path = GetModuleName(module);
        if (string.IsNullOrEmpty(path)) return;

        var sym = SymbolReader.TryLoad(path);
        if (sym != null) _symbols.Add(sym);

        Interlocked.Increment(ref _modulesSeen);
        Emit(new ModuleLoadedEvent(path, sym is { HasSymbols: true }));
        TryBindAll();
    }

    /// "break Program.Counter" - resolved by name rather than by line
    public Breakpoint AddMethodBreakpoint(string spec, bool oneShot = false, string? condition = null)
    {
        var bp = new Breakpoint
        {
            Id = _nextBpId++,
            File = spec,
            RequestedLine = 0,
            MethodSpec = spec,
            OneShot = oneShot,
            Condition = condition,
        };
        _breakpoints.Add(bp);
        TryBindAll();
        return bp;
    }

    internal void TryBindAll()
    {
        foreach (var bp in _breakpoints)
        {
            if (bp.Bound) continue;

            foreach (var sym in _symbols)
            {
                var hits = bp.MethodSpec != null
                    ? sym.ResolveMethod(bp.MethodSpec)
                    : sym.ResolveLineAll(bp.File, bp.RequestedLine);
                if (hits.Count == 0) continue;

                var module = _modules.FirstOrDefault(m =>
                    string.Equals(GetModuleName(m), sym.ModulePath, StringComparison.OrdinalIgnoreCase));
                if (module == null) continue;

                foreach (var (token, ilOffset, actualLine) in hits)
                {
                    try
                    {
                        module.GetFunctionFromToken(token & 0x00FFFFFF | 0x06000000, out var func);
                        func.GetILCode(out var code);
                        var hr = code.CreateBreakpoint(ilOffset, out var raw);
                        if (hr < 0 || raw == null)
                            throw new InvalidOperationException($"CreateBreakpoint hr=0x{hr:X8}");

                        var nativeBp = (ICorDebugBreakpoint)raw;
                        nativeBp.Activate(1);
                        bp.Native.Add(nativeBp);
                        bp.BoundLine = actualLine;

                        Trace($"bp {bp.Id} -> token 0x{token:X8} il {ilOffset}");
                    }
                    catch (Exception ex)
                    {
                        Emit(new BreakpointFailedEvent(bp.Id, ex.Message));
                    }
                }

                if (bp.Native.Count > 0)
                {
                    bp.Bound = true;
                    Emit(new BreakpointBoundEvent(bp.Id, bp.File, bp.BoundLine, bp.Native.Count));
                }
                break;
            }
        }
    }

    /// returns false if the debuggee should just carry on: a disabled breakpoint, or
    /// one whose condition did not hold.
    internal bool OnBreakpointHit(ICorDebugAppDomain appDomain, ICorDebugThread thread, ICorDebugBreakpoint native)
    {
        var bp = _breakpoints.FirstOrDefault(b => b.Native.Any(n => SameComObject(n, native)));

        if (bp is { Enabled: false }) return false;
        if (bp != null) bp.HitCount++;

        // the condition is evaluated against the frame we just stopped in, so the stop
        // state has to be published before it can be checked
        _selectedFrame = -1;
        _stoppedAppDomain = appDomain;
        _stoppedThread = thread;

        if (bp?.Condition is { Length: > 0 } condition && !ConditionHolds(condition))
        {
            _stoppedThread = null;
            _stoppedAppDomain = null;
            return false;
        }

        if (bp is { OneShot: true }) DeleteBreakpoint(bp.Id);

        // a step that lands on a breakpoint raises both events. the breakpoint wins, so
        // the step is dropped here and its late StepComplete is ignored below.
        if (_stepper != null)
        {
            try { _stepper.Deactivate(); } catch { }
            _stepper = null;
        }

        _pendingException = null;
        _stops.Enqueue(StopKind.Breakpoint);
        _stopSignal.Release();
        return true;
    }

    /// com identity: two rcws can wrap the same underlying object, so compare the
    /// IUnknown pointers rather than the managed references
    static bool SameComObject(object a, object b)
    {
        var pa = Marshal.GetIUnknownForObject(a);
        var pb = Marshal.GetIUnknownForObject(b);
        try { return pa == pb; }
        finally { Marshal.Release(pa); Marshal.Release(pb); }
    }

    /// a condition is any expression `print` understands. anything that does not come out
    /// as false, including one that fails to evaluate, stops the program, so a typo in a
    /// condition shows up as a stop instead of a breakpoint that silently never fires.
    public bool ConditionHolds(string condition) => Evaluate(condition, out _)?.Value != "False";

    /// returns true if the debuggee should stay stopped for this exception
    internal bool OnException(ICorDebugAppDomain appDomain, ICorDebugThread thread, CorDebugExceptionCallbackType kind)
    {
        if (ExceptionMode == ExceptionMode.Off) return false;

        var unhandled = kind == CorDebugExceptionCallbackType.Unhandled;

        // UserFirstChance only fires when just-my-code is switched on, which needs
        // ICorDebugModule2.SetJMCStatus. without it the runtime only reports FirstChance,
        // so "catch throw" accepts either. it is noisy by nature - it stops for framework
        // exceptions the program handles internally too - which is why it is opt-in.
        var thrown = kind is CorDebugExceptionCallbackType.FirstChance
                          or CorDebugExceptionCallbackType.UserFirstChance;

        var interesting = unhandled || (ExceptionMode == ExceptionMode.Thrown && thrown);

        if (!interesting) return false;

        _pendingException = ReadException(thread, unhandled);
        SignalStop(StopKind.Exception, appDomain, thread);
        return true;
    }

    ExceptionInfo? _pendingException;

    public ExceptionInfo? LastException => _pendingException;

    ExceptionInfo ReadException(ICorDebugThread thread, bool unhandled)
    {
        try
        {
            if (thread.GetCurrentException(out var value) < 0 || value == null)
                return new ExceptionInfo("<unknown>", "", unhandled);

            var target = Explorer.Unwrap(value);
            var typeName = Explorer.Format(target).Trim('{', '}');

            var message = Explorer.Children(target)
                .FirstOrDefault(c => c.Name is "_message" or "Message")?.Value ?? "";

            return new ExceptionInfo(typeName, message.Trim('"'), unhandled);
        }
        catch
        {
            return new ExceptionInfo("<unknown>", "", unhandled);
        }
    }

    /// returns false for a step we already gave up on, so the caller resumes instead
    internal bool OnStepComplete(ICorDebugAppDomain appDomain, ICorDebugThread thread, ICorDebugStepper stepper)
    {
        if (_stepper == null || !SameComObject(_stepper, stepper)) return false;
        _stepper = null;
        SignalStop(StopKind.Step, appDomain, thread);
        return true;
    }

    void SignalStop(StopKind kind, ICorDebugAppDomain appDomain, ICorDebugThread thread)
    {
        _selectedFrame = -1;
        if (kind != StopKind.Exception) _pendingException = null;
        _stoppedAppDomain = appDomain;
        _stoppedThread = thread;
        _stops.Enqueue(kind);
        _stopSignal.Release();
    }

    internal void OnExited()
    {
        _exited = true;
        _running = false;
        _stoppedThread = null;
        _stoppedAppDomain = null;
        _stops.Enqueue(StopKind.Exited);
        _stopSignal.Release();
    }

    // ---- repl-facing operations ----

    public StopKind WaitForStop()
    {
        _stopSignal.Wait();
        return _stops.TryDequeue(out var kind) ? kind : StopKind.Error;
    }

    /// lets the caller stay responsive to input while the target runs
    public bool TryWaitForStop(int timeoutMs, out StopKind kind)
    {
        kind = StopKind.Error;
        if (!_stopSignal.Wait(timeoutMs)) return false;
        kind = _stops.TryDequeue(out var k) ? k : StopKind.Error;
        return true;
    }

    public void Continue()
    {
        var ad = _stoppedAppDomain;
        _stoppedThread = null;
        _stoppedAppDomain = null;
        ad?.Continue(0);
    }

    public enum StepMode { Over, Into, Out }

    public bool Step(StepMode mode)
    {
        if (_stoppedThread == null) return false;

        _stoppedThread.CreateStepper(out var stepper);
        // never surface prologs, epilogs or code we have no line mapping for
        stepper.SetUnmappedStopMask(CorDebugUnmappedStop.STOP_NONE);
        _stepper = stepper;

        if (mode == StepMode.Out)
        {
            stepper.StepOut();
        }
        else if (TryGetFrame(out _, out var token, out var ip) &&
                 _symbols.FirstOrDefault(x => x.KnowsMethod(token)) is { } sym &&
                 sym.GetLineRanges(token, ip) is { Count: > 0 } lineRanges)
        {
            // range stepping is what makes this a *line* step rather than one il instruction
            stepper.SetRangeIL(1);
            var ranges = lineRanges
                .Select(r => new COR_DEBUG_STEP_RANGE { startOffset = r.Start, endOffset = r.End })
                .ToArray();
            stepper.StepRange(mode == StepMode.Into ? 1 : 0, ranges, (uint)ranges.Length);
        }
        else
        {
            // no line info for this frame, fall back to a single il step
            stepper.Step(mode == StepMode.Into ? 1 : 0);
        }

        var ad = _stoppedAppDomain;
        _stoppedThread = null;
        _stoppedAppDomain = null;
        ad?.Continue(0);
        return true;
    }

    public void Terminate()
    {
        if (_attached && _detached)
        {
            // Terminate runs again from Dispose; retrying a detach just reports
            // CORDBG_E_PROCESS_DETACHED and looks like a real failure
        }
        else if (_attached)
        {
            // ICorDebugProcess.Detach only works from a synchronized (stopped) state, so
            // stop first if the target is running. getting this wrong is not harmless:
            // when a debugger exits without detaching, windows kills the debuggee.
            try
            {
                if (!IsStopped) _process?.Stop(0);
                _process?.Detach();
                _detached = true;
            }
            catch (Exception ex)
            {
                Emit(new DiagnosticEvent($"detach failed: {ex.Message}", DiagnosticLevel.Warning));
            }
        }
        else
        {
            try { _process?.Terminate(0); } catch { }
        }
        try { if (_unregisterToken != IntPtr.Zero) DbgShim.UnregisterForRuntimeStartup(_unregisterToken); } catch { }
        _unregisterToken = IntPtr.Zero;

        // ICorDebugController.Terminate only works from a stopped state, so make sure a
        // running debuggee does not outlive us as an orphan holding file locks.
        // a process we merely attached to is not ours to kill.
        if (_pid != 0 && !_exited && !_attached)
        {
            try
            {
                using var proc = System.Diagnostics.Process.GetProcessById((int)_pid);
                proc.Kill(entireProcessTree: true);
                proc.WaitForExit(5_000);
            }
            catch { }
        }

        _running = false;
        _stoppedThread = null;
        _stoppedAppDomain = null;
    }

    internal void SetProcess(ICorDebugProcess process) => _process = process;

    public SourceLocation? GetLocation()
    {
        if (!TryGetFrame(out var frame, out var token, out var ip)) return null;

        var sym = SymbolsForFrame(frame!);
        if (sym != null && sym.TryGetLineForOffset(token, ip, out var file, out var line))
            return new SourceLocation(file, line, token, ip);

        // no line mapping, but the il position is still worth reporting
        return new SourceLocation("", 0, token, ip);
    }

    ValueExplorer Explorer => _explorer ??= new ValueExplorer(SymbolsForModule);

    /// a method token is only meaningful inside its own module, so resolve the reader
    /// from the frame rather than searching every loaded module for a matching token
    SymbolReader? SymbolsForFrame(ICorDebugILFrame frame)
    {
        try
        {
            frame.GetFunction(out var function);
            function.GetModule(out var module);
            return SymbolsForModule(GetModuleName(module));
        }
        catch { return null; }
    }

    SymbolReader? SymbolsForModule(string modulePath) =>
        _symbols.FirstOrDefault(s => string.Equals(s.ModulePath, modulePath, StringComparison.OrdinalIgnoreCase));

    /// finds a name in the frame: a local, an argument, then whatever a closure, an async
    /// method or `this` keeps it in
    ICorDebugValue? FindRoot(ICorDebugILFrame frame, uint token, uint ip, string name)
    {
        var sym = SymbolsForFrame(frame);
        var locals = sym?.GetLocalNames(token, ip) ?? new Dictionary<int, string>();
        var args = sym?.GetParameterNames(token) ?? new Dictionary<int, string>();

        foreach (var (slot, local) in locals)
            if (local == name && frame.GetLocalVariable((uint)slot, out var v) >= 0 && v != null) return v;

        foreach (var (index, arg) in args)
            if (arg == name && frame.GetArgument((uint)index, out var v) >= 0 && v != null) return v;

        var containers = new List<ICorDebugValue>();
        foreach (var (slot, local) in locals)
            if (local.StartsWith("CS$<>8__locals", StringComparison.Ordinal)
                && frame.GetLocalVariable((uint)slot, out var closure) >= 0 && closure != null)
                containers.Add(closure);
        if (args.TryGetValue(0, out var self) && self == "this" && frame.GetArgument(0, out var thisValue) >= 0 && thisValue != null)
            containers.Add(thisValue);

        return Explorer.FindHoisted(name, containers);
    }

    /// resolves "person.Home.City", "numbers[2]" or a computed expression such as
    /// "count * 2 + 1" against the selected frame
    public InspectResult? Evaluate(string path, out string error)
    {
        error = "";
        if (!TryGetFrame(out var ilFrame, out var token, out var ip))
        {
            error = "no managed frame";
            return null;
        }

        var tree = ExpressionParser.TryParse(path, out var syntaxError);

        InspectResult? Compute(out string why)
        {
            why = "";
            try
            {
                var evaluator = new ExpressionEvaluator(Explorer, name => FindRoot(ilFrame!, token, ip, name));
                var computed = evaluator.Evaluate(tree!);
                return computed is ICorDebugValue found
                    ? new InspectResult(path, Explorer.Format(found), Explorer.Children(found))
                    : new InspectResult(path, ExpressionEvaluator.Display(computed), []);
            }
            catch (Exception ex) when (ex is ExpressionEvaluator.EvalException or OverflowException)
            {
                why = ex.Message;
                return null;
            }
        }

        // anything more than a plain path is computed instead of followed
        if (tree != null && !ExpressionParser.IsPlainPath(tree)) return Compute(out error);

        var steps = path.Split(new[] { '.', '[' }, 2);
        var head = steps[0];
        var tail = path.Length > head.Length ? path[head.Length..].TrimStart('.') : "";

        var sym = SymbolsForFrame(ilFrame!);
        ICorDebugValue? root = null;

        foreach (var (slot, name) in sym?.GetLocalNames(token, ip) ?? new Dictionary<int, string>())
            if (name == head && ilFrame!.GetLocalVariable((uint)slot, out var v) >= 0) { root = v; break; }

        if (root == null)
            foreach (var (index, name) in sym?.GetParameterNames(token) ?? new Dictionary<int, string>())
                if (name == head && ilFrame!.GetArgument((uint)index, out var v) >= 0) { root = v; break; }

        root ??= FindRoot(ilFrame!, token, ip, head);
        if (root == null)
        {
            // text that is not a path and not an expression is most likely a typo in one
            error = tree == null && path.Any(c => !char.IsLetterOrDigit(c) && c is not ('_' or '.' or '[' or ']'))
                ? syntaxError
                : $"no local or argument named {head}";
            return null;
        }

        var value = tail.Length == 0 ? root : Explorer.Resolve(root, tail, out error);
        if (value == null && error.Length > 0)
        {
            // not a field, but possibly something worked out such as numbers.Length or text[1].
            // if that fails too the original message is the more useful one.
            var computed = tree != null ? Compute(out _) : null;
            if (computed != null) error = "";
            return computed;
        }

        return new InspectResult(path, Explorer.Format(value), Explorer.Children(value));
    }

    /// writes a new value into a primitive local, argument or field
    public bool SetValue(string path, string literal, out string error)
    {
        error = "";

        var result = Evaluate(path, out error);
        if (result == null) return false;

        var target = ResolveRaw(path, out error);
        if (target == null) return false;

        if (target is not ICorDebugGenericValue generic)
        {
            error = "only primitive values can be assigned";
            return false;
        }

        try
        {
            target.GetElementType(out var type);
            var bytes = EncodePrimitive(type, literal, out error);
            if (bytes == null) return false;

            var buffer = Marshal.AllocHGlobal(bytes.Length);
            try
            {
                Marshal.Copy(bytes, 0, buffer, bytes.Length);
                generic.SetValue(buffer);
                return true;
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    static byte[]? EncodePrimitive(CorElementType type, string literal, out string error)
    {
        error = "";
        try
        {
            switch (type)
            {
                case CorElementType.Boolean:
                    return [(byte)(bool.Parse(literal) ? 1 : 0)];
                case CorElementType.I1: return [(byte)sbyte.Parse(literal)];
                case CorElementType.U1: return [byte.Parse(literal)];
                case CorElementType.I2: return BitConverter.GetBytes(short.Parse(literal));
                case CorElementType.U2: return BitConverter.GetBytes(ushort.Parse(literal));
                case CorElementType.Char: return BitConverter.GetBytes(literal[0]);
                case CorElementType.I4: return BitConverter.GetBytes(int.Parse(literal));
                case CorElementType.U4: return BitConverter.GetBytes(uint.Parse(literal));
                case CorElementType.I8: return BitConverter.GetBytes(long.Parse(literal));
                case CorElementType.U8: return BitConverter.GetBytes(ulong.Parse(literal));
                case CorElementType.R4: return BitConverter.GetBytes(float.Parse(literal));
                case CorElementType.R8: return BitConverter.GetBytes(double.Parse(literal));
                default:
                    error = $"cannot assign to a value of type {type}";
                    return null;
            }
        }
        catch
        {
            error = $"could not parse {literal} as {type}";
            return null;
        }
    }

    /// same lookup as Evaluate, but hands back the live value instead of a formatted view
    ICorDebugValue? ResolveRaw(string path, out string error)
    {
        error = "";
        if (!TryGetFrame(out var ilFrame, out var token, out var ip)) { error = "no managed frame"; return null; }

        var head = path.Split('.', '[')[0];
        var tail = path.Length > head.Length ? path[head.Length..].TrimStart('.') : "";

        var sym = SymbolsForFrame(ilFrame!);
        ICorDebugValue? root = null;

        foreach (var (slot, name) in sym?.GetLocalNames(token, ip) ?? new Dictionary<int, string>())
            if (name == head && ilFrame!.GetLocalVariable((uint)slot, out var v) >= 0) { root = v; break; }

        if (root == null)
            foreach (var (index, name) in sym?.GetParameterNames(token) ?? new Dictionary<int, string>())
                if (name == head && ilFrame!.GetArgument((uint)index, out var v) >= 0) { root = v; break; }

        if (root == null) { error = $"no local or argument named {head}"; return null; }
        return tail.Length == 0 ? root : Explorer.Resolve(root, tail, out error);
    }

    public bool SelectThread(uint id)
    {
        foreach (var thread in EnumerateThreads())
        {
            try
            {
                thread.GetID(out var current);
                if (current != id) continue;
                thread.GetAppDomain(out var appDomain);
                _stoppedAppDomain = appDomain;
                _stoppedThread = thread;
                _selectedFrame = -1;
                return true;
            }
            catch { }
        }
        return false;
    }

    public IReadOnlyList<LocalVariable> GetLocals()
    {
        var result = new List<LocalVariable>();
        if (!TryGetFrame(out var ilFrame, out var token, out var ip)) return result;

        var sym = SymbolsForFrame(ilFrame!);
        var locals = sym?.GetLocalNames(token, ip) ?? new Dictionary<int, string>();
        var args = sym?.GetParameterNames(token) ?? new Dictionary<int, string>();

        foreach (var (slot, name) in locals.OrderBy(kv => kv.Key))
        {
            if (ilFrame!.GetLocalVariable((uint)slot, out var value) < 0 || value == null) continue;
            var text = Explorer.Format(value);
            result.Add(new LocalVariable(name, text, IsArgument: false));
            result.AddRange(Explorer.Hoisted(name, value, text));
        }

        foreach (var (index, name) in args.OrderBy(kv => kv.Key))
        {
            if (ilFrame!.GetArgument((uint)index, out var value) < 0 || value == null) continue;
            var text = Explorer.Format(value);
            result.Add(new LocalVariable(name, text, IsArgument: true));
            result.AddRange(Explorer.Hoisted(name, value, text));
        }

        // no pdb for this frame: fall back to raw slots so something is still shown
        if (result.Count == 0)
        {
            for (uint slot = 0; slot < 16; slot++)
            {
                if (ilFrame!.GetLocalVariable(slot, out var value) < 0 || value == null) break;
                result.Add(new LocalVariable($"local_{slot}", Explorer.Format(value), IsArgument: false));
            }
        }

        return result;
    }

    public IReadOnlyList<ThreadInfo> GetThreads()
    {
        var result = new List<ThreadInfo>();
        var os = OsThreads.Read(_pid).ToDictionary(t => t.Id);

        uint stoppedId = 0;
        if (_stoppedThread != null) { try { _stoppedThread.GetID(out stoppedId); } catch { } }

        // the runtime only lists its threads while the target is stopped
        foreach (var thread in EnumerateThreads())
        {
            try
            {
                thread.GetID(out var id);
                thread.GetUserState(out var state);
                os.Remove(id, out var info);
                result.Add(new ThreadInfo(id, state, id == stoppedId, true, info?.Name,
                    EntryMethod(thread), info?.Cpu ?? default, info?.State ?? "", Gc.AllocatedBy(id)));
            }
            catch { }
        }

        // whatever is left is not managed code: the runtime's own helpers, mostly
        foreach (var info in os.Values.OrderBy(t => t.Id))
            result.Add(new ThreadInfo(info.Id, 0, false, false, info.Name, null, info.Cpu, info.State, Gc.AllocatedBy(info.Id)));

        return result;
    }

    /// the outermost frame that is the user's own code. the very bottom of a thread's
    /// stack is runtime plumbing (Thread.StartCallback and friends), which says nothing
    /// about what the thread is for.
    string? EntryMethod(ICorDebugThread thread)
    {
        string? userCode = null, outermost = null;

        foreach (var frame in WalkFrames(thread))
        {
            if (frame is not ICorDebugILFrame il) continue;
            try
            {
                il.GetFunctionToken(out var token);
                var sym = SymbolsForFrame(il);
                outermost = sym?.GetMethodName(token) ?? $"0x{token:X8}";
                if (sym is { HasSymbols: true }) userCode = outermost;
            }
            catch { }
        }
        return userCode ?? outermost;
    }

    IEnumerable<ICorDebugThread> EnumerateThreads()
    {
        if (_process == null) yield break;

        ICorDebugThread[] buf;
        uint fetched;
        try
        {
            _process.EnumerateThreads(out var e);
            e.GetCount(out var count);
            buf = new ICorDebugThread[count == 0 ? 1 : count];
            e.Next((uint)buf.Length, buf, out fetched);
        }
        catch { yield break; }

        for (var i = 0; i < fetched; i++)
            yield return buf[i];
    }

    /// asynchronous break, for ctrl+c. ICorDebugController.Stop suspends the process
    /// without firing any callback, so the stopped thread has to be picked here.
    public bool Break()
    {
        if (_process == null || _exited || IsStopped) return false;

        try { _process.Stop(0); }
        catch { return false; }

        // a thread parked in a p/invoke (Thread.Sleep, a blocking read) has an *unmanaged*
        // active chain, so GetActiveFrame returns nothing for it. selecting on that alone
        // skips exactly the thread the user wants. walk the chains instead: the managed
        // frames are still there, underneath the native leaf.
        ICorDebugThread? withIl = null;
        ICorDebugThread? withAnyFrame = null;

        foreach (var thread in EnumerateThreads())
        {
            try
            {
                foreach (var frame in WalkFrames(thread))
                {
                    withAnyFrame ??= thread;
                    if (frame is ICorDebugILFrame) { withIl = thread; break; }
                }
                if (withIl != null) break;
            }
            catch { }
        }

        var chosen = withIl ?? withAnyFrame;
        if (chosen == null)
        {
            // nothing managed to show at all; let it run on rather than stopping blind
            try { _process.Continue(0); } catch { }
            return false;
        }

        chosen.GetAppDomain(out var appDomain);
        SignalStop(StopKind.Interrupt, appDomain, chosen);
        return true;
    }

    /// walks every chain on the stopped thread and returns each managed frame.
    /// GetActiveFrame alone only sees the leaf, and returns nothing useful when that
    /// leaf is native (a thread parked in Thread.Sleep, say).
    IEnumerable<ICorDebugFrame> WalkFrames() => WalkFrames(_stoppedThread);

    static IEnumerable<ICorDebugFrame> WalkFrames(ICorDebugThread? thread)
    {
        if (thread == null) yield break;

        ICorDebugChain[] chains;
        uint chainCount;
        try
        {
            thread.EnumerateChains(out var chainEnum);
            chainEnum.GetCount(out var total);
            if (total == 0) yield break;
            chains = new ICorDebugChain[total];
            chainEnum.Next(total, chains, out chainCount);
        }
        catch { yield break; }

        for (var c = 0; c < chainCount; c++)
        {
            ICorDebugFrame[] frames;
            uint frameCount;
            try
            {
                chains[c].IsManaged(out var managed);
                if (managed == 0) continue;

                chains[c].EnumerateFrames(out var frameEnum);
                frameEnum.GetCount(out var total);
                if (total == 0) continue;
                frames = new ICorDebugFrame[total];
                frameEnum.Next(total, frames, out frameCount);
            }
            catch { continue; }

            for (var f = 0; f < frameCount; f++)
                yield return frames[f];
        }
    }

    public IReadOnlyList<StackFrame> GetStackFrames(int max = 64)
    {
        var result = new List<StackFrame>();

        foreach (var frame in WalkFrames())
        {
            if (result.Count >= max) break;

            // native and runtime-internal frames have no il and no source
            if (frame is not ICorDebugILFrame il)
            {
                result.Add(new StackFrame(result.Count, "[native frame]", "", 0, 0, 0, IsManaged: false));
                continue;
            }

            uint token = 0, ip = 0;
            try
            {
                il.GetFunctionToken(out token);
                il.GetIP(out ip, out _);
            }
            catch { }

            var sym = SymbolsForFrame(il);
            var method = sym?.GetMethodName(token) ?? $"0x{token:X8}";

            var file = "";
            var line = 0;
            if (sym != null && sym.TryGetLineForOffset(token, ip, out var f2, out var l2)) { file = f2; line = l2; }

            result.Add(new StackFrame(result.Count, method, file, line, token, ip, IsManaged: true));
        }

        return result;
    }

    public int SelectedFrame
    {
        get { EnsureFrameSelected(); return _selectedFrame; }
    }

    /// after an interrupt the leaf is often a native frame with nothing to show, so
    /// land the user on the innermost frame that has source instead
    void EnsureFrameSelected()
    {
        if (_selectedFrame >= 0) return;

        _selectedFrame = 0;
        var frames = GetStackFrames();
        var firstWithSource = frames.FirstOrDefault(f => f.Line > 0);
        if (firstWithSource != null) _selectedFrame = firstWithSource.Index;
    }

    public bool SelectFrame(int index)
    {
        EnsureFrameSelected();
        var frames = GetStackFrames();
        if (index < 0 || index >= frames.Count) return false;
        _selectedFrame = index;
        return true;
    }

    /// the frame the user is currently inspecting, not necessarily the leaf
    bool TryGetFrame(out ICorDebugILFrame? ilFrame, out uint token, out uint ip)
    {
        ilFrame = null; token = 0; ip = 0;
        if (_stoppedThread == null) return false;
        EnsureFrameSelected();

        var index = 0;
        foreach (var frame in WalkFrames())
        {
            if (index++ != _selectedFrame) continue;
            if (frame is not ICorDebugILFrame il) return false;
            ilFrame = il;
            il.GetFunctionToken(out token);
            il.GetIP(out ip, out _);
            return true;
        }

        return false;
    }

    internal static string GetModuleName(ICorDebugModule module)
    {
        try
        {
            module.GetName(0, out var needed, null);
            if (needed == 0) return "";
            var buf = new char[needed];
            module.GetName(needed, out var written, buf);
            return new string(buf, 0, (int)Math.Max(0, written - 1));
        }
        catch { return ""; }
    }

    public void Dispose()
    {
        Terminate();
        Gc.Dispose();
        _child?.Dispose();
        CloseProc();
        foreach (var s in _symbols) s.Dispose();
        _symbols.Clear();
    }
}
