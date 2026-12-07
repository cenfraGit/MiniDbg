using System.Collections.ObjectModel;
using System.Text;
using MiniDbg.Session;
using MiniDbg.Symbols;
using Terminal.Gui.App;
using Terminal.Gui.Drawing;
using Terminal.Gui.Input;
using Terminal.Gui.ViewBase;
using Terminal.Gui.Views;
using Attribute = Terminal.Gui.Drawing.Attribute;

namespace MiniDbg.Cli;

/// full-screen front end. it drives the same Commands as the repl; the only extra
/// piece is a background thread that waits for stops, since the ui thread must not block.
sealed class Tui
{
    const int MaxLogLines = 5000;

    readonly DebugSession _session;
    readonly Commands _commands;
    readonly IApplication _app;

    readonly SourceView _source = new();
    readonly MemoryView _memory = new();
    int _ticks;
    readonly ObservableCollection<string> _log = [];
    readonly ObservableCollection<string> _locals = [];
    readonly ObservableCollection<string> _stack = [];
    readonly ObservableCollection<string> _threads = [];
    readonly ListView _logView = new();
    readonly ListView _localsView = new();
    readonly ListView _stackView = new();
    readonly ListView _threadsView = new();
    readonly TextField _input = new();

    readonly List<string> _history = [];
    int _historyIndex;

    readonly List<string> _targetFiles = [];
    string? _stopFile;
    int _stopLine;

    IReadOnlyList<LocalVariable> _currentLocals = [];
    IReadOnlyList<Session.StackFrame> _currentFrames = [];
    IReadOnlyList<ThreadInfo> _currentThreads = [];
    volatile bool _closing;

    Tui(DebugSession session, Commands commands, IApplication app)
    {
        _session = session;
        _commands = commands;
        _app = app;
    }

    public static int Run(DebugSession session, Renderer renderer, Commands commands, Options options)
    {
        Theme.Disable();

        using var app = Application.Create();
        app.Init();

        var tui = new Tui(session, commands, app);
        using var window = tui.Build();

        Renderer.Out = new PaneWriter(tui.AddLogLine);
        tui.OpenEntrySource();
        app.AddTimeout(TimeSpan.FromMilliseconds(500), () => { tui.Tick(); return true; });

        var waiter = new Thread(tui.WaitForStops) { IsBackground = true, Name = "minidbg-tui-stops" };
        waiter.Start();

        foreach (var startup in options.StartupCommands) tui.Execute(startup);

        app.Run(window);

        tui._closing = true;
        Renderer.Out = Console.Out;
        session.Terminate();
        return 0;
    }

