using System.Text.RegularExpressions;
using Xunit;

namespace MiniDbg.Tests;

[Collection("debugger")]
public class CliTests
{
    [Fact]
    public void DebuggeeOutputIsPrefixedSeparatelyFromDebuggerOutput()
    {
        var output = MiniDbgRunner.Run(["run", "exit"]);

        // the program's own writes go through our pipe and are tagged
        Assert.Contains("out| Hello Developer, count: 1", output);
        Assert.Contains("out| total = 6", output);
        // debugger chrome is not tagged
        Assert.Contains("[minidbg] runtime attached", output);
    }

    [Fact]
    public void ListShowsSourceAroundTheStopWithACurrentLineMarker()
    {
        var line = MiniDbgRunner.Line("loop-body");
        var output = MiniDbgRunner.Run([$"break Program.cs {line}", "run", "list", "exit"]);

        // the current line carries a ">" gutter marker next to its number
        Assert.Matches(new Regex($@"^>\s+{line}\s+sum \+= i;", RegexOptions.Multiline), output);
        // and neighbours are listed without one
        Assert.Matches(new Regex($@"^\s+{line + 1}\s+Console\.WriteLine", RegexOptions.Multiline), output);
    }

    [Fact]
    public void BreakpointStopAlsoListsNearbySource()
    {
        var line = MiniDbgRunner.Line("loop-body");
        var output = MiniDbgRunner.Run([$"break Program.cs {line}", "run", "exit"]);

        Assert.Contains("*** breakpoint hit ***", output);
        Assert.Contains("sum += i;", output);
    }

    [Fact]
    public void BreakFlagSetsABreakpointBeforeTheFirstPrompt()
    {
        var line = MiniDbgRunner.Line("loop-body");
        var output = MiniDbgRunner.Run(["run", "exit"], debuggerArgs: $"--break Program.cs:{line}");

        Assert.Contains($"breakpoint 1 bound at Program.cs:{line}", output);
        Assert.Contains("*** breakpoint hit ***", output);
    }

    [Fact]
    public void EvalFlagRunsCommandsBeforeTheFirstPrompt()
    {
        var line = MiniDbgRunner.Line("loop-body");
        var output = MiniDbgRunner.Run(
            ["exit"], debuggerArgs: $"--break Program.cs:{line} --eval run --eval locals");

        Assert.Contains("*** breakpoint hit ***", output);
        Assert.Contains("username = \"Developer\"", output);
    }

    [Fact]
    public void InterruptBreaksIntoAProgramThatWouldNeverStop()
    {
        // the hang fixture loops forever; without an async break the repl would wedge
        var output = MiniDbgRunner.Run(["run", "interrupt", "exit"], targetArgs: "hang", timeoutMs: 60_000);

        Assert.Contains("*** interrupted ***", output);
        Assert.DoesNotContain("TIMED OUT", output);
    }

    [Fact]
    public void InterruptIsRejectedWhenNothingIsRunning()
    {
        var output = MiniDbgRunner.Run(["interrupt", "exit"]);
        Assert.Contains("not running", output);
    }

    [Fact]
    public void ColourIsDisabledWhenOutputIsRedirected()
    {
        var output = MiniDbgRunner.Run(["run", "exit"]);

        // no ansi escapes should survive into a piped transcript
        Assert.DoesNotContain((char)0x1b, output);
    }

    [Fact]
    public void UnknownCommandIsReportedWithoutKillingTheSession()
    {
        var output = MiniDbgRunner.Run(["notacommand", "info", "exit"]);

        Assert.Contains("unknown command 'notacommand'", output);
        Assert.Contains("no breakpoints", output);
    }
}
