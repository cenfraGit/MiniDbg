using System.Text.RegularExpressions;
using Xunit;

namespace MiniDbg.Tests;

/// what the debugger shows for locals has to be right, so these stop in a fixture whose
/// values are fixed and known and compare every one of them, line for line.
[Collection("debugger")]
public class ValueTests
{
    static string Stop(string marker, params string[] commands)
    {
        var line = MiniDbgRunner.Line(marker, MiniDbgRunner.ValuesSource);
        string[] script = [$"break Program.cs {line}", "run", "locals", .. commands, "exit"];
        return MiniDbgRunner.Run(script, targetExe: MiniDbgRunner.ValuesExe);
    }

    /// a line of the form "  name = value", matched whole so "i" cannot match "ui"
    static void HasLocal(string output, string name, string value) =>
        Assert.True(
            Regex.IsMatch(output, $@"^\s+{Regex.Escape(name)} = {Regex.Escape(value)}\r?$", RegexOptions.Multiline),
            $"expected '{name} = {value}' in:\n{output}");

    [Theory]
    [InlineData("b", "200")]
    [InlineData("sb", "-5")]
    [InlineData("s", "-1234")]
    [InlineData("us", "65000")]
    [InlineData("i", "-42")]
    [InlineData("ui", "4000000000")]
    [InlineData("l", "-9000000000000")]
    [InlineData("ul", "18000000000000000000")]
    [InlineData("f", "1.5")]
    [InlineData("d", "2.25")]
    [InlineData("yes", "True")]
    [InlineData("c", "'x'")]
    [InlineData("text", "\"hi\"")]
    [InlineData("none", "null")]
    [InlineData("empty", "\"\"")]
    [InlineData("m", "12.34")]
    [InlineData("col", "Green")]
    [InlineData("perm", "Read | Write")]
    [InlineData("when", "2020-01-02 03:04:05")]
    [InlineData("maybe", "9")]
    [InlineData("nothing", "null")]
    public void PrimitiveAndFrameworkValuesAreShownCorrectly(string name, string expected) =>
        HasLocal(Stop("primitives"), name, expected);

    [Fact]
    public void StructsAndBoxedValuesCanBeReadAndExpanded()
    {
        var output = Stop("structs", "print p", "print pair.At.Y", "print pair.Name");

        HasLocal(output, "p", "{Point}");
        HasLocal(output, "boxed", "77");
        HasLocal(output, "X", "3");
        HasLocal(output, "Y", "4");
        HasLocal(output, "pair.At.Y", "2");
        HasLocal(output, "pair.Name", "\"pq\"");
    }

    [Fact]
    public void ArraysShowTheirElementTypeAndSize()
    {
        var output = Stop("objects", "print numbers", "print numbers[2]", "print jagged[1][0]", "print words[1]");

        HasLocal(output, "numbers", "int[3]");
        HasLocal(output, "jagged", "int[][2]");
        HasLocal(output, "grid", "int[2,2]");
        HasLocal(output, "words", "string[2]");
        HasLocal(output, "[1]", "6");
        HasLocal(output, "numbers[2]", "7");
        HasLocal(output, "jagged[1][0]", "2");
        HasLocal(output, "words[1]", "\"b\"");
    }

    [Fact]
    public void ObjectsFollowReferencesAndShowInheritedFields()
    {
        var output = Stop("objects", "print list.Next.Value", "print asBase", "print missing.Value");

        HasLocal(output, "missing", "null");
        HasLocal(output, "list.Next.Value", "2");
        HasLocal(output, "BaseField", "7");
        HasLocal(output, "DerivedField", "\"d\"");
        Assert.Contains("null reference", output);
    }

    [Fact]
    public void AutoPropertiesAreReachedAndListedByTheirPropertyName()
    {
        var output = Stop("objects", "print acct.Name", "print acct.Tag + \"!\"", "print acct");

        HasLocal(output, "acct.Name", "\"Ada\"");
        HasLocal(output, "acct.Tag + \"!\"", "\"vip!\"");
        HasLocal(output, "Name", "\"Ada\"");
        HasLocal(output, "Age", "36");
        Assert.DoesNotContain("BackingField", output);
    }

