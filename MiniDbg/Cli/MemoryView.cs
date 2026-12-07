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
        if (y < 0 || y >= Viewport.Height || x < 0 || x >= Viewport.Width || text.Length == 0) return;
        SetAttribute(attr);
        Move(x, y);
        AddStr(text.Length > Viewport.Width - x ? text[..(Viewport.Width - x)] : text);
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
            Put(0, 0, "waiting for the first reading...", dim);
            return true;
        }

        var width = Viewport.Width;
        var twoColumns = width >= 64;
        var left = twoColumns ? width / 2 : width;

        // left column: the process as a whole, then the heap
        var memory = $"memory {Renderer.Bytes(s.PrivateWorkingSet)}";
        Put(0, 0, memory, bright);
        var spark = Sparkline(left - memory.Length - 1);
        if (spark.Length > 0) Put(memory.Length + 1, 0, spark, gen[0]);
        else Put(memory.Length + 1, 0, "steady", dim);

        Put(0, 1, $"allocating {Renderer.Bytes(s.AllocBytesPerSecond)}/s", bright);
        Put(24, 1, $"working set {Renderer.Bytes(s.WorkingSet)}", dim);

        Put(0, 2, "collections ", bright);
        var x = 12;
        for (var i = 0; i < 3; i++)
        {
            var text = $"{GenNames[i]} {s.Collections[i]}  ";
            Put(x, 2, text, gen[i]);
            x += text.Length;
        }

        // sizes are only reported when a gc finishes, so before the first one there is nothing to show
        if (s.Collections.Sum() == 0)
        {
            Put(0, 3, "heap: no collection yet", dim);
        }
        else
        {
            Put(0, 3, $"heap after last gc  total {Renderer.Bytes(s.HeapBytes.Sum())}", bright);
            var barWidth = Math.Clamp(left - 16, 4, 30);
            var biggest = Math.Max(1, s.HeapBytes.Max());
            for (var i = 0; i < 5; i++)
            {
                var filled = (int)(s.HeapBytes[i] * barWidth / biggest);
                Put(0, 4 + i, GenNames[i], gen[i]);
                Put(5, 4 + i, new string('█', filled), gen[i]);
                Put(5 + filled, 4 + i, new string('░', barWidth - filled), dim);
                Put(6 + barWidth, 4 + i, Renderer.Bytes(s.HeapBytes[i]), normal);
            }
        }

        if (!twoColumns) return true;

        // right column: recent collections, then the biggest allocators
        var rx = left + 1;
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

    string Sparkline(int width)
    {
        if (width < 4 || _history.Count == 0) return "";
        var samples = _history.Skip(Math.Max(0, _history.Count - width)).ToList();
        var lo = samples.Min();
        var hi = samples.Max();
        if (hi == lo) return "";
        return string.Concat(samples.Select(v => Levels[(int)((v - lo) * (Levels.Length - 1) / (hi - lo))]));
    }
}