    Window Build()
    {
        var window = new Window { Title = "minidbg", BorderStyle = LineStyle.None };

        _source.Breakpoints = BreakpointLinesFor;
        _source.Title = "source";
        _source.BorderStyle = LineStyle.Rounded;
        _source.Width = Dim.Percent(65);
        _source.Height = Dim.Fill(12);

        _memory.Title = "memory / gc";
        _memory.BorderStyle = LineStyle.Rounded;
        _memory.Width = Dim.Percent(65);
        _memory.Y = Pos.Bottom(_source);
        _memory.Height = 11;
        _memory.Visible = false;

        Pane(_localsView, _locals, "locals");
        _localsView.X = Pos.Right(_source);
        _localsView.Width = Dim.Fill();
        _localsView.Height = Dim.Percent(30);

        Pane(_stackView, _stack, "call stack");
        _stackView.X = Pos.Right(_source);
        _stackView.Y = Pos.Bottom(_localsView);
        _stackView.Width = Dim.Fill();
        _stackView.Height = Dim.Percent(20);

        Pane(_threadsView, _threads, "threads");
        _threadsView.X = Pos.Right(_source);
        _threadsView.Y = Pos.Bottom(_stackView);
        _threadsView.Width = Dim.Fill();
        _threadsView.Height = Dim.Fill(12);

        Pane(_logView, _log, "output");
        _logView.Y = Pos.AnchorEnd(12);
        _logView.Width = Dim.Fill();
        _logView.Height = 10;

        _input.Title = "";
        _input.X = 2;
        _input.Y = Pos.AnchorEnd(2);
        _input.Width = Dim.Fill();
        var prompt = new Label { Text = "> ", Y = Pos.AnchorEnd(2) };

        // enter on a row acts on it: inspect a local, jump to a frame, switch thread
        _localsView.Accepting += (_, e) =>
        {
            if (_localsView.SelectedItem is { } i && i < _currentLocals.Count)
                Execute("print " + _currentLocals[i].Name);
            e.Handled = true;
        };
        _stackView.Accepting += (_, e) =>
        {
            if (_stackView.SelectedItem is { } i && _session.IsStopped && _session.SelectFrame(i)) Refresh();
            e.Handled = true;
        };
        _threadsView.Accepting += (_, e) =>
        {
            if (_threadsView.SelectedItem is { } i && i < _currentThreads.Count &&
                _session.SelectThread(_currentThreads[i].Id)) Refresh();
            e.Handled = true;
        };

        _input.Accepting += (_, e) =>
        {
            var line = _input.Text;
            _input.Text = "";
            if (line.Trim().Length > 0)
            {
                _history.Add(line);
                _historyIndex = _history.Count;
                AddLogLine("> " + line);
                Execute(line);
            }
            e.Handled = true;
        };
        _input.KeyDown += (_, key) =>
        {
            if (_history.Count == 0) return;
            if (key == Key.CursorUp) _historyIndex = Math.Max(0, _historyIndex - 1);
            else if (key == Key.CursorDown) _historyIndex = Math.Min(_history.Count, _historyIndex + 1);
            else return;
            _input.Text = _historyIndex < _history.Count ? _history[_historyIndex] : "";
            _input.MoveEnd();
            key.Handled = true;
        };

        var status = new StatusBar(
        [
            Shortcut(Key.F5, "run", RunOrContinue),
            Shortcut(Key.F6, "pause", () => Execute("interrupt")),
            Shortcut(Key.F9, "bp", ToggleBreakpoint),
            Shortcut(Key.F10, "next", () => Execute("next")),
            Shortcut(Key.F11, "step", () => Execute("step")),
            Shortcut(Key.F11.WithShift, "finish", () => Execute("finish")),
            Shortcut(Key.O.WithCtrl, "open", PickFile),
            Shortcut(Key.F2, "memory", ToggleMemory),
            Shortcut(Key.Q.WithCtrl, "quit", () => _app.RequestStop()),
        ]);

        window.Add(_source, _memory, _localsView, _stackView, _threadsView, _logView, prompt, _input, status);
        _input.SetFocus();
        return window;
    }

    static void Pane(ListView view, ObservableCollection<string> items, string title)
    {
        view.SetSource(items);
        view.Title = title;
        view.BorderStyle = LineStyle.Rounded;
    }

    static Shortcut Shortcut(Key key, string text, Action action) =>
        new(key, text, action) { BindKeyToApplication = true };

    void RunOrContinue()
    {
        if (_session.IsStopped) Execute("continue");
        else if (!_session.IsRunning || _session.HasExited) Execute("run");
    }

    void Execute(string line)
    {
        // "open" only makes sense with a source pane, so it lives here
        var trimmed = line.Trim();
        if (trimmed.Equals("open", StringComparison.OrdinalIgnoreCase)) { PickFile(); return; }
        if (trimmed.Equals("memory", StringComparison.OrdinalIgnoreCase)) { ToggleMemory(); return; }
        if (trimmed.StartsWith("open ", StringComparison.OrdinalIgnoreCase))
        {
            OpenByName(trimmed[5..].Trim().Trim('"'));
            return;
        }

        switch (_commands.Execute(line))
        {
            case Outcome.Quit:
                _app.RequestStop();
                break;
            case Outcome.Resumed:
                Refresh();
                break;
            default:
                // a plain command can still change what is selected (frame, thread, set)
                if (_session.IsStopped) Refresh();
                _source.SetNeedsDraw();
                break;
        }
    }

    void WaitForStops()
    {
        while (!_closing)
        {
            if (_session.TryWaitForStop(100, out var kind))
                _app.Invoke(() => OnStopped(kind));
        }
    }

