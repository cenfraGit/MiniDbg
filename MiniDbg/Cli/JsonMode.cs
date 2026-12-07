using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using MiniDbg.Session;

namespace MiniDbg.Cli;

/// the front end for programs (scripts, ai agents) instead of people. it is a line
/// protocol over stdin and stdout, one request per line and exactly one json reply per
/// request, so a caller never has to guess where an answer ends.
///
/// a request is a plain command ("next") or an object:
///   {"id": 7, "cmd": "print i * 2", "timeoutMs": 5000}
/// every reply has ok, cmd, state, and the id when one was given. commands that read data
/// (locals, bt, threads, print, info, gc) answer in "data"; everything else answers in
/// "text", the same words the line prompt would print. a command that lets the program run
/// waits for the next stop, up to timeoutMs (30 seconds by default), and says timedOut
/// when the program is still going. "wait" waits again, "interrupt" stops it.
static class JsonMode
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

    sealed record State(string Status, int? SelectedFrame, StopInfo? Stop);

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

    public static int Run(DebugSession session, Renderer renderer, Commands commands, Options options)
    {
        var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };

        // things the engine reports on its own thread are held until the next reply
        var program = new List<ProgramLine>();
        var messages = new List<string>();
        var held = new object();
        session.Event += e =>
        {
            lock (held)
            {
                switch (e)
                {
                    case DebuggeeOutputEvent o: program.Add(new ProgramLine(o.IsError ? "stderr" : "stdout", o.Text)); break;
                    case BreakpointBoundEvent b: messages.Add($"breakpoint {b.Id} bound at {Path.GetFileName(b.File)}:{b.Line}"); break;
                    case BreakpointFailedEvent f: messages.Add($"failed to bind breakpoint {f.Id}: {f.Message}"); break;
                    case DiagnosticEvent d: messages.Add(d.Message); break;
                    case LaunchedEvent l: messages.Add($"launched pid {l.Pid}"); break;
                }
            }
        };

        StopKind? lastStop = null;

        State CurrentState()
        {
            var status = session.HasExited ? "exited" : session.IsStopped ? "stopped" : session.IsRunning ? "running" : "idle";
            if (!session.IsStopped || lastStop is not { } kind) return new State(status, null, null);

            var location = session.GetLocation();
            var frames = session.GetStackFrames();
            var frame = frames.FirstOrDefault(f => f.Index == session.SelectedFrame);
            var reason = kind.ToString().ToLowerInvariant();
            var exception = kind == StopKind.Exception ? session.LastException : null;
            return new State(status, session.SelectedFrame,
                new StopInfo(reason, location?.File, location?.Line ?? 0, frame?.Method, exception));
        }

        void Send(JsonElement? id, string cmd, bool ok, string? error, string? text, object? data, bool timedOut)
        {
            List<ProgramLine>? output = null;
            List<string>? notes = null;
            lock (held)
            {
                if (program.Count > 0) { output = [.. program]; program.Clear(); }
                if (messages.Count > 0) { notes = [.. messages]; messages.Clear(); }
            }

            text = text?.Replace("\r\n", "\n");
            var reply = new Reply(id, ok, cmd, error, string.IsNullOrEmpty(text) ? null : text, data,
                timedOut ? true : null, output, notes, CurrentState());
            stdout.WriteLine(JsonSerializer.Serialize(reply, Json));
        }

        // the first line says the protocol is up, so a caller can wait for it instead of sleeping
        stdout.WriteLine(JsonSerializer.Serialize(new
        {
            ready = true,
            protocol = 1,
            target = commands.Target,
            commands = Commands.Names,
        }, Json));

        // handles one request; returns true when the session should end
        bool Handle(string line)
        {
            line = line.Trim();
            if (line.Length == 0) return false;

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
                    {
                        Send(id, "", false, "a request needs a \"cmd\" string", null, null, false);
                        return false;
                    }
                    text = c.GetString()!.Trim();
                }
                catch (JsonException ex)
                {
                    Send(null, "", false, "not valid json: " + ex.Message, null, null, false);
                    return false;
                }
            }

            var parts = text.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) return false;
            var cmd = parts[0].ToLowerInvariant();
            var args = parts.Length > 1 ? parts[1].Trim() : "";

            // commands that read data answer with it as json. when the preconditions are not
            // met they fall through to the text path, which explains what is wrong.
            if (TryData(session, renderer, cmd, args, out var data))
            {
                Send(id, cmd, true, null, null, data, false);
                return false;
            }

            var writer = new StringWriter();
            Renderer.Out = writer;
            var outcome = cmd == "wait" ? Outcome.None : commands.Execute(text);

            var printed = writer.ToString().Trim();
            var failed = printed.StartsWith("error: ", StringComparison.Ordinal) || printed.Contains("\nerror: ");

            var timedOut = false;
            var waitFor = outcome == Outcome.Resumed || (cmd == "wait" && session.IsRunning && !session.IsStopped)
                          || (cmd is "interrupt" or "int" && !failed);
            if (waitFor && !failed)
            {
                // an interrupt is delivered at once, so it does not need the long wait
                var limit = cmd is "interrupt" or "int" ? Math.Min(timeoutMs, 5_000) : timeoutMs;
                lastStop = null;
                if (session.TryWaitForStop(limit, out var kind))
                {
                    lastStop = kind;
                    // output written just before an exit can still be on its way through the pipe
                    if (kind == StopKind.Exited) Thread.Sleep(150);
                    writer = new StringWriter();
                    Renderer.Out = writer;
                    renderer.ReportStop(session, kind);
                    printed = (printed + "\n" + writer).Trim();
                }
                else timedOut = true;
            }
            else if (cmd == "wait" && !session.IsRunning && !session.IsStopped)
            {
                printed = "nothing is running";
            }

            if (failed)
            {
                var message = printed.Replace("error: ", "");
                Send(id, cmd, false, message, null, null, false);
            }
            else Send(id, cmd, true, null, printed, null, timedOut);

            return outcome == Outcome.Quit;
        }

        foreach (var startup in options.StartupCommands)
            if (Handle(startup)) { session.Terminate(); return 0; }

        while (Console.In.ReadLine() is { } line)
            if (Handle(line)) break;

        session.Terminate();
        return 0;
    }

    /// the structured answer for a data command, or false when it is not one or the program
    /// is not in a state to answer
    static bool TryData(DebugSession session, Renderer renderer, string cmd, string args, out object? data)
    {
        data = null;

        switch (cmd)
        {
            case "locals" or "l" when session.IsStopped:
                data = session.GetLocals();
                return true;

            case "where" or "bt" or "backtrace" when session.IsStopped:
                data = session.GetStackFrames();
                return true;

            case "threads" or "t" when args.Length == 0 && session.IsStopped:
                data = session.GetThreads().Select(t => new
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

            case "print" or "p" when session.IsStopped && args.Length > 0:
                data = session.Evaluate(args, out _);
                return data != null;

            case "info":
                data = session.GetBreakpoints();
                return true;

            case "gc":
                var s = session.Gc.Snapshot();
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
