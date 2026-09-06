using System.Text.RegularExpressions;
using Xunit;

namespace MiniDbg.Tests;

[Collection("debugger")]
public class SourceContextTests
{
    [Fact]
    public void WhereShowsTheStackAndTheSourceAroundTheSelectedFrame()
    {
        var inner = MiniDbgRunner.Line("inner");
        var output = MiniDbgRunner.Run([$"break Program.cs {inner}", "run", "where", "exit"]);

        Assert.Contains("Program.Inner", output);
        Assert.Contains("Program.Main", output);
        Assert.Matches(new Regex($@"^>\s+{inner}\s+return deepest;", RegexOptions.Multiline), output);
    }

    [Fact]
    public void BacktraceStaysTerse()
    {
        var inner = MiniDbgRunner.Line("inner");
        var output = MiniDbgRunner.Run([$"break Program.cs {inner}", "run", "bt", "exit"]);

        var afterStop = output[(output.IndexOf("*** breakpoint hit ***", StringComparison.Ordinal))..];
        var stackAt = afterStop.IndexOf("Program.Inner", StringComparison.Ordinal);

        // the stop banner lists source, but nothing after the stack listing should
        Assert.Contains("Program.Main", afterStop);
        Assert.DoesNotMatch(
            new Regex($@"^>\s+{inner}\s+return deepest;", RegexOptions.Multiline),
            afterStop[stackAt..]);
    }

    [Fact]
    public void ListsizeChangesHowMuchSourceIsShown()
    {
        var inner = MiniDbgRunner.Line("inner");
        var output = MiniDbgRunner.Run(
            [$"break Program.cs {inner}", "run", "listsize 1", "where", "exit"]);

        Assert.Contains("listsize: 1", output);

        var afterSetting = output[(output.IndexOf("listsize: 1", StringComparison.Ordinal))..];
        // one line either side means the line two below is not listed
        Assert.Matches(new Regex($@"^\s+{inner + 1}\s", RegexOptions.Multiline), afterSetting);
        Assert.DoesNotMatch(new Regex($@"^\s+{inner + 2}\s", RegexOptions.Multiline), afterSetting);
    }

    [Fact]
    public void ListsizeWithNoArgumentReportsTheCurrentValue()
    {
        var output = MiniDbgRunner.Run(["listsize", "exit"]);
        Assert.Contains("listsize: 5", output);
    }

    [Fact]
    public void ScriptedInputProducesNoPromptNoise()
    {
        // the prompt is the repl's job and is suppressed for redirected stdin. it used to
        // be written by the reader thread, which ran ahead of the repl and printed the
        // prompt above the output of the command still being executed.
        var line = MiniDbgRunner.Line("loop-body");
        var output = MiniDbgRunner.Run([$"break Program.cs {line}", "run", "locals", "exit"]);

        Assert.DoesNotContain("(minidbg)", output);
    }

    [Fact]
    public void ScriptedCommandsKeepTheirOrderWhileTheTargetRuns()
    {
        // exit typed at a terminal quits immediately even mid-run, but a *scripted* exit
        // must wait its turn, or "run; exit" would quit before the target finished
        var output = MiniDbgRunner.Run(["run", "exit"]);

        Assert.Contains("*** target exited ***", output);
    }

    [Fact]
    public void CommandOutputAppearsInTheOrderTheCommandsWereGiven()
    {
        var line = MiniDbgRunner.Line("loop-body");
        var output = MiniDbgRunner.Run(
            [$"break Program.cs {line}", "run", "locals", "print username", "exit"]);

        var bound = output.IndexOf("breakpoint 1 bound", StringComparison.Ordinal);
        var hit = output.IndexOf("*** breakpoint hit ***", StringComparison.Ordinal);
        var locals = output.IndexOf("sum = 0", StringComparison.Ordinal);
        var printed = output.IndexOf("username = \"Developer\"", StringComparison.Ordinal);

        Assert.True(bound >= 0 && hit > bound, "bind should be reported before the hit");
        Assert.True(locals > hit, "locals should follow the stop");
        Assert.True(printed > locals, "print should follow locals");
    }
}