    [Fact]
    public void ValuesShownAsThemselvesAreNotExpandedIntoTheirInternals()
    {
        var output = Stop("primitives", "print m", "print when", "print col", "print maybe");

        HasLocal(output, "m", "12.34");
        Assert.DoesNotContain("_flags", output);
        Assert.DoesNotContain("_dateData", output);
        Assert.DoesNotContain("value__", output);
        Assert.DoesNotContain("hasValue", output);
    }

    [Fact]
    public void ListsAndDictionariesShowTheirContents()
    {
        var output = Stop("collections", "print list", "print list[1]", "print list[9]", "print map");

        HasLocal(output, "list", "{List<int>} Count = 3");
        HasLocal(output, "[0]", "10");
        HasLocal(output, "[2]", "30");
        HasLocal(output, "list[1]", "20");
        HasLocal(output, "map", "{Dictionary<string, int>} Count = 1");
        HasLocal(output, "[\"one\"]", "1");
        Assert.Contains("out of range", output);
    }

    [Fact]
    public void CommonFrameworkTypesShowTheirValues()
    {
        var output = Stop("framework", "print set", "print queue", "print stack");

        HasLocal(output, "span", "01:02:03");
        HasLocal(output, "id", "11111111-2222-3333-4444-555555555555");
        HasLocal(output, "stamp", "2020-01-02 03:04:05 +01:00");
        HasLocal(output, "pair", "[\"k\", 5]");
        HasLocal(output, "tuple", "(1, \"a\")");
        HasLocal(output, "error", "{System.InvalidOperationException} \"bad\"");
        HasLocal(output, "set", "{HashSet<int>} Count = 3");
        HasLocal(output, "queue", "{Queue<int>} Count = 4");
        HasLocal(output, "stack", "{Stack<int>} Count = 3");
    }

    [Fact]
    public void QueueAndStackListTheirItemsInOrder()
    {
        // the queue has wrapped around its buffer, which is the case an off-by-one would break
        var queue = Stop("framework", "print queue");
        Assert.Matches(@"\[0\] = 2\s+\[1\] = 3\s+\[2\] = 4\s+\[3\] = 5", queue);

        var stack = Stop("framework", "print stack");
        Assert.Matches(@"\[0\] = 3\s+\[1\] = 2\s+\[2\] = 1", stack);

        var set = Stop("framework", "print set");
        Assert.Matches(@"\[0\] = 1\s+\[1\] = 2\s+\[2\] = 3", set);
    }

    /// a release build is where a debugger is most likely to show a stale or wrong value, so
    /// build one and require the same answers
    [Fact]
    public void ReleaseBuildsShowTheSameValues()
    {
        var folder = Path.Combine(Path.GetTempPath(), "minidbg-release-" + Guid.NewGuid().ToString("N"));
        try
        {
            var project = Path.Combine(MiniDbgRunner.RepoRoot, "DebugProjectValues", "DebugProjectValues.csproj");
            var build = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                "dotnet", $"build \"{project}\" -c Release -o \"{folder}\" --nologo -v q")
            { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false })!;
            build.StandardOutput.ReadToEnd();
            build.WaitForExit();
            Assert.Equal(0, build.ExitCode);

            string Release(string marker)
            {
                var line = MiniDbgRunner.Line(marker, MiniDbgRunner.ValuesSource);
                return MiniDbgRunner.Run([$"break Program.cs {line}", "run", "locals", "exit"],
                    targetExe: Path.Combine(folder, "DebugProjectValues.exe"));
            }

            var primitives = Release("primitives");
            HasLocal(primitives, "i", "-42");
            HasLocal(primitives, "ul", "18000000000000000000");
            HasLocal(primitives, "text", "\"hi\"");
            HasLocal(primitives, "col", "Green");
            HasLocal(primitives, "m", "12.34");

            var collections = Release("collections");
            HasLocal(collections, "list", "{List<int>} Count = 3");