    void OnStopped(StopKind kind)
    {
        var where = _session.GetLocation() is { Line: > 0 } loc ? $" at {Path.GetFileName(loc.File)}:{loc.Line}" : "";
        switch (kind)
        {
            case StopKind.Breakpoint: Renderer.Info("breakpoint hit" + where); break;
            case StopKind.Interrupt: Renderer.Info("interrupted" + where); break;
            case StopKind.Step: break;
            case StopKind.Exited: Renderer.Info("target exited"); break;
            case StopKind.Exception:
                var ex = _session.LastException;
                var what = ex is { Unhandled: true } ? "unhandled exception" : "exception thrown";
                Renderer.Fail(ex == null ? what + where : $"{what}{where}: {ex.TypeName}: {ex.Message}");
                break;
            default: Renderer.Info("stopped" + where); break;
        }
        Refresh();
    }

    static string ThreadLine(ThreadInfo t) =>
        $"{(t.IsCurrent ? '*' : ' ')}{t.Id} {(t.IsManaged ? "managed" : "native")} {t.Name ?? t.Entry ?? "(unnamed)"}";

    /// pulls everything the panes show from the session. cheap enough to do on every stop.
    void Refresh()
    {
        if (!_session.IsStopped)
        {
            _stopFile = null;
            _source.Current = 0;
            _source.Title = _session.HasExited ? "source - exited" : _session.IsRunning ? "source - running" : "source";
            Replace(_locals, []);
            Replace(_stack, []);
            Replace(_threads, []);
            _currentLocals = [];
            _currentFrames = [];
            _currentThreads = [];
            _source.SetNeedsDraw();
            return;
        }

        var selected = _session.SelectedFrame;
        _currentFrames = _session.GetStackFrames();
        Replace(_stack, _currentFrames.Select(f =>
            $"{(f.Index == selected ? '*' : ' ')} {f.Method}  " +
            (f.Line > 0 ? $"{Path.GetFileName(f.File)}:{f.Line}" : $"il {f.IlOffset}")));
        _stackView.SelectedItem = selected < _currentFrames.Count ? selected : null;

        var frame = _currentFrames.FirstOrDefault(f => f.Index == selected);
        if (frame is { Line: > 0 })
        {
            _stopFile = frame.File;
            _stopLine = frame.Line;
            _source.Show(frame.File, frame.Line);
            _source.Title = $"{Path.GetFileName(frame.File)} - stopped";
        }
        else
        {
            _stopFile = null;
            _source.Current = 0;
            _source.Title = "source - stopped outside source";
        }

        _currentLocals = _session.GetLocals();
        Replace(_locals, _currentLocals.Select(l => $"{l.Name} = {l.Value}"));

        _currentThreads = _session.GetThreads();
        Replace(_threads, _currentThreads.Select(ThreadLine));

        _source.SetNeedsDraw();
    }

    static void Replace(ObservableCollection<string> target, IEnumerable<string> items)
    {
        target.Clear();
        foreach (var item in items) target.Add(item);
    }

    void AddLogLine(string line) => _app.Invoke(() =>
    {
        _log.Add(line);
        while (_log.Count > MaxLogLines) _log.RemoveAt(0);
        _logView.MoveEnd();
    });

    /// shows or hides the memory panel under the source view
    void ToggleMemory()
    {
        var show = !_memory.Visible;
        _memory.Visible = show;
        // 12 rows are taken by the output pane and command line, 11 more by the memory panel
        _source.Height = show ? Dim.Fill(23) : Dim.Fill(12);
        if (show) _memory.Update(_session.Gc.Snapshot(), _session.IsStopped);
        _input.SetFocus();
    }

    /// twice a second: redraw the memory panel and, while the target runs, keep the
    /// thread list moving. the runtime only lists its own threads when the target is
    /// stopped, but the os view of them is always there.
    void Tick()
    {
        try
        {
            if (_memory.Visible) _memory.Update(_session.Gc.Snapshot(), _session.IsStopped);

            if (++_ticks % 2 == 0 && _session.IsRunning && !_session.IsStopped)
            {
                var selected = _threadsView.SelectedItem;
                _currentThreads = _session.GetThreads();
                Replace(_threads, _currentThreads.Select(ThreadLine));
                _threadsView.SelectedItem = selected < _threads.Count ? selected : null;
            }
        }
        catch { }
    }

