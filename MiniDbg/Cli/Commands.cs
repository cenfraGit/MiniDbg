using MiniDbg.Session;

namespace MiniDbg.Cli;

public enum Outcome { None, Resumed, Quit }

/// the text command language, shared by the line repl and the tui's command box.
/// commands that let the target run return Resumed; waiting for the next stop is the
/// caller's job, because the repl blocks for it and the tui must not.
sealed class Commands(DebugSession session, Renderer renderer, Options options)
{
    public static readonly string[] Names =
    [
        "help", "file", "run", "break", "continue", "next", "step", "finish",
        "locals", "print", "where", "backtrace", "frame", "up", "down", "list", "threads",
        "info", "input", "interrupt", "catch", "tbreak", "delete", "disable", "enable",
        "set", "thread", "attach", "listsize", "gc", "exit",
    ];

    public string? Target { get; set; } = options.Target;

    // the text after the command word with its spacing intact, which expressions need
    string _args = "";

    public Outcome Execute(string line)
    {
        var parts = line.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return Outcome.None;

        var cmd = parts[0].ToLowerInvariant();
        var rest = parts.Skip(1).ToArray();
        _args = line.Trim()[parts[0].Length..].Trim();

        try
        {
            return Dispatch(cmd, rest);
        }
        catch (Exception ex)
        {
            Renderer.Error(ex.Message);
            return Outcome.None;
        }
    }

