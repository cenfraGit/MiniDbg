using System.Diagnostics;
using System.Text.Json;
using Xunit;

namespace MiniDbg.Tests;

/// drives --json the way an agent would: write request lines, read reply lines
[Collection("debugger")]
public class JsonModeTests
{
    /// every line the debugger printed, parsed. the first is the ready line.
    static List<JsonElement> Talk(IEnumerable<string> requests, string? exe = null, string? targetArgs = null,
        bool closeInput = false, int timeoutMs = 90_000)
    {
        var args = $"--json \"{exe ?? MiniDbgRunner.TargetExe}\"" + (targetArgs == null ? "" : " " + targetArgs);
        var psi = new ProcessStartInfo(MiniDbgRunner.DebuggerExe, args)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = MiniDbgRunner.RepoRoot,
        };

        using var process = Process.Start(psi)!;
        var errors = process.StandardError.ReadToEndAsync();

        foreach (var request in requests) process.StandardInput.WriteLine(request);
        process.StandardInput.Flush();
        if (closeInput) process.StandardInput.Close();

        var lines = new List<JsonElement>();
        var reading = Task.Run(() =>
        {
            while (process.StandardOutput.ReadLine() is { } line)
            {
                // every line must be a complete json object, or a caller could not parse the stream
                using var doc = JsonDocument.Parse(line);
                lines.Add(doc.RootElement.Clone());
            }
        });