    void ToggleBreakpoint()
    {
        if (_source.File == null || _source.CursorLine < 1) { Renderer.Error("no source open. try: open <file>"); return; }

        var line = _source.CursorLine;
        var existing = _session.GetBreakpoints()
            .FirstOrDefault(b => SameFile(_source.File, b.File) && (b.BoundLine == line || b.RequestedLine == line));

        if (existing != null)
        {
            _session.DeleteBreakpoint(existing.Id);
            Renderer.Info($"deleted breakpoint {existing.Id}");
        }
        else
        {
            var bp = _session.AddBreakpoint(_source.File, line);
            if (!bp.Bound) Renderer.Info($"breakpoint {bp.Id} pending at {Path.GetFileName(_source.File)}:{line}");
        }
        _source.SetNeedsDraw();
    }

    Dictionary<int, bool> BreakpointLinesFor(string file)
    {
        var lines = new Dictionary<int, bool>();
        foreach (var b in _session.GetBreakpoints())
        {
            if (!SameFile(file, b.File)) continue;
            lines[b.Bound ? b.BoundLine : b.RequestedLine] = b.Enabled;
        }
        return lines;
    }

    /// a breakpoint's file is whatever the user typed, often just "Program.cs"
    internal static bool SameFile(string fullPath, string spec)
    {
        var a = fullPath.Replace('\\', '/');
        var b = spec.Replace('\\', '/');
        return a.Equals(b, StringComparison.OrdinalIgnoreCase) ||
               a.EndsWith("/" + b.TrimStart('/'), StringComparison.OrdinalIgnoreCase);
    }

    /// before the first stop there is nothing to show, so open the file with Main in it
    void OpenEntrySource()
    {
        if (_commands.Target is not { } target) return;
        var module = Path.ChangeExtension(Path.GetFullPath(target), ".dll");
        using var symbols = SymbolReader.TryLoad(module);
        if (symbols?.EntryPointDocument() is { } file) _source.Show(file, 0);

        // other projects built next to the exe have their own pdb, so a program split
        // across several assemblies still lists all of its files before the first run
        foreach (var pdb in Directory.EnumerateFiles(Path.GetDirectoryName(module)!, "*.pdb"))
        {
            using var other = SymbolReader.TryLoad(Path.ChangeExtension(pdb, ".dll"));
            if (other != null) _targetFiles.AddRange(other.Documents());
        }
        Renderer.Info($"target: {target}");
    }

    /// files the pdbs know about that are actually on disk. generated files under obj
    /// are noise, so they are left out.
    List<string> SourceFiles() =>
        _targetFiles.Concat(_session.GetSourceFiles())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(f => !f.Replace('\\', '/').Contains("/obj/") && File.Exists(f))
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// the file the program is stopped in keeps its current-line marker when reopened
    void OpenFile(string path) =>
        _source.Show(path, _stopFile != null && SameFile(path, _stopFile) ? _stopLine : 0);

    void OpenByName(string query)
    {
        var files = SourceFiles();
        var names = ShortNames(files);
        var hits = Filter(names, query);

        // "Program.cs" also matches "MyProgram.cs"; an exact file name wins
        var exact = hits.Where(i => Path.GetFileName(files[i]).Equals(query, StringComparison.OrdinalIgnoreCase)).ToList();
        if (hits.Count > 1 && exact.Count == 1) hits = exact;

        if (hits.Count == 1) OpenFile(files[hits[0]]);
        else if (hits.Count > 1)
        {
            Renderer.Error($"'{query}' matches {hits.Count} files:");
            foreach (var i in hits) Renderer.Plain("  " + names[i]);
        }
        else if (File.Exists(query)) OpenFile(Path.GetFullPath(query));
        else Renderer.Error($"no source file matches '{query}'. ctrl+o lists them.");
    }