    Outcome Dispatch(string cmd, string[] rest)
    {
        switch (cmd)
        {
            case "help" or "h":
                PrintHelp();
                break;

            case "file":
                if (rest.Length < 1) { Renderer.Error("usage: file <path to exe or dll>"); break; }
                Target = rest[0];
                Renderer.Info($"target: {Target}");
                break;

            case "break" or "b":
                HandleBreak(rest, oneShot: false);
                break;

            case "tbreak":
                HandleBreak(rest, oneShot: true);
                break;

            case "delete" or "d":
                if (rest.Length == 0)
                {
                    Renderer.Info($"deleted {session.DeleteAllBreakpoints()} breakpoint(s)");
                    break;
                }
                if (!int.TryParse(rest[0], out var toDelete) || !session.DeleteBreakpoint(toDelete))
                    Renderer.Error($"no breakpoint {rest[0]}");
                else
                    Renderer.Info($"deleted breakpoint {toDelete}");
                break;

            case "disable" or "enable":
                var turnOn = cmd == "enable";
                if (rest.Length == 0 || !int.TryParse(rest[0], out var toToggle))
                {
                    Renderer.Error($"usage: {cmd} <breakpoint id>");
                    break;
                }
                if (!session.SetBreakpointEnabled(toToggle, turnOn))
                    Renderer.Error($"no breakpoint {toToggle}");
                else
                    Renderer.Info($"breakpoint {toToggle} {(turnOn ? "enabled" : "disabled")}");
                break;

            case "set":
                if (!session.IsStopped) { Renderer.Error("not stopped"); break; }
                var assignment = string.Join(' ', rest);
                var eq = assignment.IndexOf('=');
                if (eq <= 0) { Renderer.Error("usage: set <path> = <value>"); break; }
                if (!session.SetValue(assignment[..eq].Trim(), assignment[(eq + 1)..].Trim(), out var setError))
                    Renderer.Error(setError);
                else
                    Renderer.Info($"{assignment[..eq].Trim()} updated");
                break;

            case "attach":
                if (rest.Length == 0 || !uint.TryParse(rest[0], out var attachPid))
                {
                    Renderer.Error("usage: attach <pid>");
                    break;
                }
                session.Attach(attachPid);
                break;

            case "run" or "r":
                if (Target == null) { Renderer.Error("no target. use: file <path>"); break; }
                session.Launch(Target, options.TargetArgs, redirectStdio: !options.NoRedirect);
                return Outcome.Resumed;

            case "continue" or "c":
                if (!session.IsStopped) { Renderer.Error("not stopped"); break; }
                session.Continue();
                return Outcome.Resumed;

            case "next" or "n":
                if (!session.Step(DebugSession.StepMode.Over)) { Renderer.Error("not stopped"); break; }
                return Outcome.Resumed;

            case "step" or "s":
                if (!session.Step(DebugSession.StepMode.Into)) { Renderer.Error("not stopped"); break; }
                return Outcome.Resumed;

            case "finish" or "fin":
                if (!session.Step(DebugSession.StepMode.Out)) { Renderer.Error("not stopped"); break; }
                return Outcome.Resumed;

            case "locals" or "l":
                if (!session.IsStopped) { Renderer.Error("not stopped"); break; }
                Renderer.ShowLocals(session.GetLocals());
                break;

            case "where" or "bt" or "backtrace":
                if (!session.IsStopped) { Renderer.Error("not stopped"); break; }
                // "bt" is the terse stack; "where" also shows where you are
                renderer.ShowStack(session.GetStackFrames(), session.SelectedFrame,
                    withSource: cmd == "where");
                break;

            case "listsize":
                if (rest.Length == 0 || !int.TryParse(rest[0], out var size) || size < 0)
                {
                    Renderer.Info($"listsize: {renderer.ContextLines}");
                    break;
                }
                renderer.ContextLines = Math.Min(size, 100);
                Renderer.Info($"listsize: {renderer.ContextLines}");
                break;

            case "frame" or "f":
                if (!session.IsStopped) { Renderer.Error("not stopped"); break; }
                if (rest.Length > 0 && int.TryParse(rest[0], out var wanted))
                {
                    if (!session.SelectFrame(wanted)) { Renderer.Error($"no frame {wanted}"); break; }
                }
                renderer.ShowLocation(session, listSource: true);
                break;

            case "up":
                if (!session.SelectFrame(session.SelectedFrame + 1)) { Renderer.Error("already at the outermost frame"); break; }
                renderer.ShowLocation(session, listSource: true);
                break;

            case "down":
                if (!session.SelectFrame(session.SelectedFrame - 1)) { Renderer.Error("already at the innermost frame"); break; }
                renderer.ShowLocation(session, listSource: true);
                break;

            case "print" or "p":
                if (!session.IsStopped) { Renderer.Error("not stopped"); break; }
                if (rest.Length == 0) { Renderer.Error("usage: print <expression>   e.g. print person.Home.City or print count * 2 + 1"); break; }
                var result = session.Evaluate(_args, out var why);
                if (result == null) { Renderer.Error(why); break; }
                Renderer.ShowInspect(result);
                break;

            case "list":
                HandleList(rest);
                break;

            case "threads" or "t":
                if (rest.Length > 0 && uint.TryParse(rest[0], out var threadId))
                {
                    if (!session.SelectThread(threadId)) { Renderer.Error($"no thread {threadId}"); break; }
                    renderer.ShowLocation(session, listSource: true);
                    break;
                }
                Renderer.ShowThreads(session.GetThreads());
                break;

            case "thread":
                if (rest.Length == 0)
                {
                    Renderer.Error("usage: thread <id or name>");
                    break;
                }

                // an id, or part of a thread's name or entry method for scripts that cannot know the ids
                if (!uint.TryParse(rest[0], out var wantThread))
                {
                    var found = session.GetThreads().FirstOrDefault(t => t.IsManaged
                        && (t.Name ?? t.Entry ?? "").Contains(rest[0], StringComparison.OrdinalIgnoreCase));
                    if (found == null) { Renderer.Error($"no managed thread matching '{rest[0]}'"); break; }
                    wantThread = found.Id;
                }
                if (!session.SelectThread(wantThread)) { Renderer.Error($"no thread {wantThread}"); break; }
                renderer.ShowLocation(session, listSource: true);
                break;

            case "info":
                Renderer.ShowBreakpoints(session.GetBreakpoints());
                break;

            case "gc":
                Renderer.ShowGc(session.Gc.Snapshot());
                break;

            case "catch":
                if (rest.Length == 0)
                {
                    Renderer.Info($"exception mode: {session.ExceptionMode.ToString().ToLowerInvariant()}");
                    break;
                }
                switch (rest[0].ToLowerInvariant())
                {
                    case "throw" or "thrown": session.ExceptionMode = ExceptionMode.Thrown; break;
                    case "unhandled": session.ExceptionMode = ExceptionMode.Unhandled; break;
                    case "off" or "none": session.ExceptionMode = ExceptionMode.Off; break;
                    default: Renderer.Error("usage: catch throw | unhandled | off"); return Outcome.None;
                }
                Renderer.Info($"exception mode: {session.ExceptionMode.ToString().ToLowerInvariant()}");
                break;

            case "interrupt" or "int":
                if (!session.IsRunning) { Renderer.Error("not running"); break; }
                if (session.IsStopped) { Renderer.Error("already stopped"); break; }
                if (!session.Break()) Renderer.Error("could not interrupt the target");
                break;

            case "input":
                if (!session.SendInput(string.Join(' ', rest)))
                    Renderer.Error("target has no redirected stdin");
                break;

            case "exit" or "quit" or "q":
                return Outcome.Quit;

            default:
                Renderer.Error($"unknown command '{cmd}'. try 'help'.");
                break;
        }

        return Outcome.None;
    }

