using System.Collections.Concurrent;

namespace MiniDbg.Cli;

/// reads commands on a background thread so the repl can stay responsive while the
/// target is running. that is what makes "interrupt" possible: without it the repl is
/// blocked in WaitForStop and the only way to break in is a console signal.
///
/// lines that arrive while we are waiting for a stop and are not interrupt commands are
/// pushed back, so scripted input keeps its ordering.
///
/// this thread deliberately does not print the prompt. it starts its next read the
/// instant the repl dequeues a command, which is before that command has produced any
/// output, so a prompt written here ends up above the output it should follow.
public sealed class InputPump
{
    readonly BlockingCollection<string> _lines = new();
    readonly Queue<string> _pushback = new();

    public InputPump(LineReader reader, string prompt)
    {
        var thread = new Thread(() =>
        {
            try
            {
                while (true)
                {
                    var line = reader.Read(prompt);
                    if (line == null) break;
                    _lines.Add(line);
                }
            }
            catch { }
            finally { _lines.CompleteAdding(); }
        })
        { IsBackground = true, Name = "minidbg-input" };

        thread.Start();
    }

    public string? Next()
    {
        if (_pushback.Count > 0) return _pushback.Dequeue();
        try { return _lines.Take(); }
        catch (InvalidOperationException) { return null; }
    }

    public bool TryNext(out string line)
    {
        if (_pushback.Count > 0) { line = _pushback.Dequeue(); return true; }
        return _lines.TryTake(out line!, 0);
    }

    public void PushBack(string line) => _pushback.Enqueue(line);
}
