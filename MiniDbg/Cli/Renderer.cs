using MiniDbg.Session;

namespace MiniDbg.Cli;

/// the only component in the debugger that writes to the console. it subscribes to the
/// engine's event stream and formats it; the engine has no idea a terminal exists.
public sealed class Renderer
{
    readonly SourceCache _sources = new();

    /// how many lines of source to show either side of the current line. shared by
    /// stops, frame selection and list, so context is consistent everywhere.
    public int ContextLines { get; set; } = 5;

    public void Attach(DebugSession session) => session.Event += Render;

    void Render(DebugEvent e)
    {
        switch (e)
        {
            case LaunchedEvent launched:
                Info($"launched pid {launched.Pid} (suspended)");
                break;

            case AttachedEvent:
                Info("runtime attached");
                break;

            case ModuleLoadedEvent module:
                if (DebugSession.Verbose)
                    Info($"module {Path.GetFileName(module.Path)} symbols={(module.HasSymbols ? "yes" : "no")}");
                break;

            case BreakpointBoundEvent bound:
                var where = bound.Locations > 1 ? $" ({bound.Locations} il locations)" : "";
                Info($"breakpoint {bound.Id} bound at {Path.GetFileName(bound.File)}:{bound.Line}{where}");
                break;

            case BreakpointFailedEvent failed:
                Fail($"failed to bind breakpoint {failed.Id}: {failed.Message}");
                break;

            case DebuggeeOutputEvent output:
                // dimmed and prefixed so program output never reads as debugger output
                var tag = output.IsError ? "err|" : "out|";
                Console.WriteLine(Theme.Dim(tag + " ") + output.Text);
                break;

            case DiagnosticEvent diag:
                if (diag.Level == DiagnosticLevel.Error) Fail(diag.Message);
                else Info(diag.Message);
                break;
        }
    }

    public static void Info(string message) =>
        Console.WriteLine(Theme.Prefix("[minidbg]") + " " + message);

    public static void Fail(string message) =>
        Console.WriteLine(Theme.Prefix("[minidbg]") + " " + Theme.Error(message));

    public static void Error(string message) =>
        Console.WriteLine(Theme.Error("error: " + message));

    public static void Plain(string message) => Console.WriteLine(message);

    public void ReportStop(DebugSession session, StopKind kind)
    {
        switch (kind)
        {
            case StopKind.Breakpoint:
                Console.WriteLine();
                Console.WriteLine(Theme.Banner("*** breakpoint hit ***"));
                ShowLocation(session, listSource: true);
                break;

            case StopKind.Interrupt:
                Console.WriteLine();
                Console.WriteLine(Theme.Banner("*** interrupted ***"));
                ShowLocation(session, listSource: true);
                break;

            case StopKind.Exception:
                Console.WriteLine();
                var ex = session.LastException;
                var headline = ex is { Unhandled: true } ? "*** unhandled exception ***" : "*** exception thrown ***";
                Console.WriteLine(Theme.Banner(headline));
                if (ex != null)
                {
                    Console.WriteLine($"  {Theme.Error(ex.TypeName)}: {ex.Message}");
                }
                ShowLocation(session, listSource: true);
                break;

            case StopKind.Step:
                ShowLocation(session, listSource: false);
                break;

            case StopKind.Exited:
                Console.WriteLine();
                Console.WriteLine(Theme.Banner("*** target exited ***"));
                break;

            default:
                Console.WriteLine(Theme.Banner("*** stopped (unknown reason) ***"));
                break;
        }
    }

    public void ShowLocation(DebugSession session, bool listSource)
    {
        if (!session.IsStopped) { Plain("not stopped"); return; }

        var location = session.GetLocation();
        if (location == null)
        {
            // stopped, but the leaf frame is native - a p/invoke or a runtime helper
            Plain("  stopped in native code (no managed frame)");
            return;
        }

        if (location.Line == 0)
        {
            Plain($"  at token 0x{location.MethodToken:X8}, il offset {location.IlOffset}");
            return;
        }

        Plain($"  at {Path.GetFileName(location.File)}:{location.Line}" +
              Theme.Dim($"  (token 0x{location.MethodToken:X8}, il offset {location.IlOffset})"));

        if (listSource) ListSource(location.File, location.Line, ContextLines);
    }