            var async = Release("async");
            HasLocal(async, "before", "1");
            HasLocal(async, "after", "2");
        }
        finally
        {
            try { Directory.Delete(folder, recursive: true); } catch { }
        }
    }

    [Theory]
    [InlineData("i * 2 + 1", "-83")]
    [InlineData("i + 100", "58")]
    [InlineData("i / 5", "-8")]
    [InlineData("i % 5", "-2")]
    [InlineData("-i", "42")]
    [InlineData("ui + 1", "4000000001")]
    [InlineData("d * 2", "4.5")]
    [InlineData("f + d", "3.75")]
    [InlineData("!yes", "False")]
    [InlineData("i < 0 && yes", "True")]
    [InlineData("text == \"hi\"", "True")]
    [InlineData("text + \"!\"", "\"hi!\"")]
    [InlineData("text.Length", "2")]
    [InlineData("text[1]", "'i'")]
    [InlineData("c == 'x'", "True")]
    [InlineData("none == null", "True")]
    [InlineData("maybe + 1", "10")]
    [InlineData("col == 5", "True")]
    public void ExpressionsOverLocalsGiveTheRightAnswer(string expression, string expected)
    {
        var output = Stop("primitives", $"print {expression}");
        HasLocal(output, expression, expected);
    }

    [Theory]
    [InlineData("1 / 0", "division by zero")]
    [InlineData("i +", "expression ends too soon")]
    [InlineData("nope + 1", "no local, argument or field named nope")]
    [InlineData("text * 2", "can not use")]
    [InlineData("i && yes", "true or false")]
    public void BadExpressionsReportWhatIsWrong(string expression, string message)
    {
        var output = Stop("primitives", $"print {expression}");
        Assert.Contains(message, output);
    }

    [Theory]
    [InlineData("numbers[1] + numbers[2]", "13")]
    [InlineData("numbers.Length", "3")]
    [InlineData("numbers[numbers.Length - 1]", "7")]
    [InlineData("list.Next.Value + 10", "12")]
    [InlineData("missing == null", "True")]
    [InlineData("words[0] + words[1]", "\"ab\"")]
    [InlineData("jagged[1][1] * 2", "6")]
    public void ExpressionsReachIntoArraysAndObjects(string expression, string expected)
    {
        var output = Stop("objects", $"print {expression}");
        HasLocal(output, expression, expected);
    }

    [Fact]
    public void IndexingPastTheEndOfAnArrayIsAnError() =>
        Assert.Contains("out of range", Stop("objects", "print numbers[numbers.Length]"));

    [Theory]
    [InlineData("list.Count - 1", "2")]
    [InlineData("list[0] + list[2]", "40")]
    [InlineData("map.Count", "1")]
    public void ExpressionsKnowCollectionCounts(string expression, string expected)
    {
        var output = Stop("collections", $"print {expression}");
        HasLocal(output, expression, expected);
    }

    [Fact]
    public void ExpressionsSeeClosureCapturesAndAsyncLocals()
    {
        HasLocal(Stop("closures", "print captured * 2"), "captured * 2", "22");
        HasLocal(Stop("closures", "print captured"), "captured", "11");
        HasLocal(Stop("async", "print before + after"), "before + after", "3");
    }

    [Fact]
    public void ExpressionsKeepTheirSpacingInsideStrings()
    {
        // two spaces inside the literal must survive
        HasLocal(Stop("primitives", "print \"a  b\" + text"), "\"a  b\" + text", "\"a  bhi\"");
    }

    [Fact]
    public void ClosureCapturesAreShownAsLocals()
    {
        var output = Stop("closures");

        HasLocal(output, "captured", "11");
        HasLocal(output, "result", "12");
    }

    [Fact]
    public void GenericMethodLocalsAndArgumentsAreShown()
    {
        var output = Stop("generic");

        HasLocal(output, "copy", "5");
        HasLocal(output, "value", "5");
        HasLocal(output, "label", "\"g\"");
    }

    [Fact]
    public void AsyncMethodLocalsAreShownNotJustTheStateMachine()
    {
        var output = Stop("async");

        HasLocal(output, "before", "1");
        HasLocal(output, "after", "2");
    }
}
