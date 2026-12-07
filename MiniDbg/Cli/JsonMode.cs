using System.IO.Pipes;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using MiniDbg.Session;

namespace MiniDbg.Cli;

/// the front end for programs (scripts, ai agents) instead of people. it is a line
/// protocol, one request per line and exactly one json reply per request, so a caller never
/// has to guess where an answer ends. it runs over stdin and stdout (--json) or, so that
/// one debugging session can outlive any single command, over a named pipe (--serve, used
/// through --start, --send and --stop).
///
/// a request is a plain command ("next") or an object:
///   {"id": 7, "cmd": "print i * 2", "timeoutMs": 5000}
/// every reply has ok, cmd and state, and the id when one was given. commands that read data
/// (locals, bt, threads, print, info, gc) answer in "data"; everything else answers in
/// "text", the same words the line prompt would print. a command that lets the program run
/// waits for the next stop, up to timeoutMs (30 seconds by default), and says timedOut
/// when the program is still going. "wait" waits again, "interrupt" stops it.
///
/// state.stop.file is only sent when it differs from the one in the previous reply, since a
/// full path on every reply is a lot of text for nothing.
sealed class JsonDriver
{
    const int DefaultTimeoutMs = 30_000;

    static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        // keep > + and quotes readable instead of > style escapes
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    sealed record ProgramLine(string Stream, string Text);

    sealed record StopInfo(string Reason, string? File, int Line, string? Method, ExceptionInfo? Exception);

    sealed record State(string Status, int? SelectedFrame, StopInfo? Stop, int? ExitCode);

    sealed record Reply(
        JsonElement? Id,
        bool Ok,
        string Cmd,
        string? Error,
        string? Text,
        object? Data,
        bool? TimedOut,
        IReadOnlyList<ProgramLine>? ProgramOutput,
        IReadOnlyList<string>? Messages,
        State State);

    readonly DebugSession _session;
    readonly Renderer _renderer;
    readonly Commands _commands;

    // things the engine reports on its own thread are held until the next reply
    readonly List<ProgramLine> _program = [];
    readonly List<string> _messages = [];
    readonly object _held = new();

    StopKind? _lastStop;
    string? _lastFile;

    public JsonDriver(DebugSession session, Renderer renderer, Commands commands)
    {
        _session = session;
        _renderer = renderer;
        _commands = commands;

        session.Event += e =>
        {
            lock (_held)
            {
                switch (e)
                {
                    case DebuggeeOutputEvent o: _program.Add(new ProgramLine(o.IsError ? "stderr" : "stdout", o.Text)); break;
                    case BreakpointBoundEvent b: _messages.Add($"breakpoint {b.Id} bound at {Path.GetFileName(b.File)}:{b.Line}"); break;
                    case BreakpointFailedEvent f: _messages.Add($"failed to bind breakpoint {f.Id}: {f.Message}"); break;
                    case DiagnosticEvent d: _messages.Add(d.Message); break;
                    case LaunchedEvent l: _messages.Add($"launched pid {l.Pid}"); break;
                }
            }
        };
    }

    /// the first line a client sees, so it can wait for it instead of sleeping
    public string Ready() => JsonSerializer.Serialize(new
    {
        ready = true,
        protocol = 1,
        target = _commands.Target,
        commands = Commands.Names,
    }, Json);

    /// a new client has not seen any file path yet, so the next stop has to spell it out
    public void NewClient() => _lastFile = null;

    State CurrentState()
    {
        var status = _session.HasExited ? "exited" : _session.IsStopped ? "stopped" : _session.IsRunning ? "running" : "idle";
        var exitCode = _session.HasExited ? _session.ExitCode : null;
        if (!_session.IsStopped || _lastStop is not { } kind) return new State(status, null, null, exitCode);

        var location = _session.GetLocation();
        var frame = _session.GetStackFrames().FirstOrDefault(f => f.Index == _session.SelectedFrame);

        var file = location?.File;
        if (file == _lastFile) file = null;
        else _lastFile = location?.File;

        var exception = kind == StopKind.Exception ? _session.LastException : null;
        return new State(status, _session.SelectedFrame,
            new StopInfo(kind.ToString().ToLowerInvariant(), file, location?.Line ?? 0, frame?.Method, exception), exitCode);
    }

