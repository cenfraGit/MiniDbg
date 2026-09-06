using MiniDbg.Cli;
using MiniDbg.Session;

namespace MiniDbg;

public static class Program
{
    static readonly string[] Commands =
    [
        "help", "file", "run", "break", "continue", "next", "step", "finish",
        "locals", "print", "where", "backtrace", "frame", "up", "down", "list", "threads",
        "info", "input", "interrupt", "catch", "tbreak", "delete", "disable", "enable",
        "set", "thread", "attach", "listsize", "exit",
    ];

    // com callbacks arrive on runtime-owned threads, so stay out of an sta
    [MTAThread]
    public static int Main(string[] argv)
    {
        var options = Options.Parse(argv);
        if (options.NoColor) Theme.Disable();

        var renderer = new Renderer();
        using var session = new DebugSession();
        renderer.Attach(session);

        Console.WriteLine(Theme.Prefix("minidbg") + " - minimal .net debugger. type 'help' for commands.");

        var target = options.Target;
        if (target != null) Renderer.Info($"target: {target}");

        // ctrl+c breaks into the running program instead of killing the debugger.
        // it fires on a threadpool thread while the repl is blocked in WaitForStop.
        Console.CancelKeyPress += (_, e) =>
        {
            if (session.IsRunning && !session.IsStopped)
            {
                e.Cancel = true;
                if (!session.Break()) Renderer.Fail("could not interrupt the target");
            }
        };

        var reader = new LineReader(Path.Combine(Path.GetTempPath(), ".minidbg_history"))
        {
            Complete = prefix => Commands.Where(c => c.StartsWith(prefix, StringComparison.Ordinal)).ToList(),
        };

        var pump = new InputPump(reader, Theme.Prompt("(minidbg) "));
        foreach (var startup in options.StartupCommands) pump.PushBack(startup);

        while (true)
        {
            WritePrompt();
            var line = pump.Next();
            if (line == null) break;

            var parts = line.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) continue;

            var cmd = parts[0].ToLowerInvariant();
            var rest = parts.Skip(1).ToArray();

            try
            {
                switch (cmd)
                {
                    case "help" or "h":
                        PrintHelp();
                        break;

                    case "file":
                        if (rest.Length < 1) { Renderer.Error("usage: file <path to exe or dll>"); break; }
                        target = rest[0];
                        Renderer.Info($"target: {target}");
                        break;

                    case "break" or "b":
                        HandleBreak(session, rest, oneShot: false);
                        break;

                    case "tbreak":
                        HandleBreak(session, rest, oneShot: true);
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
                        if (target == null) { Renderer.Error("no target. use: file <path>"); break; }
                        session.Launch(target, options.TargetArgs, redirectStdio: !options.NoRedirect);
                        if (ReportOrQuit(renderer, session, pump)) { reader.SaveHistory(); session.Terminate(); return 0; }
                        break;

                    case "continue" or "c":
                        if (!session.IsStopped) { Renderer.Error("not stopped"); break; }
                        session.Continue();
                        if (ReportOrQuit(renderer, session, pump)) { reader.SaveHistory(); session.Terminate(); return 0; }
                        break;

                    case "next" or "n":
                        if (!session.Step(DebugSession.StepMode.Over)) { Renderer.Error("not stopped"); break; }
                        if (ReportOrQuit(renderer, session, pump)) { reader.SaveHistory(); session.Terminate(); return 0; }
                        break;

                    case "step" or "s":
                        if (!session.Step(DebugSession.StepMode.Into)) { Renderer.Error("not stopped"); break; }
                        if (ReportOrQuit(renderer, session, pump)) { reader.SaveHistory(); session.Terminate(); return 0; }
                        break;

                    case "finish" or "fin":
                        if (!session.Step(DebugSession.StepMode.Out)) { Renderer.Error("not stopped"); break; }
                        if (ReportOrQuit(renderer, session, pump)) { reader.SaveHistory(); session.Terminate(); return 0; }
                        break;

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
                        if (rest.Length == 0) { Renderer.Error("usage: print <name>[.field][[index]]"); break; }
                        var result = session.Evaluate(string.Concat(rest), out var why);
                        if (result == null) { Renderer.Error(why); break; }
                        Renderer.ShowInspect(result);
                        break;

                    case "list":
                        HandleList(renderer, session, rest);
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
                        if (rest.Length == 0 || !uint.TryParse(rest[0], out var wantThread))
                        {
                            Renderer.Error("usage: thread <id>");
                            break;
                        }
                        if (!session.SelectThread(wantThread)) { Renderer.Error($"no thread {wantThread}"); break; }
                        renderer.ShowLocation(session, listSource: true);
                        break;

                    case "info":
                        Renderer.ShowBreakpoints(session.GetBreakpoints());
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
                            default: Renderer.Error("usage: catch throw | unhandled | off"); continue;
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
                        reader.SaveHistory();
                        session.Terminate();
                        return 0;

                    default:
                        Renderer.Error($"unknown command '{cmd}'. try 'help'.");
                        break;
                }
            }
            catch (Exception ex)
            {
                Renderer.Error(ex.Message);
            }
        }

