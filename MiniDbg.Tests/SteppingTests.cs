using Xunit;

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
    public void StepWithoutBeingStoppedIsRejected()
    {
        var output = MiniDbgRunner.Run(["next", "exit"]);
        Assert.Contains("not stopped", output);
    }
}