    void PickFile()
    {
        var files = SourceFiles();
        if (files.Count == 0) { Renderer.Error("no source files known (needs a .pdb next to the exe)"); return; }

        var names = ShortNames(files);
        var visible = Filter(names, "");
        var shown = new ObservableCollection<string>(visible.Select(i => names[i]));
        string? chosen = null;

        using var dialog = new Dialog
        {
            Title = "open file - type to filter, enter to open, esc to cancel",
            Width = Dim.Percent(70),
            Height = Dim.Percent(60),
        };
        var filter = new TextField { X = 0, Y = 0, Width = Dim.Fill() };
        var list = new ListView { X = 0, Y = 2, Width = Dim.Fill(), Height = Dim.Fill() };
        list.SetSource(shown);
        list.SelectedItem = 0;

        void Choose()
        {
            if (list.SelectedItem is { } i && i < visible.Count) chosen = files[visible[i]];
            _app.RequestStop(dialog);
        }

        filter.ValueChanged += (_, _) =>
        {
            visible = Filter(names, filter.Text);
            shown.Clear();
            foreach (var i in visible) shown.Add(names[i]);
            list.SelectedItem = visible.Count > 0 ? 0 : null;
        };
        filter.Accepting += (_, e) => { Choose(); e.Handled = true; };
        list.Accepting += (_, e) => { Choose(); e.Handled = true; };

        // the filter keeps focus, so the arrows have to steer the list from here
        filter.KeyDown += (_, key) =>
        {
            if (key == Key.CursorDown) list.SelectedItem = Math.Clamp((list.SelectedItem ?? -1) + 1, 0, Math.Max(0, visible.Count - 1));
            else if (key == Key.CursorUp) list.SelectedItem = Math.Clamp((list.SelectedItem ?? 1) - 1, 0, Math.Max(0, visible.Count - 1));
            else if (key == Key.Esc) _app.RequestStop(dialog);
            else return;
            key.Handled = true;
        };

        dialog.Add(filter, list);
        filter.SetFocus();
        _app.Run(dialog);

        if (chosen != null) OpenFile(chosen);
        _input.SetFocus();
    }

