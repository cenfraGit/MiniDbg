using System.Diagnostics;
using Xunit;

namespace MiniDbg.Tests;

[Collection("debugger")]
public class AttachTests
{
    [Fact]
    public void BreakpointByMethodNameLandsOnTheFirstStatement()
    {
        var output = MiniDbgRunner.Run(["break Program.Counter", "run", "bt", "locals", "exit"]);

        Assert.Contains("*** breakpoint hit ***", output);
        Assert.Contains("Program.Counter", output);
        Assert.Contains("username = \"Developer\"", output);
    }

    [Fact]
    public void MethodBreakpointSkipsThePrologue()
    {
        // the opening brace is the first sequence point; we want the statement after it
        var entry = MiniDbgRunner.Line("counter-entry");
        var output = MiniDbgRunner.Run(["break Program.Counter", "run", "where", "exit"]);

        Assert.Contains($"at Program.cs:{entry + 1}", output);
    }

    [Fact]
    public void AttachToARunningProcessResolvesSymbolsAndLeavesItAlive()
    {
        MiniDbgRunner.KillStrays();

        using var target = Process.Start(new ProcessStartInfo(MiniDbgRunner.TargetExe, "hang")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
        })!;

        try
        {
            Thread.Sleep(2500);
            Assert.False(target.HasExited, "fixture exited before we could attach");

            var output = MiniDbgRunner.Run(
                ["interrupt", "bt", "locals", "exit"],
                debuggerArgs: $"--attach {target.Id}",
                timeoutMs: 60_000);

            Assert.Contains("runtime attached", output);
            Assert.Contains("Program.RunHang", output);
            Assert.Contains("spins = ", output);

            // detaching must not take the process down with it
            target.Refresh();
            Assert.False(target.HasExited, "detach killed a process we only attached to");
        }
        finally
        {
            try { target.Kill(entireProcessTree: true); } catch { }
        }
    }
}
