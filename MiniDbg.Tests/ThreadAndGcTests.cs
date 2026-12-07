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
    public void GcCommandReportsCollectionsAndAllocationsAfterTheTargetExits()
    {
        var output = MiniDbgRunner.Run(["run", "gc", "exit"], targetArgs: "gc");

        var gen2 = Regex.Match(output, @"collections\s+gen0 \d+\s+gen1 \d+\s+gen2 (\d+)");
        Assert.True(gen2.Success, output);
        Assert.True(int.Parse(gen2.Groups[1].Value) >= 1, output);
        Assert.Contains("Induced", output);
        Assert.Contains("System.Byte[]", output);
    }
}
