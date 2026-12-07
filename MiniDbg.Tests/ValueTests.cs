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
    public void ListsAndDictionariesShowTheirContents()
    {
        var output = Stop("collections", "print list", "print list[1]", "print list[9]", "print map");

        HasLocal(output, "list", "{System.Collections.Generic.List`1} Count = 3");
        HasLocal(output, "[0]", "10");
        HasLocal(output, "[2]", "30");
        HasLocal(output, "list[1]", "20");
        HasLocal(output, "map", "{System.Collections.Generic.Dictionary`2} Count = 1");
        HasLocal(output, "[\"one\"]", "1");
        Assert.Contains("out of range", output);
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
