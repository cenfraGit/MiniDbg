using Xunit;

namespace MiniDbg.Tests;

[Collection("debugger")]
public class BreakpointControlTests
{
    const string Hit = "*** breakpoint hit ***";

    [Fact]
    public void ConditionalBreakpointOnlyStopsWhenTheConditionHolds()
    {
        var line = MiniDbgRunner.Line("loop-body");
        var output = MiniDbgRunner.Run(
            [$"break Program.cs {line} if i == 3", "run", "locals", "continue", "exit"]);

        // the loop runs three times but only the third satisfies the condition
        Assert.Equal(1, MiniDbgRunner.CountOccurrences(output, Hit));
        Assert.Contains("i = 3", output);
        Assert.Contains("sum = 3", output);
        Assert.Contains("*** target exited ***", output);
    }

    [Fact]
    public void ConditionsCanBeFullExpressions()
    {
        var line = MiniDbgRunner.Line("loop-body");
        var output = MiniDbgRunner.Run(
            [$"break Program.cs {line} if i > 1 && i * 2 < 5 && username == \"Developer\"", "run", "locals", "continue", "exit"]);

        // only i == 2 satisfies all three parts
        Assert.Equal(1, MiniDbgRunner.CountOccurrences(output, Hit));
        Assert.Contains("i = 2", output);
    }

    [Fact]
    public void ABrokenConditionStopsInsteadOfSilentlyNeverFiring()
    {
        var line = MiniDbgRunner.Line("loop-body");
        var output = MiniDbgRunner.Run([$"break Program.cs {line} if nothing == 1", "run", "exit"]);

        Assert.Contains(Hit, output);
    }

    [Fact]
    public void ConditionCountsEveryEvaluationAsAHit()
    {
        var line = MiniDbgRunner.Line("loop-body");
        var output = MiniDbgRunner.Run(
            [$"break Program.cs {line} if i == 3", "run", "info", "exit"]);

        Assert.Contains("if i == 3", output);
        Assert.Contains("(hit 3)", output);
    }

    [Fact]
    public void OneShotBreakpointDeletesItselfAfterFiring()
    {
        var line = MiniDbgRunner.Line("loop-body");
        var output = MiniDbgRunner.Run([$"tbreak Program.cs {line}", "run", "info", "continue", "exit"]);

        Assert.Equal(1, MiniDbgRunner.CountOccurrences(output, Hit));
        Assert.Contains("no breakpoints", output);
        Assert.Contains("*** target exited ***", output);
    }

    [Fact]
    public void DisabledBreakpointDoesNotStopTheTarget()
    {
        var line = MiniDbgRunner.Line("loop-body");
        var output = MiniDbgRunner.Run(
            [$"break Program.cs {line}", "disable 1", "run", "exit"]);

        Assert.Contains("breakpoint 1 disabled", output);
        Assert.DoesNotContain(Hit, output);
        Assert.Contains("*** target exited ***", output);
    }

    [Fact]
    public void DeleteRemovesABreakpoint()
    {
        var line = MiniDbgRunner.Line("loop-body");
        var output = MiniDbgRunner.Run(
            [$"break Program.cs {line}", "delete 1", "info", "run", "exit"]);

        Assert.Contains("deleted breakpoint 1", output);
        Assert.Contains("no breakpoints", output);
        Assert.DoesNotContain(Hit, output);
    }

    [Fact]
    public void DeleteWithNoArgumentRemovesEverything()
    {
        var body = MiniDbgRunner.Line("loop-body");
        var inner = MiniDbgRunner.Line("inner");
        var output = MiniDbgRunner.Run(
            [$"break Program.cs {body}", $"break Program.cs {inner}", "delete", "info", "exit"]);

        Assert.Contains("deleted 2 breakpoint(s)", output);
        Assert.Contains("no breakpoints", output);
    }

    [Fact]
    public void SetWritesAPrimitiveBackIntoTheDebuggee()
    {
        var line = MiniDbgRunner.Line("loop-body");
        var output = MiniDbgRunner.Run(
            [$"break Program.cs {line}", "run", "set sum = 100", "locals", "exit"]);

        Assert.Contains("sum updated", output);
        Assert.Contains("sum = 100", output);
    }

    [Fact]
    public void SetRejectsANonPrimitiveTarget()
    {
        var line = MiniDbgRunner.Line("after-person");
        var output = MiniDbgRunner.Run(
            [$"break Program.cs {line}", "run", "set person = 5", "exit"]);

        Assert.Contains("only primitive values can be assigned", output);
    }

    [Fact]
    public void ThreadsListsTheWorkerThreadAndCanSwitchToIt()
    {
        var worker = MiniDbgRunner.Line("worker");
        var output = MiniDbgRunner.Run(
            [$"break Program.cs {worker}", "run", "threads", "bt", "exit"], targetArgs: "threads");

        Assert.Contains(Hit, output);
        Assert.Contains("Program.Worker", output);
        // more than one managed thread is alive at the stop
        Assert.True(MiniDbgRunner.CountOccurrences(output, "thread ") >= 2);
    }
}