        reader.SaveHistory();
        session.Terminate();
        return 0;
    }

    /// returns true if the user asked to quit while the target was running
    static bool ReportOrQuit(Renderer renderer, DebugSession session, InputPump pump)
    {
        var kind = WaitForStop(session, pump, out var quit);
        if (quit) return true;

        renderer.ReportStop(session, kind);
        return false;
    }

    /// the repl owns the prompt so it always lands after the previous command's output.
    /// suppressed for scripted input, where it would just be noise in the transcript.
    static void WritePrompt()
    {
        if (!Console.IsInputRedirected) Console.Write(Theme.Prompt("(minidbg) "));
    }

    /// waits for the target to stop while still servicing typed commands, so an
    /// "interrupt" can be delivered to a program that would otherwise never stop.
    ///
    /// quit has to be serviced here too: a server sits in Continue forever, so a queued
    /// exit would never be reached and the only way out would be killing the terminal.
    static StopKind WaitForStop(DebugSession session, InputPump pump, out bool quitRequested)
    {
        quitRequested = false;

        while (true)
        {
            if (session.TryWaitForStop(50, out var kind)) return kind;
            if (!pump.TryNext(out var typed)) continue;

            switch (typed.Trim().ToLowerInvariant())
            {
                case "interrupt" or "int":
                    if (!session.Break()) Renderer.Error("could not interrupt the target");
                    break;

                // only for a human at a terminal. a script is a sequence, so a queued
                // exit must wait its turn or "run; exit" would quit before the target
                // has even finished.
                case "exit" or "quit" or "q" when !Console.IsInputRedirected:
                    quitRequested = true;
                    return StopKind.Error;

                default:
                    // not ours to handle while running; the repl gets it after the stop
                    pump.PushBack(typed);
                    break;
            }
        }
    }

    static void HandleList(Renderer renderer, DebugSession session, string[] rest)
    {
        var location = session.GetLocation();
        if (location == null || location.Line == 0) { Renderer.Error("not stopped in source"); return; }

        var centre = rest.Length > 0 && int.TryParse(rest[0], out var requested) ? requested : location.Line;
        renderer.ListSource(location.File, centre, renderer.ContextLines);
    }

    static void HandleBreak(DebugSession session, string[] rest, bool oneShot)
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
        Console.WriteLine("""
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
          thread <id>            switch to another managed thread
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
          threads                list managed threads
          info                   list breakpoints
          interrupt              break into a running target (same as ctrl+c)
          input <text>           send a line to the target's stdin
          exit                   kill the target and quit

          ctrl+c                 break into a running target
        """);
    }
}

sealed class Options
{
    public string? Target;
    public List<string> TargetArgs = [];
    public List<string> StartupCommands = [];
    public bool NoColor;
    public bool NoRedirect;

    public static Options Parse(string[] argv)
    {
        var options = new Options();

        for (var i = 0; i < argv.Length; i++)
        {
            switch (argv[i])
            {
                case "--no-color":
                    options.NoColor = true;
                    break;
                case "--no-redirect":
                    options.NoRedirect = true;
                    break;
                case "--attach" when i + 1 < argv.Length:
                    options.StartupCommands.Add($"attach {argv[++i]}");
                    break;
                case "--break" when i + 1 < argv.Length:
                    options.StartupCommands.Add($"break {argv[++i]}");
                    break;
                case "--eval" or "-e" when i + 1 < argv.Length:
                    options.StartupCommands.Add(argv[++i]);
                    break;
                case "--args":
                    // everything after --args belongs to the debuggee, not to us
                    options.TargetArgs.AddRange(argv.Skip(i + 1));
                    i = argv.Length;
                    break;
                default:
                    if (options.Target == null) options.Target = argv[i];
                    else options.TargetArgs.Add(argv[i]);
                    break;
            }
        }

        // a .minidbgrc in the working directory runs before the interactive prompt
        try
        {
            if (File.Exists(".minidbgrc"))
                options.StartupCommands.AddRange(
                    File.ReadAllLines(".minidbgrc")
                        .Select(l => l.Trim())
                        .Where(l => l.Length > 0 && !l.StartsWith('#')));
        }
        catch { }

        return options;
    }
}
