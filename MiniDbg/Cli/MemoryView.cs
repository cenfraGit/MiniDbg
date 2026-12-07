using MiniDbg.Session;
using Terminal.Gui.Drawing;
using Terminal.Gui.ViewBase;
using Attribute = Terminal.Gui.Drawing.Attribute;

namespace MiniDbg.Cli;

/// the memory and gc panel, laid out in two columns so it stays short enough to sit under
/// the source view. it only draws the last snapshot it was handed; the tui feeds it twice
/// a second.
sealed class MemoryView : View
{
    const string Levels = "▁▂▃▄▅▆▇█";
    static readonly string[] GenNames = ["gen0", "gen1", "gen2", "loh ", "poh "];
    static readonly ColorName16[] GenColors =
        [ColorName16.BrightGreen, ColorName16.BrightYellow, ColorName16.BrightRed, ColorName16.BrightMagenta, ColorName16.BrightCyan];

    readonly List<long> _history = [];
    GcSnapshot? _snapshot;
    int _limit;   // text is cut at this column so the left column never runs into the right one

    /// a paused target does not change, so it adds nothing to the history
    public void Update(GcSnapshot snapshot, bool paused)
    {
        _snapshot = snapshot;
        if (!paused)
        {
            _history.Add(snapshot.PrivateWorkingSet);
            if (_history.Count > 300) _history.RemoveAt(0);
        }

        var title = "memory / gc - " + snapshot.Status;
        if (Title != title) Title = title;
        SetNeedsDraw();
    }

    void Put(int x, int y, string text, Attribute attr)
    {
        if (y < 0 || y >= Viewport.Height || x < 0 || x >= _limit || text.Length == 0) return;
        SetAttribute(attr);
        Move(x, y);
        AddStr(text.Length > _limit - x ? text[..(_limit - x)] : text);
    }