        if (!process.WaitForExit(timeoutMs))
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            Assert.Fail("debugger did not finish in time");
        }
        reading.Wait(5_000);
        MiniDbgRunner.KillStrays();
        return lines;
    }

    static string ValuesStop(string marker) =>
        $"break Program.cs {MiniDbgRunner.Line(marker, MiniDbgRunner.ValuesSource)}";

    [Fact]
    public void TheFirstLineSaysTheProtocolIsReady()
    {
        var lines = Talk(["exit"]);

        Assert.True(lines[0].GetProperty("ready").GetBoolean());
        Assert.Equal(1, lines[0].GetProperty("protocol").GetInt32());
        Assert.Contains("locals", lines[0].GetProperty("commands").EnumerateArray().Select(c => c.GetString()));
    }

    [Fact]
    public void EachRequestGetsExactlyOneReplyAndKeepsItsId()
    {
        var lines = Talk([
            "{\"id\":1,\"cmd\":\"info\"}",
            "{\"id\":\"abc\",\"cmd\":\"info\"}",
            "info",
            "exit"]);

        // ready + three replies + the reply to exit
        Assert.Equal(5, lines.Count);
        Assert.Equal(1, lines[1].GetProperty("id").GetInt32());
        Assert.Equal("abc", lines[2].GetProperty("id").GetString());
        Assert.False(lines[3].TryGetProperty("id", out _));
    }

    [Fact]
    public void StopsReportWhyWhereAndInWhichMethod()
    {
        var line = MiniDbgRunner.Line("primitives", MiniDbgRunner.ValuesSource);
        var lines = Talk([ValuesStop("primitives"), "run", "exit"], MiniDbgRunner.ValuesExe);

        var run = lines.Skip(1).Single(l => l.GetProperty("cmd").GetString() == "run");
        Assert.True(run.GetProperty("ok").GetBoolean());

        var state = run.GetProperty("state");
        Assert.Equal("stopped", state.GetProperty("status").GetString());
        Assert.Equal("breakpoint", state.GetProperty("stop").GetProperty("reason").GetString());
        Assert.Equal(line, state.GetProperty("stop").GetProperty("line").GetInt32());
        Assert.Equal("Program.Primitives", state.GetProperty("stop").GetProperty("method").GetString());
        Assert.EndsWith("Program.cs", state.GetProperty("stop").GetProperty("file").GetString());
    }

    [Fact]
    public void LocalsComeBackAsData()
    {
        var lines = Talk([ValuesStop("primitives"), "run", "locals", "exit"], MiniDbgRunner.ValuesExe);

        var locals = lines.Skip(1).Single(l => l.GetProperty("cmd").GetString() == "locals").GetProperty("data");
        var byName = locals.EnumerateArray().ToDictionary(l => l.GetProperty("name").GetString()!, l => l.GetProperty("value").GetString());

        Assert.Equal("-42", byName["i"]);
        Assert.Equal("\"hi\"", byName["text"]);
        Assert.Equal("Green", byName["col"]);
    }

    [Fact]
    public void PrintAnswersWithAValueAndFailuresAreMarkedNotOk()
    {
        var lines = Talk([ValuesStop("primitives"), "run", "print i * 2 + 1", "print nope + 1", "exit"], MiniDbgRunner.ValuesExe);

        var good = lines.Skip(1).Single(l => l.GetProperty("cmd").GetString() == "print" && l.GetProperty("ok").GetBoolean());
        Assert.Equal("-83", good.GetProperty("data").GetProperty("value").GetString());

        var bad = lines.Skip(1).Single(l => l.GetProperty("cmd").GetString() == "print" && !l.GetProperty("ok").GetBoolean());
        Assert.Contains("nope", bad.GetProperty("error").GetString());
        // a failure is a normal reply: the session carries on and still knows where it is
        Assert.Equal("stopped", bad.GetProperty("state").GetProperty("status").GetString());
    }

    [Fact]
    public void StackThreadsAndBreakpointsAreStructured()
    {
        var lines = Talk([ValuesStop("primitives"), "run", "bt", "threads", "info", "exit"], MiniDbgRunner.ValuesExe);

        var stack = lines.Skip(1).Single(l => l.GetProperty("cmd").GetString() == "bt").GetProperty("data");
        Assert.Equal("Program.Primitives", stack[0].GetProperty("method").GetString());
        Assert.Equal("Program.Main", stack[1].GetProperty("method").GetString());

        var threads = lines.Skip(1).Single(l => l.GetProperty("cmd").GetString() == "threads").GetProperty("data");
        Assert.Contains(threads.EnumerateArray(), t => t.GetProperty("isCurrent").GetBoolean() && t.GetProperty("isManaged").GetBoolean());

        var breakpoints = lines.Skip(1).Single(l => l.GetProperty("cmd").GetString() == "info").GetProperty("data");
        Assert.Equal(1, breakpoints[0].GetProperty("hitCount").GetInt32());
        Assert.True(breakpoints[0].GetProperty("bound").GetBoolean());
    }

    [Fact]
    public void ProgramOutputIsKeptSeparateFromDebuggerText()
    {
        var lines = Talk(["run", "exit"]);

        var run = lines.Skip(1).Single(l => l.GetProperty("cmd").GetString() == "run");
        Assert.Equal("exited", run.GetProperty("state").GetProperty("status").GetString());

        var output = run.GetProperty("programOutput").EnumerateArray().Select(o => o.GetProperty("text").GetString()).ToList();
        Assert.Contains("total = 6", output);
        Assert.All(run.GetProperty("programOutput").EnumerateArray(), o => Assert.Equal("stdout", o.GetProperty("stream").GetString()));
    }

    [Fact]
    public void ALongRunReportsTimedOutAndThenInterruptStopsIt()
    {
        var lines = Talk([
            "{\"cmd\":\"run\",\"timeoutMs\":1500}",
            "{\"cmd\":\"wait\",\"timeoutMs\":300}",
            "interrupt",
            "locals",
            "exit"], targetArgs: "hang");

        var run = lines[1];
        Assert.True(run.GetProperty("timedOut").GetBoolean());
        Assert.Equal("running", run.GetProperty("state").GetProperty("status").GetString());

        var wait = lines[2];
        Assert.True(wait.GetProperty("timedOut").GetBoolean());

        var interrupt = lines[3];
        Assert.Equal("stopped", interrupt.GetProperty("state").GetProperty("status").GetString());
        Assert.Equal("interrupt", interrupt.GetProperty("state").GetProperty("stop").GetProperty("reason").GetString());

        var locals = lines[4];
        Assert.Contains("spins", locals.GetProperty("data").EnumerateArray().Select(l => l.GetProperty("name").GetString()));
    }

    [Fact]
    public void BadInputGetsAnErrorReplyInsteadOfEndingTheSession()
    {
        var lines = Talk([
            "{not json",
            "{\"id\":5}",
            "frobnicate",
            "wait",
            "info"], closeInput: true);

        Assert.False(lines[1].GetProperty("ok").GetBoolean());
        Assert.Contains("not valid json", lines[1].GetProperty("error").GetString());

        Assert.False(lines[2].GetProperty("ok").GetBoolean());
        Assert.Equal(5, lines[2].GetProperty("id").GetInt32());

        Assert.False(lines[3].GetProperty("ok").GetBoolean());
        Assert.Contains("unknown command", lines[3].GetProperty("error").GetString());

        Assert.Equal("nothing is running", lines[4].GetProperty("text").GetString());

        // and it still answers after all of that
        Assert.True(lines[5].GetProperty("ok").GetBoolean());
    }

    [Fact]
    public void ClosingTheInputEndsTheSession()
    {
        // no exit command: the process must finish by itself when stdin closes
        var lines = Talk(["info"], closeInput: true, timeoutMs: 30_000);
        Assert.Equal(2, lines.Count);
    }

    [Fact]
    public void ExitedRepliesCarryTheExitCode()
    {
        var lines = Talk(["run", "exit"]);
        var state = lines.Skip(1).Single(l => l.GetProperty("cmd").GetString() == "run").GetProperty("state");
        Assert.Equal("exited", state.GetProperty("status").GetString());
        Assert.Equal(0, state.GetProperty("exitCode").GetInt32());
    }

    [Fact]
    public void TheFilePathIsOnlySentWhenItChanges()
    {
        var lines = Talk([ValuesStop("primitives"), "run", "next", "exit"], MiniDbgRunner.ValuesExe);

        var run = lines.Skip(1).Single(l => l.GetProperty("cmd").GetString() == "run");
        Assert.True(run.GetProperty("state").GetProperty("stop").TryGetProperty("file", out _));

        var next = lines.Skip(1).Single(l => l.GetProperty("cmd").GetString() == "next");
        Assert.False(next.GetProperty("state").GetProperty("stop").TryGetProperty("file", out _));
    }

    static (int Code, string Out) Client(params string[] args)
    {
        var psi = new ProcessStartInfo(MiniDbgRunner.DebuggerExe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var text = p.StandardOutput.ReadToEnd();
        p.WaitForExit(60_000);
        return (p.ExitCode, text);
    }

    [Fact]
    public void ASessionKeepsItsStateBetweenSeparateCommands()
    {
        var name = "t" + Guid.NewGuid().ToString("N")[..8];
        var line = MiniDbgRunner.Line("primitives", MiniDbgRunner.ValuesSource);
        try
        {
            Assert.Equal(0, Client("--start", name, MiniDbgRunner.ValuesExe).Code);
            Assert.Contains(name, Client("--sessions").Out);

            Assert.Equal(0, Client("--send", name, $"break Program.cs {line}").Code);
            var run = Client("--send", name, "run");
            Assert.Equal(0, run.Code);
            Assert.Contains("\"status\":\"stopped\"", run.Out);

            // a separate process, same stopped program
            var locals = Client("--send", name, "print i");
            Assert.Equal(0, locals.Code);
            Assert.Contains("-42", locals.Out);

            // a failed command is exit code 1
            Assert.Equal(1, Client("--send", name, "frobnicate").Code);

            Assert.Equal(0, Client("--stop", name).Code);
            Assert.DoesNotContain(name, Client("--sessions").Out);
            Assert.Equal(2, Client("--send", name, "info").Code);
        }
        finally
        {
            Client("--stop", name);
            MiniDbgRunner.KillStrays();
        }
    }

    [Fact]
    public void HelpSaysWhereTheExeAndTheSourceLive()
    {
        var help = Client("--help").Out;
        Assert.Contains("MiniDbg.exe", help);
        Assert.Contains(MiniDbgRunner.RepoRoot.TrimEnd('\\', '/'), help);
        Assert.Contains("--feedback", Client("--help", "agent").Out);
    }

    [Fact]
    public void FeedbackIsAppendedToTheLogWithItsFolder()
    {
        var home = Path.Combine(Path.GetTempPath(), "minidbg-fb-" + Guid.NewGuid().ToString("N")[..8]);
        Environment.SetEnvironmentVariable("MINIDBG_HOME", home);
        try
        {
            Assert.Contains("no feedback yet", Client("--feedback").Out);
            Client("--feedback", "print", "can", "not", "call", "methods");
            Client("--feedback", "second one");

            var log = File.ReadAllText(Path.Combine(home, "feedback.md"));
            Assert.Contains("print can not call methods", log);
            Assert.Contains("second one", log);
            Assert.Equal(2, log.Split("## ").Length - 1);
            Assert.Contains("print can not call methods", Client("--feedback").Out);
        }
        finally
        {
            Environment.SetEnvironmentVariable("MINIDBG_HOME", null);
            try { Directory.Delete(home, true); } catch { }
        }
    }

    [Fact]
    public void StepsReportTheNewLine()
    {
        var line = MiniDbgRunner.Line("primitives", MiniDbgRunner.ValuesSource);
        var lines = Talk([ValuesStop("primitives"), "run", "next", "exit"], MiniDbgRunner.ValuesExe);

        var next = lines.Skip(1).Single(l => l.GetProperty("cmd").GetString() == "next");
        var stop = next.GetProperty("state").GetProperty("stop");
        Assert.Equal("step", stop.GetProperty("reason").GetString());
        Assert.Equal(line + 1, stop.GetProperty("line").GetInt32());
    }
}
