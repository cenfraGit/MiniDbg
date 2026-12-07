using System.Text.RegularExpressions;
using Xunit;

namespace MiniDbg.Tests;

[Collection("debugger")]
public class ThreadAndGcTests
{
    [Fact]
    public void ThreadsShowNamesEntryMethodsAndRuntimeHelpers()
    {
        var worker = MiniDbgRunner.Line("worker");
        var output = MiniDbgRunner.Run(
            [$"break Program.cs {worker}", "run", "threads", "exit"], targetArgs: "threads");

        // Thread.Name reaches the os thread description, which is where it is read from
        Assert.Matches(@"managed\s+minidbg-worker\s+runs ", output);
        Assert.Contains(".NET Finalizer", output);
        // helper threads the debugging api never lists
        Assert.Matches(@"native\s+\.NET ", output);
    }

    [Fact]
    public void EachThreadShowsItsOwnStackAndLocals()
    {
        var worker = MiniDbgRunner.Line("worker");
        var output = MiniDbgRunner.Run(
            [$"break Program.cs {worker}", "run",
             "bt", "locals",
             "thread Program.Main", "bt",
             "thread minidbg-worker", "bt", "locals",
             "exit"],
            targetArgs: "threads");

        // the breakpoint is hit on the worker, and its locals are the worker's
        var first = output.IndexOf("*** breakpoint hit ***", StringComparison.Ordinal);
        Assert.True(first >= 0, output);
        Assert.Contains("seed = 21", output);

        // the main thread is parked in Join: RunThreads and Main on its stack, not Worker
        var mainStack = output[output.IndexOf("Program.RunThreads", StringComparison.Ordinal)..];
        Assert.Contains("Program.Main", mainStack);
        Assert.DoesNotContain("Program.Worker", mainStack[..mainStack.IndexOf("Program.Main", StringComparison.Ordinal)]);

        // switching back gives the worker's frames again
        var afterSwitch = mainStack[mainStack.IndexOf("Program.Main", StringComparison.Ordinal)..];
        Assert.Contains("Program.Worker", afterSwitch);
        Assert.Contains("doubled = 42", afterSwitch);
    }

    [Fact]
    public void SelectingAThreadThatDoesNotExistSaysSo()
    {
        var worker = MiniDbgRunner.Line("worker");
        var output = MiniDbgRunner.Run(
            [$"break Program.cs {worker}", "run", "thread nothing-like-this", "exit"], targetArgs: "threads");
        Assert.Contains("no managed thread matching", output);
    }

    [Fact]
    public void GcCommandReportsCollectionsAndAllocationsAfterTheTargetExits()
    {
        var output = MiniDbgRunner.Run(["run", "gc", "exit"], targetArgs: "gc");

        var gen2 = Regex.Match(output, @"collections\s+gen0 \d+\s+gen1 \d+\s+gen2 (\d+)");
        Assert.True(gen2.Success, output);
        Assert.True(int.Parse(gen2.Groups[1].Value) >= 1, output);
        Assert.Contains("Induced", output);
        Assert.Contains("System.Byte[]", output);
    }

    /// the target prints the runtime's own collection counts. those are cumulative per
    /// generation (CollectionCount(1) includes gen2), the monitor's are exclusive, so the
    /// two views have to add up the same way.
    [Fact]
    public void GcCountsMatchWhatTheRuntimeReportsAboutItself()
    {
        var output = MiniDbgRunner.Run(["run", "gc", "exit"], targetArgs: "gc");

        var truth = Regex.Match(output, @"gc-counts (\d+) (\d+) (\d+)");
        var seen = Regex.Match(output, @"collections\s+gen0 (\d+)\s+gen1 (\d+)\s+gen2 (\d+)");
        Assert.True(truth.Success && seen.Success, output);

        var (c0, c1, c2) = (int.Parse(truth.Groups[1].Value), int.Parse(truth.Groups[2].Value), int.Parse(truth.Groups[3].Value));
        var (g0, g1, g2) = (int.Parse(seen.Groups[1].Value), int.Parse(seen.Groups[2].Value), int.Parse(seen.Groups[3].Value));

        Assert.Equal(c2, g2);
        Assert.Equal(c1, g1 + g2);
        Assert.Equal(c0, g0 + g1 + g2);
    }
}
