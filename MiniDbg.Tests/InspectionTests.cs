using Xunit;

namespace MiniDbg.Tests;

[Collection("debugger")]
public class InspectionTests
{
    [Fact]
    public void BacktraceShowsTheWholeCallChain()
    {
        var inner = MiniDbgRunner.Line("inner");
        var output = MiniDbgRunner.Run([$"break Program.cs {inner}", "run", "bt", "exit"]);

        Assert.Contains("Program.Inner", output);
        Assert.Contains("Program.Middle", output);
        Assert.Contains("Program.Outer", output);
        Assert.Contains("Program.RunDefault", output);
        Assert.Contains("Program.Main", output);
    }

    [Fact]
    public void FrameSelectionChangesWhichLocalsAreVisible()
    {
        var inner = MiniDbgRunner.Line("inner");
        var output = MiniDbgRunner.Run(
            [$"break Program.cs {inner}", "run", "locals", "frame 1", "locals", "exit"]);

        // Inner has "deepest", Middle has "fromInner"
        Assert.Contains("deepest = 6", output);
        Assert.Contains("fromInner = 0", output);
    }

    [Fact]
    public void UpAndDownWalkTheStack()
    {
        var inner = MiniDbgRunner.Line("inner");
        var middleCall = MiniDbgRunner.Line("middle-call");
        var output = MiniDbgRunner.Run([$"break Program.cs {inner}", "run", "up", "down", "exit"]);

        Assert.Contains($"at Program.cs:{middleCall}", output);
        Assert.Contains($"at Program.cs:{inner}", output);
    }

    [Fact]
    public void PrintExpandsAnObjectIntoItsFields()
    {
        var line = MiniDbgRunner.Line("after-person");
        var output = MiniDbgRunner.Run([$"break Program.cs {line}", "run", "print person", "exit"]);

        Assert.Contains("person = {Person}", output);
        Assert.Contains("Name = \"Ada\"", output);
        Assert.Contains("Age = 36", output);
    }

    [Fact]
    public void PrintWalksNestedFieldPaths()
    {
        var line = MiniDbgRunner.Line("after-person");
        var output = MiniDbgRunner.Run(
            [$"break Program.cs {line}", "run", "print person.Home.City", "exit"]);

        Assert.Contains("person.Home.City = \"London\"", output);
    }

    [Fact]
    public void PrintIndexesIntoArrays()
    {
        var line = MiniDbgRunner.Line("after-person");
        var output = MiniDbgRunner.Run(
            [$"break Program.cs {line}", "run", "print person.Scores", "print person.Scores[1]", "exit"]);

        Assert.Contains("[0] = 7", output);
        Assert.Contains("person.Scores[1] = 8", output);
    }

    [Fact]
    public void PrintReportsAMissingFieldClearly()
    {
        var line = MiniDbgRunner.Line("after-person");
        var output = MiniDbgRunner.Run([$"break Program.cs {line}", "run", "print person.Nope", "exit"]);

        Assert.Contains("no field named Nope", output);
    }

    [Fact]
    public void UnhandledExceptionStopsTheDebuggerWithTypeAndMessage()
    {
        var output = MiniDbgRunner.Run(["run", "bt", "exit"], targetArgs: "crash");

        Assert.Contains("*** unhandled exception ***", output);
        Assert.Contains("System.DivideByZeroException", output);
        Assert.Contains("Attempted to divide by zero", output);
        Assert.Contains("Program.RunCrash", output);
    }

    [Fact]
    public void CaughtExceptionsAreIgnoredByDefault()
    {
        // TryFail throws and catches internally; the default mode should not stop
        var output = MiniDbgRunner.Run(["run", "exit"]);

        Assert.DoesNotContain("*** exception thrown ***", output);
        Assert.Contains("*** target exited ***", output);
    }

    [Fact]
    public void CatchThrownStopsOnAHandledException()
    {
        var output = MiniDbgRunner.Run(["catch throw", "run", "exit"]);

        Assert.Contains("*** exception thrown ***", output);
        Assert.Contains("boom from Boom()", output);
    }

    [Fact]
    public void InterruptLandsOnManagedSourceEvenWhenTheLeafIsNative()
    {
        // the hang loop sits in Thread.Sleep, so the leaf frame has no il at all
        var hangBody = MiniDbgRunner.Line("hang-body");
        var output = MiniDbgRunner.Run(
            [$"break Program.cs {hangBody}", "run", "delete 1", "continue", "interrupt", "bt", "locals", "exit"],
            targetArgs: "hang", timeoutMs: 60_000);

        Assert.Contains("*** interrupted ***", output);
        Assert.Contains("[native frame]", output);
        Assert.Contains("Program.RunHang", output);
        // and we land on a frame with real source, not the native leaf
        Assert.Contains($"at Program.cs:{hangBody + 1}", output);
        Assert.Contains("spins = ", output);
    }
}
