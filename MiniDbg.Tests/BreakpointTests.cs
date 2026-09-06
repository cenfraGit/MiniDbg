using Xunit;

namespace MiniDbg.Tests;

[Collection("debugger")]
public class BreakpointTests
{
    const string Hit = "*** breakpoint hit ***";

    [Fact]
    public void PendingBreakpointBindsWhenModuleLoads()
    {
        var line = MiniDbgRunner.Line("loop-body");
        var output = MiniDbgRunner.Run([$"break Program.cs {line}", "run", "exit"]);

        Assert.Contains($"breakpoint 1 pending at Program.cs:{line}", output);
        Assert.Contains($"breakpoint 1 bound at Program.cs:{line}", output);
        Assert.Contains(Hit, output);
    }

    [Fact]
    public void BreakpointOnSimpleLineHitsOncePerIteration()
    {
        var line = MiniDbgRunner.Line("loop-body");
        var output = MiniDbgRunner.Run(
            [$"break Program.cs {line}", "run", "continue", "continue", "continue", "exit"]);

        // the loop runs three times, so three stops and then the target finishes
        Assert.Equal(3, MiniDbgRunner.CountOccurrences(output, Hit));
        Assert.Contains("*** target exited ***", output);
    }

    [Fact]
    public void ForHeaderBindsToMultipleIlOffsetsAndBreaksEachIteration()
    {
        var line = MiniDbgRunner.Line("loop-header");
        var output = MiniDbgRunner.Run(
            [$"break Program.cs {line}", "run", "continue", "continue", "continue", "continue", "exit"]);

        // a for header compiles to an initializer plus a back edge: two bound locations,
        // giving one stop for the initializer and one per iteration
        Assert.Contains($"bound at Program.cs:{line} (2 il locations)", output);
        Assert.Equal(4, MiniDbgRunner.CountOccurrences(output, Hit));
    }

    [Fact]
    public void LocalsShowNamedLocalsAndParameters()
    {
        var line = MiniDbgRunner.Line("loop-body");
        var output = MiniDbgRunner.Run([$"break Program.cs {line}", "run", "locals", "exit"]);

        Assert.Contains("sum = 0", output);
        Assert.Contains("i = 1", output);
        Assert.Contains("username = \"Developer\"", output);
    }

    [Fact]
    public void LocalsAdvanceAcrossIterations()
    {
        var line = MiniDbgRunner.Line("loop-body");
        var output = MiniDbgRunner.Run(
            [$"break Program.cs {line}", "run", "locals", "continue", "locals", "exit"]);

        Assert.Contains("sum = 0", output);
        Assert.Contains("i = 1", output);
        Assert.Contains("sum = 1", output);
        Assert.Contains("i = 2", output);
    }

    [Fact]
    public void InfoListsBreakpointState()
    {
        var line = MiniDbgRunner.Line("loop-body");
        var output = MiniDbgRunner.Run([$"break Program.cs {line}", "info", "exit"]);

        Assert.Contains($"Program.cs:{line}", output);
        Assert.Contains("pending", output);
    }

    [Fact]
    public void BreakpointAcceptsColonSyntax()
    {
        var line = MiniDbgRunner.Line("loop-body");
        var output = MiniDbgRunner.Run([$"break Program.cs:{line}", "run", "exit"]);

        Assert.Contains($"breakpoint 1 bound at Program.cs:{line}", output);
    }

    [Fact]
    public void TargetRunsToCompletionWithNoBreakpoints()
    {
        var output = MiniDbgRunner.Run(["run", "exit"]);

        Assert.Contains("*** target exited ***", output);
        Assert.DoesNotContain(Hit, output);
    }
}
