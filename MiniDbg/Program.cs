using MiniDbg.Cli;
using MiniDbg.Session;

namespace MiniDbg;

public static class Program
{
    // com callbacks arrive on runtime-owned threads, so stay out of an sta
    [MTAThread]
    public static int Main(string[] argv)
    {
        // client side of persistent sessions: talk to a server, never debug in this process
        if (argv.Length > 0)
            switch (argv[0])
            {
                case "--help" or "-h" or "/?": return Help.Show(argv.Length > 1 ? argv[1] : null);
                case "--feedback": return Help.Feedback(string.Join(' ', argv[1..]));
                case "--sessions": return Sessions.List();
                case "--start" when argv.Length >= 2: return Sessions.Start(argv[1], argv[2..]);
                case "--send" when argv.Length >= 3: return Sessions.Send(argv[1], string.Join(' ', argv[2..]));
                case "--stop" when argv.Length == 2: return Sessions.Stop(argv[1]);
                case "--start" or "--send" or "--stop":
                    Console.Error.WriteLine("usage: --start NAME target [args] | --send NAME request | --stop NAME | --sessions");
                    return 2;
            }

        var options = Options.Parse(argv);
        if (options.NoColor) Theme.Disable();

        var renderer = new Renderer();
        using var session = new DebugSession();
        if (!options.Json) renderer.Attach(session);
        var commands = new Commands(session, renderer, options);

        if (options.Serve != null) return JsonMode.Serve(session, renderer, commands, options);
        if (options.Json) return JsonMode.Run(session, renderer, commands, options);
        if (options.Tui) return Tui.Run(session, renderer, commands, options);

        Console.WriteLine(Theme.Prefix("minidbg") + " - minimal .net debugger. type 'help' for commands.");
        if (commands.Target != null) Renderer.Info($"target: {commands.Target}");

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
            Complete = prefix => Commands.Names.Where(c => c.StartsWith(prefix, StringComparison.Ordinal)).ToList(),
        };

        var pump = new InputPump(reader, Theme.Prompt("(minidbg) "));
        foreach (var startup in options.StartupCommands) pump.PushBack(startup);

        while (true)
        {
            WritePrompt();
            var line = pump.Next();
            if (line == null) break;

            var outcome = commands.Execute(line);
            if (outcome == Outcome.Quit) break;
            if (outcome == Outcome.Resumed && ReportOrQuit(renderer, session, pump)) break;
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
}

sealed class Options
{
    public string? Target;
    public List<string> TargetArgs = [];
    public List<string> StartupCommands = [];
    public bool NoColor;
    public bool NoRedirect;
    public bool Tui = true;
    public bool Json;
    public string? Serve;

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
                case "--tui":
                    break;
                case "--cli":
                    options.Tui = false;
                    break;
                case "--json":
                    options.Json = true;
                    options.Tui = false;
                    options.NoColor = true;
                    break;
                case "--serve" when i + 1 < argv.Length:
                    options.Serve = argv[++i];
                    options.Json = true;
                    options.Tui = false;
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

        // the full-screen view needs a real keyboard, so piped input gets the line mode
        if (Console.IsInputRedirected) options.Tui = false;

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
