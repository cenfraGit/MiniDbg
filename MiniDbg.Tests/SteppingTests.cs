using Xunit;
using System.Text.RegularExpressions;

namespace MiniDbg.Tests;

[Collection("debugger")]
public class SteppingTests
{
    [Fact]
    public void StepEntersTheCalledMethod()
    {
        var callSite = MiniDbgRunner.Line("call-counter");
        var entry = MiniDbgRunner.Line("counter-entry");
        var output = MiniDbgRunner.Run(
            [$"break Program.cs {callSite}", "run", "step", "where", "exit"]);

        Assert.Contains($"at Program.cs:{entry}", output);
    }

    [Fact]
    public void NextWalksConsecutiveLinesWithoutEnteringCalls()
    {
        var header = MiniDbgRunner.Line("loop-header");
        var output = MiniDbgRunner.Run(
            [$"break Program.cs {header}", "run", "next", "next", "exit"]);

        Assert.Contains($"at Program.cs:{MiniDbgRunner.Line("loop-brace")}", output);
        Assert.Contains($"at Program.cs:{MiniDbgRunner.Line("loop-body")}", output);
    }

    [Fact]
    public void FinishReturnsToTheCaller()
    {
        var inner = MiniDbgRunner.Line("inner");
        var middleCall = MiniDbgRunner.Line("middle-call");
        var output = MiniDbgRunner.Run(
            [$"break Program.cs {inner}", "run", "where", "finish", "where", "exit"]);

        Assert.Contains($"at Program.cs:{inner}", output);
        Assert.Contains($"at Program.cs:{middleCall}", output);
    }

    [Fact]
    public void NextReportsLocationAfterStepping()
    {
        var line = MiniDbgRunner.Line("loop-body");
        var output = MiniDbgRunner.Run([$"break Program.cs {line}", "run", "next", "exit"]);

        Assert.Contains("*** breakpoint hit ***", output);
        Assert.Contains($"at Program.cs:{line + 1}", output);
    }

    [Fact]
    public void NextOntoABreakpointDoesNotLeaveAStaleStopBehind()
    {
        // stepping around the loop lands back on the breakpoint line, which raises both a
        // breakpoint and a step-complete. the next step must still move forward one line.
        var body = MiniDbgRunner.Line("loop-body");
        var output = MiniDbgRunner.Run(
            [$"break Program.cs {body}", "run", "next", "next", "next", "next", "next", "next", "where", "exit"]);

        Assert.Equal(2, Regex.Matches(output, @"\*\*\* breakpoint hit \*\*\*").Count);
        Assert.Contains($"* #0  Program.Counter  at Program.cs:{body + 1}", output);
    }

    [Fact]
    public void BreakpointsStillHitWhenTheTargetIsRunAgain()
    {
        var body = MiniDbgRunner.Line("loop-body");
        var output = MiniDbgRunner.Run(
            [$"break Program.cs {body}", "run", "continue", "continue", "continue", "run", "exit"]);

        Assert.Contains("*** target exited ***", output);
        Assert.Equal(4, Regex.Matches(output, @"\*\*\* breakpoint hit \*\*\*").Count);
    }

    [Fact]
    public void StepWithoutBeingStoppedIsRejected()
    {
        var output = MiniDbgRunner.Run(["next", "exit"]);
        Assert.Contains("not stopped", output);
    }
}