    string Send(JsonElement? id, string cmd, bool ok, string? error, string? text, object? data, bool timedOut)
    {
        List<ProgramLine>? output = null;
        List<string>? notes = null;
        lock (_held)
        {
            if (_program.Count > 0) { output = [.. _program]; _program.Clear(); }
            if (_messages.Count > 0) { notes = [.. _messages]; _messages.Clear(); }
        }

        text = text?.Replace("\r\n", "\n");
        var reply = new Reply(id, ok, cmd, error, string.IsNullOrEmpty(text) ? null : text, data,
            timedOut ? true : null, output, notes, CurrentState());
        return JsonSerializer.Serialize(reply, Json);
    }

    /// handles one request line. returns the reply (null for a blank line) and whether the
    /// session should end.
    public string? Handle(string line, out bool quit)
    {
        quit = false;
        line = line.Trim();
        if (line.Length == 0) return null;

        JsonElement? id = null;
        var text = line;
        var timeoutMs = DefaultTimeoutMs;

        if (line.StartsWith('{'))
        {
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (root.TryGetProperty("id", out var idValue)) id = idValue.Clone();
                if (root.TryGetProperty("timeoutMs", out var t) && t.TryGetInt32(out var ms) && ms >= 0) timeoutMs = ms;
                if (!root.TryGetProperty("cmd", out var c) || c.ValueKind != JsonValueKind.String)
                    return Send(id, "", false, "a request needs a \"cmd\" string", null, null, false);
                text = c.GetString()!.Trim();
            }
            catch (JsonException ex)
            {
                return Send(null, "", false, "not valid json: " + ex.Message, null, null, false);
            }
        }

        var parts = text.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return null;
        var cmd = parts[0].ToLowerInvariant();
        var args = parts.Length > 1 ? parts[1].Trim() : "";

        // commands that read data answer with it as json. when the preconditions are not
        // met they fall through to the text path, which explains what is wrong.
        if (TryData(cmd, args, out var data)) return Send(id, cmd, true, null, null, data, false);

        var writer = new StringWriter();
        Renderer.Out = writer;
        var outcome = cmd == "wait" ? Outcome.None : _commands.Execute(text);

        var printed = writer.ToString().Trim();
        var failed = printed.StartsWith("error: ", StringComparison.Ordinal) || printed.Contains("\nerror: ");

        var timedOut = false;
        var interrupting = cmd is "interrupt" or "int";
        var waitFor = outcome == Outcome.Resumed || (cmd == "wait" && _session.IsRunning && !_session.IsStopped)
                      || (interrupting && !failed);
        if (waitFor && !failed)
        {
            // an interrupt is delivered at once, so it does not need the long wait
            var limit = interrupting ? Math.Min(timeoutMs, 5_000) : timeoutMs;
            _lastStop = null;
            if (_session.TryWaitForStop(limit, out var kind))
            {
                _lastStop = kind;
                // output written just before an exit can still be on its way through the pipe
                if (kind == StopKind.Exited) Thread.Sleep(150);
                writer = new StringWriter();
                Renderer.Out = writer;
                _renderer.ReportStop(_session, kind);
                printed = (printed + "\n" + writer).Trim();
            }
            else timedOut = true;
        }
        else if (cmd == "wait" && !_session.IsRunning && !_session.IsStopped)
        {
            printed = "nothing is running";
        }

        quit = outcome == Outcome.Quit;

