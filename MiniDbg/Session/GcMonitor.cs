using System.Diagnostics;
using System.Diagnostics.Tracing;
using Microsoft.Diagnostics.NETCore.Client;
using Microsoft.Diagnostics.Tracing;
using MiniDbg.Interop;

namespace MiniDbg.Session;

/// HeapAfter is the total heap size when the collection finished, 0 if unknown
public sealed record GcCollection(int Count, int Generation, string Reason, string Kind, double Ms, DateTime At,
    double StartMs = 0, long HeapAfter = 0);

public sealed record GcSnapshot(
    string Status,
    int[] Collections,
    long[] HeapBytes,
    IReadOnlyList<GcCollection> Recent,
    long AllocatedBytes,
    double AllocBytesPerSecond,
    IReadOnlyList<(string Type, long Bytes)> TopTypes,
    long WorkingSet,
    long PrivateWorkingSet);

/// listens to the runtime's gc events over the diagnostics channel (the same one
/// dotnet-counters uses). that channel is separate from the debugger, so it works with
/// no breakpoints at all, and it keeps working after the target exits (the numbers just
/// stop changing).
///
/// heap sizes are only reported when a gc finishes, so they are "as of the last gc".
/// allocation figures come from the runtime's allocation ticks, one roughly every 100 kb,
/// so they are a sample, not an exact count.
public sealed class GcMonitor : IDisposable
{
    readonly object _lock = new();
    CancellationTokenSource? _cts;

    string _status = "not started";
    int[] _counts = new int[3];
    long[] _heap = new long[5];
    readonly List<GcCollection> _recent = [];
    readonly List<(double Ms, long Total)> _heapStats = [];
    readonly Dictionary<string, long> _types = [];
    readonly Dictionary<uint, long> _byThread = [];
    readonly Queue<(DateTime At, long Bytes)> _window = new();
    long _allocated;
    long _workingSet, _privateWorkingSet;
    uint _pid;

    // a collection is a start event then a stop event, matched up by gc number because
    // events from different buffers do not always arrive in order
    readonly Dictionary<int, (double Ms, int Gen, string Reason, string Kind)> _started = [];

    public void Start(uint pid)
    {
        Stop();
        lock (_lock)
        {
            _pid = pid;
            _status = "connecting";
            _counts = new int[3];
            _heap = new long[5];
            _recent.Clear();
            _heapStats.Clear();
            _types.Clear();
            _byThread.Clear();
            _window.Clear();
            _started.Clear();
            _allocated = 0;
        }

        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        new Thread(() => Run(pid, token)) { IsBackground = true, Name = "minidbg-gc" }.Start();
    }

    public void Stop()
    {
        try { _cts?.Cancel(); } catch { }
        _cts = null;
    }

    public void Dispose() => Stop();

    void SetStatus(string status) { lock (_lock) _status = status; }

    void Run(uint pid, CancellationToken token)
    {
        var connected = false;

        // the runtime's diagnostics server comes up a moment after the process does
        for (var attempt = 0; !token.IsCancellationRequested; attempt++)
        {
            try
            {
                var client = new DiagnosticsClient((int)pid);
                // keyword 0x1 is the gc category. allocation ticks are only sent at verbose.
                using var session = client.StartEventPipeSession(
                    [new EventPipeProvider("Microsoft-Windows-DotNETRuntime", EventLevel.Verbose, 0x1)],
                    requestRundown: false);
                using var _ = token.Register(() => { try { session.Stop(); } catch { } });

                connected = true;
                SetStatus("listening");

                using var source = new EventPipeEventSource(session.EventStream);
                Subscribe(source);
                source.Process();

                SetStatus("target exited");
                return;
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                // an error after we were connected means the process went away
                if (connected) { SetStatus("target exited"); return; }
                if (attempt >= 40) { SetStatus("unavailable: " + ex.Message); return; }
                Thread.Sleep(250);
            }
            catch { return; }
        }
    }

    void Subscribe(EventPipeEventSource source)
    {
        var clr = source.Clr;

        clr.GCStart += e =>
        {
            lock (_lock)
                _started[e.Count] = (e.TimeStampRelativeMSec, e.Depth, e.Reason.ToString(), e.Type.ToString());
        };

        clr.GCStop += e =>
        {
            lock (_lock)
            {
                if (!_started.Remove(e.Count, out var start)) return;
                _counts[Math.Clamp(start.Gen, 0, 2)]++;
                _recent.Add(new GcCollection(e.Count, start.Gen, start.Reason, start.Kind,
                    e.TimeStampRelativeMSec - start.Ms, DateTime.UtcNow, start.Ms));
                _recent.Sort((a, b) => b.Count.CompareTo(a.Count));
                if (_recent.Count > 50) _recent.RemoveAt(_recent.Count - 1);
            }
        };

        clr.GCHeapStats += e =>
        {
            lock (_lock)
            {
                _heap = [e.GenerationSize0, e.GenerationSize1, e.GenerationSize2, e.GenerationSize3, e.GenerationSize4];
                _heapStats.Add((e.TimeStampRelativeMSec, _heap.Sum()));
                if (_heapStats.Count > 200) _heapStats.RemoveAt(0);
            }
        };

        clr.GCAllocationTick += e =>
        {
            lock (_lock)
            {
                var bytes = e.AllocationAmount64;
                _allocated += bytes;
                _window.Enqueue((DateTime.UtcNow, bytes));
                _types[e.TypeName] = _types.GetValueOrDefault(e.TypeName) + bytes;
                var thread = (uint)e.ThreadID;
                _byThread[thread] = _byThread.GetValueOrDefault(thread) + bytes;
            }
        };
    }

    /// bytes the runtime saw this os thread allocate, sampled
    public long AllocatedBy(uint threadId)
    {
        lock (_lock) return _byThread.GetValueOrDefault(threadId);
    }

    public GcSnapshot Snapshot()
    {
        lock (_lock)
        {
            // the whole process, not just the gc heap. private working set is the one task
            // manager shows; the plain working set also counts shared pages.
            if (_status != "target exited" && _pid != 0)
            {
                try
                {
                    using var p = Process.GetProcessById((int)_pid);
                    _workingSet = p.WorkingSet64;
                    _privateWorkingSet = ProcessMemory.PrivateWorkingSet(p) ?? _workingSet;
                }
                catch { }
            }

            const int windowSeconds = 3;
            var now = DateTime.UtcNow;
            while (_window.Count > 0 && (now - _window.Peek().At).TotalSeconds > windowSeconds) _window.Dequeue();
            var rate = _window.Sum(w => w.Bytes) / (double)windowSeconds;

            var top = _types.OrderByDescending(t => t.Value).Take(8).Select(t => (t.Key, t.Value)).ToList();
            // the heap stats event of a collection comes right after it starts, so match on time
            var recent = _recent.Select(c =>
            {
                var after = _heapStats.FirstOrDefault(h => h.Ms >= c.StartMs);
                return after.Ms == 0 ? c : c with { HeapAfter = after.Total };
            }).ToList();
            return new GcSnapshot(_status, [.. _counts], [.. _heap], recent, _allocated, rate, top, _workingSet, _privateWorkingSet);
        }
    }
}
