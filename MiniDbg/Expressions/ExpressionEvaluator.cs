using System.Globalization;
using MiniDbg.Interop;
using MiniDbg.Session;

namespace MiniDbg.Expressions;

/// computes an expression tree against the stopped program. it only reads: no method is
/// ever called in the debuggee, so evaluating can not change what the program does.
///
/// a result is either an ICorDebugValue (a path into the program, which the caller can
/// expand) or a scalar: long, double, bool, char, string or null.
public sealed class ExpressionEvaluator(ValueExplorer explorer, Func<string, ICorDebugValue?> lookup)
{
    public sealed class EvalException(string message) : Exception(message);

    public object? Evaluate(Expr tree) => tree switch
    {
        Literal l => l.Value,
        Name n => lookup(n.Id) ?? throw new EvalException($"no local, argument or field named {n.Id}"),
        Member m => EvaluateMember(m),
        Index i => EvaluateIndex(i),
        Unary u => EvaluateUnary(u),
        Binary b => EvaluateBinary(b),
        _ => throw new EvalException("unsupported expression"),
    };

    /// how a scalar is shown: the same way locals show the same kind of value
    public static string Display(object? value) => value switch
    {
        null => "null",
        bool b => b ? "True" : "False",
        char c => $"'{c}'",
        string s => $"\"{s}\"",
        double d => d.ToString("R", CultureInfo.InvariantCulture),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture)!,
    };

    object? EvaluateMember(Member m)
    {
        var target = Evaluate(m.Target);

        if (target is not ICorDebugValue value)
        {
            if (target is string text && m.Id == "Length") return (long)text.Length;
            throw new EvalException($"{Display(target)} has no member {m.Id}");
        }

        // a real field wins; Length and Count are properties, so they are worked out
        var field = explorer.Resolve(value, m.Id, out var error);
        if (field != null) return field;

        if (m.Id is "Length" or "Count" && explorer.CountOf(value) is { } count) return count;
        if (m.Id == "Length" && explorer.TryScalar(value, out var scalar) && scalar is string s) return (long)s.Length;

        throw new EvalException(error);
    }

    object? EvaluateIndex(Index i)
    {
        var target = Evaluate(i.Target);
        if (Scalar(Evaluate(i.At)) is not long at) throw new EvalException("an index has to be a whole number");

        if (target is ICorDebugValue value)
        {
            if (explorer.TryScalar(value, out var scalar) && scalar is string text) return CharAt(text, at);

            var element = explorer.Resolve(value, $"[{at}]", out var error);
            return element ?? throw new EvalException(error);
        }

        return target is string literal ? CharAt(literal, at) : throw new EvalException("that value can not be indexed");
    }

    static char CharAt(string text, long at) =>
        at >= 0 && at < text.Length ? text[(int)at] : throw new EvalException($"index {at} out of range (length {text.Length})");

    object? EvaluateUnary(Unary u)
    {
        var operand = Scalar(Evaluate(u.Operand));

        return (u.Op, operand) switch
        {
            ("!", bool b) => !b,
            ("-", long n) => unchecked(-n),
            ("-", double d) => -d,
            ("-", char c) => -(long)c,
            _ => throw new EvalException($"can not apply {u.Op} to {Describe(operand)}"),
        };
    }

    object? EvaluateBinary(Binary b)
    {
        // the right side is only looked at when it can change the answer, as in c#
        if (b.Op is "&&" or "||")
        {
            if (Scalar(Evaluate(b.Left)) is not bool left) throw new EvalException($"{b.Op} needs true or false on both sides");
            if (b.Op == "&&" ? !left : left) return left;
            return Scalar(Evaluate(b.Right)) is bool right ? right : throw new EvalException($"{b.Op} needs true or false on both sides");
        }

        var l = Scalar(Evaluate(b.Left));
        var r = Scalar(Evaluate(b.Right));

        switch (b.Op)
        {
            case "==": return AreEqual(l, r);
            case "!=": return !AreEqual(l, r);
            case "<" or ">" or "<=" or ">=":
                var order = Compare(l, r);
                return b.Op switch { "<" => order < 0, ">" => order > 0, "<=" => order <= 0, _ => order >= 0 };
            case "+" when l is string || r is string:
                return Text(l) + Text(r);
            default:
                return Arithmetic(b.Op, l, r);
        }
    }

    /// reads a program value down to a scalar when an operator needs one
    object? Scalar(object? value)
    {
        if (value is not ICorDebugValue debuggee) return value;
        if (explorer.TryScalar(debuggee, out var scalar)) return scalar;
        throw new EvalException($"that is an object ({explorer.Format(debuggee)}): use one of its fields");
    }

    static bool IsNumber(object? v) => v is long or double or char;

    static double AsDouble(object? v) => v switch { long n => n, char c => c, _ => (double)v! };

    static long AsLong(object? v) => v is char c ? c : (long)v!;

    static string Describe(object? v) => v switch
    {
        null => "null", bool => "a bool", string => "a string", char => "a char", long => "a whole number", _ => "a number",
    };

    static string Text(object? v) => v switch { null => "", bool b => b ? "True" : "False", _ => Convert.ToString(v, CultureInfo.InvariantCulture)! };

    static bool AreEqual(object? l, object? r)
    {
        if (l == null || r == null) return l == null && r == null;
        if (IsNumber(l) && IsNumber(r))
            return l is double || r is double ? AsDouble(l) == AsDouble(r) : AsLong(l) == AsLong(r);
        if (l.GetType() == r.GetType()) return l.Equals(r);
        throw new EvalException($"can not compare {Describe(l)} with {Describe(r)}");
    }

    static int Compare(object? l, object? r)
    {
        if (IsNumber(l) && IsNumber(r))
            return l is double || r is double ? AsDouble(l).CompareTo(AsDouble(r)) : AsLong(l).CompareTo(AsLong(r));
        if (l is string a && r is string b) return string.CompareOrdinal(a, b);
        throw new EvalException($"can not order {Describe(l)} and {Describe(r)}");
    }

    static object Arithmetic(string op, object? l, object? r)
    {
        if (!IsNumber(l) || !IsNumber(r)) throw new EvalException($"can not use {op} on {Describe(l)} and {Describe(r)}");

        if (l is double || r is double)
        {
            double x = AsDouble(l), y = AsDouble(r);
            return op switch { "+" => x + y, "-" => x - y, "*" => x * y, "/" => x / y, _ => x % y };
        }

        long a = AsLong(l), b = AsLong(r);
        if (op is "/" or "%" && b == 0) throw new EvalException("division by zero");

        // c# arithmetic wraps on overflow unless told otherwise
        return unchecked(op switch { "+" => a + b, "-" => a - b, "*" => a * b, "/" => a / b, _ => a % b });
    }
}
