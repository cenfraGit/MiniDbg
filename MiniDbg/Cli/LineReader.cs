namespace MiniDbg.Cli;

/// a small readline: history, cursor movement and tab completion.
///
/// falls back to Console.ReadLine when stdin is not a terminal, which is how the test
/// suite drives the debugger - ReadKey throws on a redirected stdin.
public sealed class LineReader
{
    readonly List<string> _history = new();
    readonly string _historyFile;

    public Func<string, IReadOnlyList<string>>? Complete { get; set; }

    public LineReader(string historyFile)
    {
        _historyFile = historyFile;
        try
        {
            if (File.Exists(_historyFile))
                _history.AddRange(File.ReadAllLines(_historyFile).TakeLast(500));
        }
        catch { }
    }

    public void SaveHistory()
    {
        try { File.WriteAllLines(_historyFile, _history.TakeLast(500)); }
        catch { }
    }

    public string? Read(string prompt)
    {
        if (Console.IsInputRedirected)
        {
            // no prompt when scripted: the pump reads ahead, so prompts would all be
            // printed up front and the transcript would be nonsense
            return Console.ReadLine();
        }

        // the prompt is written by the repl when it is actually ready for input, not
        // here: this runs on the pump thread, which reads ahead of the repl. it is still
        // needed for Repaint to redraw the line correctly.
        var buffer = new System.Text.StringBuilder();
        var cursor = 0;
        var historyIndex = _history.Count;

        while (true)
        {
            ConsoleKeyInfo key;
            try { key = Console.ReadKey(intercept: true); }
            catch (InvalidOperationException) { return Console.ReadLine(); }

            switch (key.Key)
            {
                case ConsoleKey.Enter:
                    Console.WriteLine();
                    var line = buffer.ToString();
                    if (line.Trim().Length > 0 && (_history.Count == 0 || _history[^1] != line))
                        _history.Add(line);
                    return line;

                case ConsoleKey.Backspace when cursor > 0:
                    buffer.Remove(--cursor, 1);
                    Repaint(prompt, buffer, cursor);
                    break;

                case ConsoleKey.Delete when cursor < buffer.Length:
                    buffer.Remove(cursor, 1);
                    Repaint(prompt, buffer, cursor);
                    break;

                case ConsoleKey.LeftArrow when cursor > 0:
                    cursor--;
                    Repaint(prompt, buffer, cursor);
                    break;

                case ConsoleKey.RightArrow when cursor < buffer.Length:
                    cursor++;
                    Repaint(prompt, buffer, cursor);
                    break;

                case ConsoleKey.Home:
                    cursor = 0;
                    Repaint(prompt, buffer, cursor);
                    break;

                case ConsoleKey.End:
                    cursor = buffer.Length;
                    Repaint(prompt, buffer, cursor);
                    break;

                case ConsoleKey.UpArrow when historyIndex > 0:
                    historyIndex--;
                    buffer.Clear().Append(_history[historyIndex]);
                    cursor = buffer.Length;
                    Repaint(prompt, buffer, cursor);
                    break;

                case ConsoleKey.DownArrow when historyIndex < _history.Count - 1:
                    historyIndex++;
                    buffer.Clear().Append(_history[historyIndex]);
                    cursor = buffer.Length;
                    Repaint(prompt, buffer, cursor);
                    break;

                case ConsoleKey.DownArrow:
                    historyIndex = _history.Count;
                    buffer.Clear();
                    cursor = 0;
                    Repaint(prompt, buffer, cursor);
                    break;

                case ConsoleKey.Tab:
                    ApplyCompletion(buffer, ref cursor);
                    Repaint(prompt, buffer, cursor);
                    break;

                default:
                    if (!char.IsControl(key.KeyChar))
                    {
                        buffer.Insert(cursor++, key.KeyChar);
                        Repaint(prompt, buffer, cursor);
                    }
                    break;
            }
        }
    }

    void ApplyCompletion(System.Text.StringBuilder buffer, ref int cursor)
    {
        if (Complete == null) return;

        var text = buffer.ToString();
        var matches = Complete(text);
        if (matches.Count == 0) return;

        if (matches.Count == 1)
        {
            buffer.Clear().Append(matches[0]);
            cursor = buffer.Length;
            return;
        }

        Console.WriteLine();
        Console.WriteLine("  " + string.Join("  ", matches));
    }

    static void Repaint(string prompt, System.Text.StringBuilder buffer, int cursor)
    {
        var width = Console.BufferWidth;
        Console.Write($"\r{prompt}{buffer}");
        // clear whatever the previous, longer line left behind
        var used = prompt.Length + buffer.Length;
        if (used < width - 1) Console.Write(new string(' ', width - 1 - used));
        Console.Write($"\r{prompt}{buffer.ToString(0, cursor)}");
    }
}
