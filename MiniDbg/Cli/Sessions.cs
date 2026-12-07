using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace MiniDbg.Cli;

/// named debug sessions that outlive the command that started them. the server side is
/// "--serve NAME" (JsonMode.Serve); this file is the registry it writes and the client
/// commands that talk to it: --start, --send, --stop and --sessions.
static class Sessions
{
    static string Dir => Path.Combine(Path.GetTempPath(), "minidbg-sessions");

    static string FileFor(string name) => Path.Combine(Dir, name + ".json");

    public static string PipeName(string name) => "minidbg-" + name;

    public static bool ValidName(string name) =>
        name.Length is > 0 and <= 32 && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    public static void Register(string name, string? target)
    {
        Directory.CreateDirectory(Dir);
        File.WriteAllText(FileFor(name), JsonSerializer.Serialize(new { pid = Environment.ProcessId, target }));
    }

    public static void Unregister(string name)
    {
        try { File.Delete(FileFor(name)); } catch { }
    }

    /// the pid of a live session, or null. a registry file whose process is gone is stale
    /// (the server was killed) and gets cleaned up here.
    static int? LivePid(string name, out string? target)
    {
        target = null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(FileFor(name)));
            var pid = doc.RootElement.GetProperty("pid").GetInt32();
            if (doc.RootElement.TryGetProperty("target", out var t)) target = t.GetString();
            try { Process.GetProcessById(pid).Dispose(); return pid; }
            catch (ArgumentException) { Unregister(name); return null; }
        }
        catch { return null; }
    }

    public static int List()
    {
        if (!Directory.Exists(Dir)) return 0;
        foreach (var file in Directory.GetFiles(Dir, "*.json"))
        {
            var name = Path.GetFileNameWithoutExtension(file);
            if (LivePid(name, out var target) is { } pid)
                Console.WriteLine($"{name}\tpid {pid}\t{target}");
        }
        return 0;
    }

    /// --start NAME target [args]: runs a --serve process in the background and returns once
    /// it is ready to take commands
    public static int Start(string name, string[] serverArgs)
    {
        if (!ValidName(name)) return Fail("a session name is 1 to 32 letters, digits, - or _");
        if (LivePid(name, out _) != null) return Fail($"session {name} already exists (--stop {name} first)");

        var psi = new ProcessStartInfo
        {
            FileName = Environment.ProcessPath!,
            // shell execute does not pass our handles on. with redirected or inherited pipes, a
            // caller reading our output would wait for the server to finish as well.
            UseShellExecute = true,
            WindowStyle = ProcessWindowStyle.Hidden,
        };
        var parts = new List<string>();
        if (Path.GetFileNameWithoutExtension(psi.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            parts.Add(typeof(Program).Assembly.Location);
        parts.AddRange(["--serve", name, .. serverArgs]);
        // shell execute takes one string, so each argument is quoted by hand
        psi.Arguments = string.Join(' ', parts.Select(x => "\"" + x.Replace("\"", "\\\"") + "\""));

        using var server = Process.Start(psi)!;

        // the server registers itself after its startup commands have run
        var until = Environment.TickCount64 + 30_000;
        while (Environment.TickCount64 < until)
        {
            if (File.Exists(FileFor(name)) && LivePid(name, out _) == server.Id)
            {
                Console.WriteLine($"started {name} (pid {server.Id})");
                return 0;
            }
            if (server.HasExited) return Fail($"the server ended before it was ready (exit code {server.ExitCode})");
            Thread.Sleep(100);
        }

        try { server.Kill(true); } catch { }
        return Fail("timed out waiting for the server to start");
    }

    /// --send NAME request: one request, one reply line on stdout. exit code 0 when the
    /// reply is ok, 1 when it is not, 2 when there is no such session.
    public static int Send(string name, string request)
    {
        if (!ValidName(name)) return Fail("a session name is 1 to 32 letters, digits, - or _", 2);

        using var pipe = new NamedPipeClientStream(".", PipeName(name), PipeDirection.InOut, PipeOptions.CurrentUserOnly);
        try { pipe.Connect(5_000); }
        catch (TimeoutException) { return Fail($"no session named {name} (see --sessions)", 2); }

        var input = new StreamReader(pipe, new UTF8Encoding(false));
        var output = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true };

        // the first line is the ready banner, not an answer
        if (input.ReadLine() == null) return Fail("the session closed the connection", 2);

        output.WriteLine(request);
        var reply = input.ReadLine();
        if (reply == null) return Fail("the session ended without answering", 2);

        Console.WriteLine(reply);
        try
        {
            using var doc = JsonDocument.Parse(reply);
            return doc.RootElement.TryGetProperty("ok", out var ok) && ok.GetBoolean() ? 0 : 1;
        }
        catch (JsonException) { return 1; }
    }

    public static int Stop(string name)
    {
        if (!ValidName(name)) return Fail("a session name is 1 to 32 letters, digits, - or _", 2);
        if (LivePid(name, out _) is not { } pid) return Fail($"no session named {name} (see --sessions)", 2);

        try { Send(name, "exit"); } catch { }

        try
        {
            using var server = Process.GetProcessById(pid);
            if (!server.WaitForExit(5_000)) server.Kill(true);
        }
        catch (ArgumentException) { }

        Unregister(name);
        Console.WriteLine($"stopped {name}");
        return 0;
    }

    static int Fail(string message, int code = 1)
    {
        Console.Error.WriteLine("error: " + message);
        return code;
    }
}
