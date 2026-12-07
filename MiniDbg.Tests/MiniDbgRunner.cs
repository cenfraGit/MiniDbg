using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace MiniDbg.Tests;

/// drives the real MiniDbg executable with a scripted command list and returns
/// everything it printed. the fixture is deterministic, so assertions on the
/// transcript are stable.
public static class MiniDbgRunner
{
    public static readonly string RepoRoot = FindRepoRoot();
    public static readonly string FixtureSource =
        Path.Combine(RepoRoot, "DebugProjectTest", "Program.cs");

    static string FindRepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir, "MiniDbg.slnx"))) return dir;
            dir = Path.GetDirectoryName(dir.TrimEnd(Path.DirectorySeparatorChar));
        }
        throw new InvalidOperationException("could not locate repo root (MiniDbg.slnx)");
    }

    // globbed rather than hardcoded so a tfm or configuration change does not break the suite
    static string FindExe(string project, string name)
    {
        var binDir = Path.Combine(RepoRoot, project, "bin");
        if (!Directory.Exists(binDir))
            throw new InvalidOperationException($"{project} has not been built: {binDir} missing");

        var hits = Directory.GetFiles(binDir, name, SearchOption.AllDirectories)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .ToList();

        if (hits.Count == 0)
            throw new InvalidOperationException($"could not find {name} under {binDir}");
        return hits[0];
    }

    public static string DebuggerExe => FindExe("MiniDbg", "MiniDbg.exe");
    public static string TargetExe => FindExe("DebugProjectTest", "DebugProjectTest.exe");
    public static string ValuesExe => FindExe("DebugProjectValues", "DebugProjectValues.exe");
    public static readonly string ValuesSource =
        Path.Combine(RepoRoot, "DebugProjectValues", "Program.cs");

    /// resolves a "// bp:name" marker comment in the fixture to its 1-based line number,
    /// so tests never hardcode line numbers that shift when the fixture is edited.
    public static int Line(string marker, string? source = null)
    {
        source ??= FixtureSource;
        var lines = File.ReadAllLines(source);
        var pattern = new Regex(@"//\s*bp:" + Regex.Escape(marker) + @"\s*$");

        for (var i = 0; i < lines.Length; i++)
            if (pattern.IsMatch(lines[i]))
                return i + 1;

        throw new InvalidOperationException($"marker 'bp:{marker}' not found in {source}");
    }

    public static string Run(
        IEnumerable<string> commands,
        string? targetArgs = null,
        string? debuggerArgs = null,
        int timeoutMs = 90_000,
        string? targetExe = null)
    {
        var script = string.Join("\n", commands) + "\n";

        // debugger flags must precede the target, which is the first positional argument
        var args = "--cli " + (string.IsNullOrEmpty(debuggerArgs) ? "" : debuggerArgs + " ");

        // an attach run has no target path at all
        if (debuggerArgs?.Contains("--attach") != true)
        {
            args += $"\"{targetExe ?? TargetExe}\"";
            if (!string.IsNullOrEmpty(targetArgs)) args += $" {targetArgs}";
        }

        var psi = new ProcessStartInfo(DebuggerExe, args)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = RepoRoot,
        };
        psi.Environment["NO_COLOR"] = "1";

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException("failed to start MiniDbg");

        var output = new StringBuilder();
        var sync = new object();

        void Capture(string? line)
        {
            if (line == null) return;
            lock (sync) output.AppendLine(line);
        }

        process.OutputDataReceived += (_, e) => Capture(e.Data);
        process.ErrorDataReceived += (_, e) => Capture(e.Data);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        try
        {
            process.StandardInput.Write(script);
            process.StandardInput.Flush();
        }
        catch (IOException)
        {
            // debugger already exited; whatever it printed is still the result
        }

        if (!process.WaitForExit(timeoutMs))
        {
            KillTree(process);
            lock (sync) return output + $"\n*** TIMED OUT after {timeoutMs}ms ***\n";
        }

        // lets the async readers drain
        process.WaitForExit();

        lock (sync) return output.ToString();
    }

    static void KillTree(Process process)
    {
        try { process.Kill(entireProcessTree: true); } catch { }
        try { process.WaitForExit(5_000); } catch { }
    }

    /// a stray debugger or debuggee holds a lock on dbgshim.dll and breaks the next
    /// build, so tests that may leave one behind call this.
    public static void KillStrays()
    {
        foreach (var name in new[] { "MiniDbg", "DebugProjectTest" })
        {
            foreach (var p in Process.GetProcessesByName(name))
            {
                try { p.Kill(entireProcessTree: true); p.WaitForExit(5_000); } catch { }
                finally { p.Dispose(); }
            }
        }
    }

    public static int CountOccurrences(string haystack, string needle)
    {
        var count = 0;
        var index = 0;
        while ((index = haystack.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
        }
        return count;
    }
}