    protected override bool OnDrawingContent(DrawContext? context)
    {
        var normal = GetAttributeForRole(VisualRole.Normal);
        var bg = normal.Background;
        var dim = new Attribute(ColorName16.DarkGray, bg);
        var bright = new Attribute(ColorName16.White, bg);
        var gen = GenColors.Select(c => new Attribute(c, bg)).ToArray();

        for (var y = 0; y < Viewport.Height; y++)
        {
            SetAttribute(normal);
            Move(0, y);
            AddStr(new string(' ', Viewport.Width));
        }

        if (_snapshot is not { } s)
        {
            _limit = Viewport.Width;
            Put(0, 0, "waiting for the first reading...", dim);
            return true;
        }

        var width = Viewport.Width;
        var twoColumns = width >= 64;
        var left = twoColumns ? width / 2 : width;
        _limit = left - (twoColumns ? 1 : 0);

        // left column: the process as a whole, then the heap
        var span = TimeSpan.FromSeconds(Math.Min(_history.Count, left) * 0.5);
        Put(0, 0, $"memory {Renderer.Bytes(s.PrivateWorkingSet)}", bright);
        Put(16, 0, $"(scale 0 - {Renderer.Bytes(_history.Count == 0 ? 0 : _history.Max())}, last {span.TotalSeconds:0}s)", dim);
        DrawChart(left, gen[0]);

        const int top = ChartRows + 1;
        Put(0, top, $"allocating {Renderer.Bytes(s.AllocBytesPerSecond)}/s", bright);
        Put(24, top, $"working set {Renderer.Bytes(s.WorkingSet)}", dim);

        Put(0, top + 1, "collections ", bright);
        var x = 12;
        for (var i = 0; i < 3; i++)
        {
            var text = $"{GenNames[i]} {s.Collections[i]}  ";
            Put(x, top + 1, text, gen[i]);
            x += text.Length;
        }

        // sizes are only reported when a gc finishes, so before the first one there is nothing to show
        if (s.Collections.Sum() == 0)
        {
            Put(0, top + 2, "heap: no collection yet", dim);
        }
        else
        {
            Put(0, top + 2, $"heap after last gc  total {Renderer.Bytes(s.HeapBytes.Sum())}", bright);
            var barWidth = Math.Clamp(left - 16, 4, 30);
            var biggest = Math.Max(1, s.HeapBytes.Max());
            for (var i = 0; i < 5; i++)
            {
                var filled = (int)(s.HeapBytes[i] * barWidth / biggest);
                Put(0, top + 3 + i, GenNames[i], gen[i]);
                Put(5, top + 3 + i, new string('█', filled), gen[i]);
                Put(5 + filled, top + 3 + i, new string('░', barWidth - filled), dim);
                Put(6 + barWidth, top + 3 + i, Renderer.Bytes(s.HeapBytes[i]), normal);
            }
        }

        if (!twoColumns) return true;

        // right column: recent collections, then the biggest allocators
        var rx = left + 1;
        _limit = width;
        var rw = width - rx;
        var recentRows = (Viewport.Height - 2 + 1) / 2;
        var typeRows = Math.Max(0, Viewport.Height - 2 - recentRows);
        var now = DateTime.UtcNow;

        Put(rx, 0, "recent collections", bright);
        for (var i = 0; i < Math.Min(recentRows, s.Recent.Count); i++)
        {
            var c = s.Recent[i];
            var g = Math.Clamp(c.Generation, 0, 2);
            var age = now - c.At;
            // a collection in the last second and a half shows as a solid tag
            var fresh = age.TotalSeconds < 1.5;
            var tag = new Attribute(fresh ? ColorName16.Black : GenColors[g], fresh ? GenColors[g] : bg);
            var kind = c.Kind.StartsWith("Background") ? " bg" : "";
            var tail = $"{c.Ms,6:0.0}ms {(int)age.TotalSeconds,3}s";
            Put(rx, 1 + i, $"gen{c.Generation}", tag);
            Put(rx + 5, 1 + i, $"#{c.Count} {c.Reason}{kind}", normal);
            if (c.HeapAfter > 0)
            {
                // heap size once the collection finished, and how it moved since the one before
                var heap = Renderer.Bytes(c.HeapAfter);
                var before = i + 1 < s.Recent.Count ? s.Recent[i + 1].HeapAfter : 0;
                var change = before > 0 ? (c.HeapAfter >= before ? "+" : "-") + Renderer.Bytes(Math.Abs(c.HeapAfter - before)) : "";
                var growing = before > 0 && c.HeapAfter > before;
                Put(rx + rw - tail.Length - 24, 1 + i, $"{heap,9} ", normal);
                Put(rx + rw - tail.Length - 14, 1 + i, $"{change,12}", growing ? gen[1] : dim);
            }
            Put(rx + rw - tail.Length, 1 + i, tail, dim);
        }

        var typesTop = 1 + recentRows;
        Put(rx, typesTop, "allocated by type (sampled)", bright);
        var sampled = Math.Max(1, s.AllocatedBytes);
        for (var i = 0; i < Math.Min(typeRows, s.TopTypes.Count); i++)
        {
            var (type, bytes) = s.TopTypes[i];
            Put(rx, typesTop + 1 + i, $"{Renderer.Bytes(bytes),9} {bytes * 100 / sampled,3}%", gen[1]);
            Put(rx + 15, typesTop + 1 + i, type, normal);
        }

        return true;
    }

    const int ChartRows = 3;

    /// columns of block characters, 8 steps per row, scaled from zero to the biggest sample
    void DrawChart(int width, Attribute color)
    {
        if (_history.Count == 0) return;
        var samples = _history.Skip(Math.Max(0, _history.Count - width)).ToList();
        var max = Math.Max(1, samples.Max());
        for (var x = 0; x < samples.Count; x++)
        {
            var eighths = (int)Math.Ceiling(samples[x] * ChartRows * 8.0 / max);
            for (var r = 0; r < ChartRows; r++)
            {
                var fill = Math.Clamp(eighths - r * 8, 0, 8);
                if (fill > 0) Put(x, ChartRows - r, Levels[fill - 1].ToString(), color);
            }
        }
    }
}