    void HandleList(string[] rest)
    {
        var location = session.GetLocation();
        if (location == null || location.Line == 0) { Renderer.Error("not stopped in source"); return; }

        var centre = rest.Length > 0 && int.TryParse(rest[0], out var requested) ? requested : location.Line;
        renderer.ListSource(location.File, centre, renderer.ContextLines);
    }

    void HandleBreak(string[] rest, bool oneShot)
    {
        string file;
        int line;

        // "break Program.cs 17 if i == 3"
        string? condition = null;
        var ifIndex = Array.FindIndex(rest, a => a.Equals("if", StringComparison.OrdinalIgnoreCase));
        if (ifIndex >= 0)
        {
            condition = string.Join(' ', rest.Skip(ifIndex + 1));
            rest = rest.Take(ifIndex).ToArray();
        }

        if (rest.Length == 1 && rest[0].Contains(':') &&
            int.TryParse(rest[0][(rest[0].LastIndexOf(':') + 1)..], out line))
        {
            file = rest[0][..rest[0].LastIndexOf(':')];
        }
        else if (rest.Length >= 2 && int.TryParse(rest[1], out line))
        {
            file = rest[0];
        }
        else if (rest.Length == 1 && !rest[0].Contains(':'))
        {
            // no line number at all: treat it as a method name
            var byName = session.AddMethodBreakpoint(rest[0], oneShot, condition);
            if (!byName.Bound)
                Renderer.Info($"breakpoint {byName.Id} pending at method {rest[0]}");
            return;
        }
        else
        {
            Renderer.Error("usage: break <file> <line> | <file>:<line> | <Type>.<Method>");
            return;
        }

        var bp = session.AddBreakpoint(file, line, oneShot, condition);
        if (!bp.Bound)
            Renderer.Info($"breakpoint {bp.Id} pending at {file}:{line} (binds when the module loads)");
    }

    static void PrintHelp()
    {
        Renderer.Out.WriteLine("""
          file <path>            set the target exe or dll
          run                    launch the target and run to the first breakpoint
          attach <pid>           attach to an already-running .net process
          break <file> <line>    set a breakpoint (also: break Program.cs:15)
          break <Type>.<Method>  break on entry to a method by name
          tbreak <file> <line>   one-shot breakpoint, deleted after it fires
          break ... if <cond>    conditional: break Program.cs 63 if i == 3
          delete [id]            delete one breakpoint, or all of them
          enable / disable <id>  toggle a breakpoint without deleting it
          set <path> = <value>   assign to a primitive local, argument or field
          thread <id|name>      switch to another managed thread (by id or part of its name)
          continue               resume until the next breakpoint
          next                   step over the current line
          step                   step into a call on the current line
          finish                 run until the current method returns
          locals                 print locals and arguments of the current frame
          print <path>           inspect a value: print person.Home.City, print nums[2]
          where                  call stack plus source around the selected frame
          bt                     call stack only
          listsize <n>           lines of source shown either side (default 5)
          frame <n>              select a stack frame to inspect
          up / down              move one frame outward / inward
          list [line]            show source around the current stop
          catch <mode>           stop on exceptions: throw | unhandled (default) | off
          threads                list threads: name, entry method, cpu, state
          gc                     gc counts, heap sizes, recent collections, top allocators
          info                   list breakpoints
          interrupt              break into a running target (same as ctrl+c)
          input <text>           send a line to the target's stdin
          exit                   kill the target and quit

          ctrl+c                 break into a running target
        """);
    }
}