        return failed
            ? Send(id, cmd, false, printed.Replace("error: ", ""), null, null, false)
            : Send(id, cmd, true, null, printed, null, timedOut);
    }

    /// the structured answer for a data command, or false when it is not one or the program
    /// is not in a state to answer
    bool TryData(string cmd, string args, out object? data)
    {
        data = null;

        switch (cmd)
        {
            case "locals" or "l" when _session.IsStopped:
                data = _session.GetLocals();
                return true;

            case "where" or "bt" or "backtrace" when _session.IsStopped:
                data = _session.GetStackFrames();
                return true;

            case "threads" or "t" when args.Length == 0 && _session.IsStopped:
                data = _session.GetThreads().Select(t => new
                {
                    t.Id,
                    t.IsCurrent,
                    t.IsManaged,
                    t.Name,
                    t.Entry,
                    CpuSeconds = Math.Round(t.Cpu.TotalSeconds, 3),
                    State = string.Join(", ", new[] { Renderer.StateText(t.UserState), t.OsState }.Where(s => s.Length > 0)),
                    AllocatedBytes = t.Allocated,
                }).ToList();
                return true;

            case "print" or "p" when _session.IsStopped && args.Length > 0:
                data = _session.Evaluate(args, out _);
                return data != null;

            case "info":
                data = _session.GetBreakpoints();
                return true;

            case "gc":
                var s = _session.Gc.Snapshot();
                data = new
                {
                    s.Status,
                    Collections = new { Gen0 = s.Collections[0], Gen1 = s.Collections[1], Gen2 = s.Collections[2] },
                    HeapBytes = new { Gen0 = s.HeapBytes[0], Gen1 = s.HeapBytes[1], Gen2 = s.HeapBytes[2], Loh = s.HeapBytes[3], Poh = s.HeapBytes[4] },
                    Recent = s.Recent.Take(10),
                    s.AllocatedBytes,
                    s.AllocBytesPerSecond,
                    TopTypes = s.TopTypes.Select(t => new { t.Type, t.Bytes }),
                    s.WorkingSet,
                    s.PrivateWorkingSet,
                };
                return true;

            default:
                return false;
        }
    }
}

static class JsonMode
{
    /// --json: requests on stdin, replies on stdout, until stdin closes or "exit"
    public static int Run(DebugSession session, Renderer renderer, Commands commands, Options options)
    {
        var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        var driver = new JsonDriver(session, renderer, commands);

        stdout.WriteLine(driver.Ready());

        foreach (var startup in options.StartupCommands)
        {
            if (driver.Handle(startup, out var quit) is { } reply) stdout.WriteLine(reply);
            if (quit) { session.Terminate(); return 0; }
        }

        while (Console.In.ReadLine() is { } line)
        {
            if (driver.Handle(line, out var quit) is { } reply) stdout.WriteLine(reply);
            if (quit) break;
        }

        session.Terminate();
        return 0;
    }

    /// a session left alone this long is abandoned: the target is killed and the server ends
    static readonly TimeSpan IdleLimit = TimeSpan.FromMinutes(30);

    /// --serve NAME: the same protocol over a named pipe, one client at a time. the debugger
    /// and the target stay alive between clients, which is the point: an agent can run a
    /// command, go away, and come back to the same stopped program.
    public static int Serve(DebugSession session, Renderer renderer, Commands commands, Options options)
    {
        var name = options.Serve!;
        var driver = new JsonDriver(session, renderer, commands);

        foreach (var startup in options.StartupCommands)
        {
            driver.Handle(startup, out var quit);
            if (quit) { session.Terminate(); return 0; }
        }

        Sessions.Register(name, commands.Target);
        try
        {
            while (true)
            {
                // CurrentUserOnly keeps other accounts on the machine out of someone's debugger
                using var pipe = new NamedPipeServerStream(Sessions.PipeName(name), PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

                try { pipe.WaitForConnectionAsync(new CancellationTokenSource(IdleLimit).Token).GetAwaiter().GetResult(); }
                catch (OperationCanceledException) { break; }

                var input = new StreamReader(pipe, new UTF8Encoding(false));
                var output = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true };

                try
                {
                    driver.NewClient();
                    output.WriteLine(driver.Ready());

                    var ended = false;
                    while (input.ReadLine() is { } line)
                    {
                        if (driver.Handle(line, out var quit) is { } reply) output.WriteLine(reply);
                        if (quit) { ended = true; break; }
                    }
                    if (ended) break;
                }
                catch (IOException)
                {
                    // the client went away mid-reply. the session is still good for the next one.
                }
            }
        }
        finally
        {
            Sessions.Unregister(name);
            session.Terminate();
        }

        return 0;
    }
}
