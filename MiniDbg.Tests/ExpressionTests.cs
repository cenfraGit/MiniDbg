using MiniDbg.Expressions;
using Xunit;

namespace MiniDbg.Tests;

/// the parser and the arithmetic, tested without a debuggee. only literals are used, so the
/// evaluator never needs a real program behind it.
public class ExpressionTests
{
    static Expr Parse(string text)
    {
        var tree = ExpressionParser.TryParse(text, out var error);
        Assert.True(tree != null, $"'{text}' should parse but: {error}");
        return tree!;
    }

    static object? Run(string text) =>
        new ExpressionEvaluator(null!, _ => null).Evaluate(Parse(text));

    [Fact]
    public void MultiplicationBindsTighterThanAddition()
    {
        var tree = Parse("1 + 2 * 3");
        var plus = Assert.IsType<Binary>(tree);
        Assert.Equal("+", plus.Op);
        Assert.Equal("*", Assert.IsType<Binary>(plus.Right).Op);
    }

    [Fact]
    public void ParenthesesOverridePrecedence() => Assert.Equal(9L, Run("(1 + 2) * 3"));

    [Fact]
    public void ComparisonsBindTighterThanLogicAndAndTighterThanOr()
    {
        var tree = Assert.IsType<Binary>(Parse("a < 1 && b == 2 || c"));
        Assert.Equal("||", tree.Op);
        Assert.Equal("&&", Assert.IsType<Binary>(tree.Left).Op);
    }

    [Theory]
    [InlineData("count", true)]
    [InlineData("person.Home.City", true)]
    [InlineData("numbers[2]", true)]
    [InlineData("grid[1][0].x", true)]
    [InlineData("numbers[i]", false)]
    [InlineData("a + 1", false)]
    [InlineData("numbers.Length", true)]
    [InlineData("5", false)]
    public void OnlyPlainPathsAreFollowedInsteadOfComputed(string text, bool plain) =>
        Assert.Equal(plain, ExpressionParser.IsPlainPath(Parse(text)));

    [Theory]
    [InlineData("")]
    [InlineData("1 +")]
    [InlineData("(1 + 2")]
    [InlineData("a b")]
    [InlineData("1 = 2")]
    [InlineData("\"abc")]
    [InlineData("'ab'")]
    [InlineData("a[1")]
    [InlineData("a.")]
    [InlineData("f(1)")]
    [InlineData("a ? b : c")]
    public void BrokenTextIsRejectedWithAMessage(string text)
    {
        Assert.Null(ExpressionParser.TryParse(text, out var error));
        Assert.False(string.IsNullOrEmpty(error));
    }

    [Theory]
    [InlineData("7 / 2", 3L)]
    [InlineData("-7 / 2", -3L)]
    [InlineData("-7 % 3", -1L)]
    [InlineData("2 + 3 * 4 - 1", 13L)]
    [InlineData("7.0 / 2", 3.5)]
    [InlineData("1 + 0.5", 1.5)]
    [InlineData("9223372036854775807 + 1", long.MinValue)]
    [InlineData("'a' + 1", 98L)]
    public void ArithmeticFollowsCSharp(string text, object expected) => Assert.Equal(expected, Run(text));

    [Theory]
    [InlineData("1 < 2 && 2 < 3", true)]
    [InlineData("1 == 1.0", true)]
    [InlineData("'a' == 97", true)]
    [InlineData("\"b\" > \"a\"", true)]
    [InlineData("\"a\" == \"a\"", true)]
    [InlineData("null == null", true)]
    [InlineData("1 == null", false)]
    [InlineData("!true", false)]
    [InlineData("!(1 > 2)", true)]
    [InlineData("1 != 2", true)]
    public void ComparisonsAndLogic(string text, bool expected) => Assert.Equal(expected, Run(text));

    [Fact]
    public void LogicStopsEarlyLikeCSharp()
    {
        // neither right side would work: one divides by zero, one names something that does not exist
        Assert.Equal(false, Run("false && 1 / 0 == 1"));
        Assert.Equal(true, Run("true || nothing"));
    }

    [Fact]
    public void StringsJoinAndKeepEscapes()
    {
        Assert.Equal("a1", Run("\"a\" + 1"));
        Assert.Equal("say \"hi\"", Run("\"say \\\"hi\\\"\""));
        Assert.Equal(2L, Run("\"hi\".Length"));
        Assert.Equal('i', Run("\"hi\"[1]"));
    }

    [Theory]
    [InlineData("1 / 0", "division by zero")]
    [InlineData("1 % 0", "division by zero")]
    [InlineData("\"a\" * 2", "can not use")]
    [InlineData("1 && true", "true or false")]
    [InlineData("1 == \"a\"", "can not compare")]
    [InlineData("-\"a\"", "can not apply")]
    [InlineData("\"abc\"[9]", "out of range")]
    [InlineData("nothing + 1", "no local, argument or field named nothing")]
    public void BadOperationsSayWhatWentWrong(string text, string message)
    {
        var ex = Assert.Throws<ExpressionEvaluator.EvalException>(() => Run(text));
        Assert.Contains(message, ex.Message);
    }

    [Fact]
    public void DoublesAreShownTheSameOnEveryMachine()
    {
        Assert.Equal("4.5", ExpressionEvaluator.Display(4.5));
        Assert.Equal("True", ExpressionEvaluator.Display(true));
        Assert.Equal("'x'", ExpressionEvaluator.Display('x'));
        Assert.Equal("\"hi\"", ExpressionEvaluator.Display("hi"));
        Assert.Equal("null", ExpressionEvaluator.Display(null));
    }
}
