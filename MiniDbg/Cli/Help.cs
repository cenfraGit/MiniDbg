using System.Reflection;

namespace MiniDbg.Cli;

/// --help, --help agent and --feedback: how other tools on this machine find out what
/// minidbg is, where its code lives, and where to report what is missing.
static class Help
{
    // MINIDBG_HOME is only here so tests do not write into the real log
    static string Home => Environment.GetEnvironmentVariable("MINIDBG_HOME")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".minidbg");

    public static string FeedbackFile => Path.Combine(Home, "feedback.md");

    static string SourceDir()
    {
        var dir = typeof(Help).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "SourceDir")?.Value;
        // the csproj folder is one level below the repo root
        return dir == null ? "(unknown)" : Path.GetFullPath(Path.Combine(dir, ".."));
    }

    public static int Show(string? topic)
    {
        if (topic == "agent") { Console.WriteLine(Agent); return 0; }

        Console.WriteLine($"""
            minidbg - minimal console debugger for .net (ICorDebug)

            usage:
              minidbg <exe> [args]            full-screen debugger (--cli for the line prompt)
              minidbg --json <exe>            json line protocol on stdin/stdout, for agents
              minidbg --start NAME <exe>      background session that outlives the command
              minidbg --send NAME "<request>" one request, one json reply line
              minidbg --stop NAME | --sessions
              minidbg --feedback "text"       report a bug or missing feature (no text: show the log)
              minidbg --help agent            how an agent should drive it

            exe:      {Environment.ProcessPath}
            source:   {SourceDir()}   (README.md explains the design)
            feedback: {FeedbackFile}
            """);
        return 0;
    }

    public static int Feedback(string text)
    {
        if (text.Length == 0)
        {
            Console.WriteLine(File.Exists(FeedbackFile) ? File.ReadAllText(FeedbackFile) : "no feedback yet");
            return 0;
        }

        Directory.CreateDirectory(Home);
        // one write call per entry, so two agents appending at once do not interleave
        File.AppendAllText(FeedbackFile,
            $"## {DateTime.Now:yyyy-MM-dd HH:mm} - {Directory.GetCurrentDirectory()}\n{text}\n\n");
        Console.WriteLine($"logged to {FeedbackFile}");
        return 0;
    }

    const string Agent = """
        minidbg for agents

        start a session, talk to it with separate commands, stop it when done:

          minidbg --start bug1 C:\path\to\app.exe
          minidbg --send bug1 "break Program.cs:63"
          minidbg --send bug1 "run"
          minidbg --send bug1 "locals"
          minidbg --send bug1 "print order.Total * 2"
          minidbg --send bug1 "next"
          minidbg --stop bug1

        every --send prints exactly one json line and exits 0 when "ok" is true, 1 when it
        is false, 2 when there is no such session. the program stays stopped between calls.

        reading a reply:
          state.status       idle | running | stopped | exited
          state.exitCode     how the program ended (once exited)
          state.stop         why, line, method (file only when it changed since last reply)
          data               locals, bt, threads, print, info and gc answer in data
          text               everything else, same words a human would see
          programOutput      what the program printed
          error              why ok is false

        commands: break FILE:LINE, run, continue, next, step, finish, locals, print EXPR,
        bt, threads, info, gc, interrupt, wait. expressions can use + - * / % && || ==
        < >, indexing, .Member and .Length/.Count. method calls are not supported.

        long runs: {"cmd":"run","timeoutMs":5000} replies with "timedOut":true when the
        program is still going. then use wait (waits again) or interrupt (stops it).

        something missing or broken? do not work around it silently, log it:

          minidbg --feedback "print can not call methods, needed for order.Total()"

        sessions end themselves after 30 idle minutes. always --stop when done.
        """;
}