    /// paths shown relative to the folder they all share, so one project reads
    /// "Program.cs" and two folders read "Models\Person.cs"
    internal static List<string> ShortNames(IReadOnlyList<string> files)
    {
        if (files.Count == 0) return [];

        var dirs = files.Select(f => Path.GetDirectoryName(f) ?? "").ToList();
        var root = dirs[0];
        while (root.Length > 0 && !dirs.All(d =>
                   d.Equals(root, StringComparison.OrdinalIgnoreCase) ||
                   d.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
            root = Path.GetDirectoryName(root) ?? "";

        return files.Select(f => root.Length == 0 ? f : Path.GetRelativePath(root, f)).ToList();
    }

    /// indexes of the names containing every word of the query, in any order
    internal static List<int> Filter(IReadOnlyList<string> names, string query)
    {
        var words = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return Enumerable.Range(0, names.Count)
            .Where(i => words.All(w => names[i].Contains(w, StringComparison.OrdinalIgnoreCase)))
            .ToList();
    }
}

/// a read-only source listing with a breakpoint gutter, the current-line marker and a
/// cursor that F9 acts on
sealed class SourceView : View
{
    string[] _lines = [];
    ColorName16?[][] _colors = [];
    int _top;
    int _lastHeight;

    public string? File { get; private set; }
    public int Current { get; set; }
    public int CursorLine { get; private set; }
    public Func<string, Dictionary<int, bool>> Breakpoints { get; set; } = _ => [];

    public SourceView() => CanFocus = true;

    public bool Show(string file, int current)
    {
        if (!string.Equals(file, File, StringComparison.OrdinalIgnoreCase))
        {
            try { _lines = System.IO.File.ReadAllLines(file); }
            catch { return false; }
            File = file;
            _colors = Highlighter.Colorize(file, _lines);
            _top = 0;
            CursorLine = 1;
        }

        Current = current;
        CursorLine = current > 0 ? current : Math.Max(CursorLine, 1);
        Title = Path.GetFileName(file);
        ScrollTo(CursorLine);
        SetNeedsDraw();
        return true;
    }

    static ColorName16?[] ExpandTabs(string line, ColorName16?[] colors)
    {
        var result = new List<ColorName16?>();
        for (var i = 0; i < line.Length; i++)
        {
            var c = i < colors.Length ? colors[i] : null;
            for (var k = 0; k < (line[i] == '\t' ? 4 : 1); k++) result.Add(c);
        }
        return [.. result];
    }

    void ScrollTo(int line)
    {
        var height = Math.Max(1, Viewport.Height);
        // keep a few lines of context above the target instead of pinning it to the edge
        if (line - 1 < _top || line - 1 >= _top + height) _top = Math.Max(0, line - 1 - height / 3);
    }

    void MoveCursor(int delta)
    {
        if (_lines.Length == 0) return;
        CursorLine = Math.Clamp(CursorLine + delta, 1, _lines.Length);
        ScrollTo(CursorLine);
        SetNeedsDraw();
    }

    protected override bool OnKeyDown(Key key)
    {
        var page = Math.Max(1, Viewport.Height - 1);
        if (key == Key.CursorUp) MoveCursor(-1);
        else if (key == Key.CursorDown) MoveCursor(1);
        else if (key == Key.PageUp) MoveCursor(-page);
        else if (key == Key.PageDown) MoveCursor(page);
        else if (key == Key.Home) MoveCursor(-_lines.Length);
        else if (key == Key.End) MoveCursor(_lines.Length);
        else return false;
        return true;
    }

    protected override bool OnMouseEvent(Mouse mouse)
    {
        if (mouse.Flags.HasFlag(MouseFlags.WheeledDown)) { _top = Math.Clamp(_top + 3, 0, Math.Max(0, _lines.Length - 1)); SetNeedsDraw(); return true; }
        if (mouse.Flags.HasFlag(MouseFlags.WheeledUp)) { _top = Math.Max(0, _top - 3); SetNeedsDraw(); return true; }
        if (mouse.Flags.HasFlag(MouseFlags.LeftButtonClicked) && mouse.Position is { } p)
        {
            SetFocus();
            MoveCursor(_top + p.Y + 1 - CursorLine);
            return true;
        }
        return false;
    }

    protected override bool OnDrawingContent(DrawContext? context)
    {
        if (Viewport.Height != _lastHeight)
        {
            _lastHeight = Viewport.Height;
            ScrollTo(Current > 0 ? Current : CursorLine);
        }

        var normal = GetAttributeForRole(VisualRole.Normal);
        var currentAttr = new Attribute(ColorName16.Black, ColorName16.Yellow);
        var cursorAttr = GetAttributeForRole(VisualRole.Focus);
        var gutterAttr = new Attribute(ColorName16.DarkGray, normal.Background);
        var bpAttr = new Attribute(ColorName16.BrightRed, normal.Background);

        var width = Viewport.Width;
        var breakpoints = File == null ? [] : Breakpoints(File);

        for (var row = 0; row < Viewport.Height; row++)
        {
            var n = _top + row + 1;
            Move(0, row);

            if (n > _lines.Length)
            {
                SetAttribute(normal);
                AddStr(new string(' ', width));
                continue;
            }

            // gutter: breakpoint dot, current-line arrow, line number
            SetAttribute(bpAttr);
            AddStr(breakpoints.TryGetValue(n, out var enabled) ? (enabled ? "●" : "○") : " ");
            SetAttribute(n == Current ? currentAttr : gutterAttr);
            AddStr(n == Current ? ">" : " ");
            SetAttribute(gutterAttr);
            AddStr($"{n,5} ");

            const int gutter = 8;
            var text = _lines[n - 1].Replace("\t", "    ");
            text = text.Length > width - gutter ? text[..Math.Max(0, width - gutter)] : text.PadRight(width - gutter);

            if (n == Current || (n == CursorLine && HasFocus))
            {
                SetAttribute(n == Current ? currentAttr : cursorAttr);
                AddStr(text);
                continue;
            }

            // draw in runs of one color; tabs were widened to 4 spaces so colors are re-expanded the same way
            var colors = ExpandTabs(_lines[n - 1], _colors[n - 1]);
            for (var i = 0; i < text.Length;)
            {
                var color = i < colors.Length ? colors[i] : null;
                var j = i;
                while (j < text.Length && (j < colors.Length ? colors[j] : null) == color) j++;
                SetAttribute(color is { } c ? new Attribute(c, normal.Background) : normal);
                AddStr(text[i..j]);
                i = j;
            }
        }
        return true;
    }
}

/// a TextWriter that turns whole lines into calls to a sink. the renderer writes from
/// several threads (debuggee output arrives on a pipe reader), hence the lock.
sealed class PaneWriter(Action<string> sink) : TextWriter
{
    readonly StringBuilder _line = new();

    public override Encoding Encoding => Encoding.UTF8;

    public override void Write(char value)
    {
        lock (_line)
        {
            if (value == '\r') return;
            if (value != '\n') { _line.Append(value); return; }
            sink(_line.ToString());
            _line.Clear();
        }
    }

    public override void Write(string? value)
    {
        if (value == null) return;
        foreach (var c in value) Write(c);
    }
}