    public void ListSource(string file, int centre, int radius)
    {
        var lines = _sources.Read(file);
        if (lines == null) return;

        var first = Math.Max(1, centre - radius);
        var last = Math.Min(lines.Length, centre + radius);

        for (var n = first; n <= last; n++)
        {
            var current = n == centre;
            var gutter = current ? Theme.Marker(">") : " ";
            var number = Theme.LineNumber($"{n,5}");
            var text = current ? Theme.CurrentLine(lines[n - 1]) : lines[n - 1];
            Console.WriteLine($"{gutter} {number}  {text}");
        }
    }

    public void ShowStack(IReadOnlyList<StackFrame> frames, int selected, bool withSource)
    {
        if (frames.Count == 0) { Plain("no managed frames"); return; }

        foreach (var f in frames)
        {
            var marker = f.Index == selected ? Theme.Marker("*") : " ";
            var where = f.Line > 0
                ? $"{Path.GetFileName(f.File)}:{f.Line}"
                : Theme.Dim($"il offset {f.IlOffset}");
            Console.WriteLine($" {marker} #{f.Index}  {Theme.Name(f.Method)}  at {where}");
        }

        // the stack answers "how did I get here"; the source answers "where am I".
        // showing both is what makes a single command feel like a gui debugger.
        if (!withSource) return;

        var current = frames.FirstOrDefault(f => f.Index == selected);
        if (current is { Line: > 0 })
        {
            Console.WriteLine();
            ListSource(current.File, current.Line, ContextLines);
        }
    }

    public static void ShowLocals(IReadOnlyList<LocalVariable> locals)
    {
        if (locals.Count == 0) { Plain("  (no locals in scope)"); return; }

        foreach (var local in locals)
            Console.WriteLine($"  {Theme.Name(local.Name)} = {Theme.Value(local.Value)}");
    }

    public static void ShowInspect(InspectResult result)
    {
        Console.WriteLine($"  {Theme.Name(result.Path)} = {Theme.Value(result.Value)}");
        foreach (var child in result.Children)
            Console.WriteLine($"      {Theme.Name(child.Name)} = {Theme.Value(child.Value)}");
    }

    public static void ShowThreads(IReadOnlyList<ThreadInfo> threads)
    {
        if (threads.Count == 0) { Plain("no process"); return; }

        foreach (var t in threads)
        {
            var marker = t.IsCurrent ? Theme.Marker("*") : " ";
            Console.WriteLine($" {marker} thread {t.Id}  {Theme.Dim($"userState=0x{t.UserState:X}")}");
        }
    }

    public static void ShowBreakpoints(IReadOnlyList<BreakpointInfo> breakpoints)
    {
        if (breakpoints.Count == 0) { Plain("  no breakpoints"); return; }

        foreach (var bp in breakpoints)
        {
            var state = bp.Bound ? $"bound at line {bp.BoundLine}" : "pending";
            if (!bp.Enabled) state += ", disabled";
            if (bp.OneShot) state += ", one-shot";

            var extra = "";
            if (bp.Condition is { Length: > 0 }) extra += $"  if {bp.Condition}";
            if (bp.HitCount > 0) extra += Theme.Dim($"  (hit {bp.HitCount})");

            Console.WriteLine($"  {bp.Id}  {bp.File}:{bp.RequestedLine}  [{state}]{extra}");
        }
    }
}

/// source files are read once and reused; a stepping session hits the same file constantly
public sealed class SourceCache
{
    readonly Dictionary<string, string[]?> _cache = new(StringComparer.OrdinalIgnoreCase);

    public string[]? Read(string path)
    {
        if (_cache.TryGetValue(path, out var cached)) return cached;

        string[]? lines = null;
        try { if (File.Exists(path)) lines = File.ReadAllLines(path); }
        catch { }

        _cache[path] = lines;
        return lines;
    }
}
