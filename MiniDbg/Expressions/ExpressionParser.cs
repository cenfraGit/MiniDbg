using System.Globalization;
using System.Text;

namespace MiniDbg.Expressions;

// the syntax tree for the expressions `print` understands. this file is the whole front
// end: the evaluator only looks at these records, so a different parser (an antlr one, say)
// only has to produce the same tree.
public abstract record Expr;
public sealed record Literal(object? Value) : Expr;          // long, double, bool, char, string or null
public sealed record Name(string Id) : Expr;
public sealed record Member(Expr Target, string Id) : Expr;
public sealed record Index(Expr Target, Expr At) : Expr;
public sealed record Unary(string Op, Expr Operand) : Expr;
public sealed record Binary(string Op, Expr Left, Expr Right) : Expr;

/// a small hand-written parser for a subset of c# expressions: names, .field, [index],
/// literals, parentheses, ! and unary -, * / %, + -, < > <= >=, == !=, && and ||.
/// no calls, casts, lambdas, assignment or ?:.
public sealed class ExpressionParser
{
    // loosest binding first
    static readonly string[][] Levels =
    [
        ["||"], ["&&"], ["==", "!="], ["<=", ">=", "<", ">"], ["+", "-"], ["*", "/", "%"],
    ];

    readonly string _text;
    int _pos;

    ExpressionParser(string text) => _text = text;

    sealed class SyntaxError(string message) : Exception(message);

    /// null with an error message when the text is not a valid expression
    public static Expr? TryParse(string text, out string error)
    {
        try
        {
            var parser = new ExpressionParser(text);
            var tree = parser.ParseLevel(0);
            parser.SkipSpace();
            if (parser._pos < text.Length) throw parser.Fail($"unexpected '{text[parser._pos]}'");
            error = "";
            return tree;
        }
        catch (SyntaxError ex)
        {
            error = ex.Message;
            return null;
        }
    }

    /// a plain path (name, fields, constant indexes) can be followed in the debuggee and
    /// shown expanded. anything else is computed.
    public static bool IsPlainPath(Expr tree) => tree switch
    {
        Name => true,
        Member m => IsPlainPath(m.Target),
        Index { At: Literal { Value: long } } i => IsPlainPath(i.Target),
        _ => false,
    };

    SyntaxError Fail(string message) => new($"{message} at position {_pos + 1}");

    void SkipSpace()
    {
        while (_pos < _text.Length && char.IsWhiteSpace(_text[_pos])) _pos++;
    }

    char Peek(int ahead = 0) => _pos + ahead < _text.Length ? _text[_pos + ahead] : '\0';

    Expr ParseLevel(int level)
    {
        if (level == Levels.Length) return ParseUnary();

        var left = ParseLevel(level + 1);
        while (true)
        {
            SkipSpace();
            var op = Levels[level].FirstOrDefault(o => string.CompareOrdinal(_text, _pos, o, 0, o.Length) == 0);
            if (op == null) return left;
            _pos += op.Length;
            left = new Binary(op, left, ParseLevel(level + 1));
        }
    }

    Expr ParseUnary()
    {
        SkipSpace();
        if (Peek() == '!' && Peek(1) != '=') { _pos++; return new Unary("!", ParseUnary()); }
        if (Peek() == '-') { _pos++; return new Unary("-", ParseUnary()); }
        return ParsePostfix();
    }

    Expr ParsePostfix()
    {
        var tree = ParsePrimary();
        while (true)
        {
            SkipSpace();
            if (Peek() == '.' && IsIdentStart(Peek(1)))
            {
                _pos++;
                tree = new Member(tree, ReadIdent());
            }
            else if (Peek() == '[')
            {
                _pos++;
                var at = ParseLevel(0);
                SkipSpace();
                if (Peek() != ']') throw Fail("expected ']'");
                _pos++;
                tree = new Index(tree, at);
            }
            else return tree;
        }
    }

    Expr ParsePrimary()
    {
        SkipSpace();
        var c = Peek();

        if (c == '\0') throw Fail("expression ends too soon");

        if (c == '(')
        {
            _pos++;
            var inner = ParseLevel(0);
            SkipSpace();
            if (Peek() != ')') throw Fail("expected ')'");
            _pos++;
            return inner;
        }

        if (char.IsAsciiDigit(c)) return ReadNumber();
        if (c == '"') return new Literal(ReadQuoted('"'));
        if (c == '\'')
        {
            var text = ReadQuoted('\'');
            if (text.Length != 1) throw Fail("a character literal holds exactly one character");
            return new Literal(text[0]);
        }

        if (IsIdentStart(c))
        {
            return ReadIdent() switch
            {
                "true" => new Literal(true),
                "false" => new Literal(false),
                "null" => new Literal(null),
                var id => new Name(id),
            };
        }

        throw Fail($"unexpected '{c}'");
    }

    static bool IsIdentStart(char c) => char.IsLetter(c) || c == '_';

    string ReadIdent()
    {
        var start = _pos;
        while (_pos < _text.Length && (char.IsLetterOrDigit(_text[_pos]) || _text[_pos] == '_')) _pos++;
        return _text[start.._pos];
    }

    Literal ReadNumber()
    {
        var start = _pos;
        while (char.IsAsciiDigit(Peek())) _pos++;
        var isDouble = Peek() == '.' && char.IsAsciiDigit(Peek(1));
        if (isDouble)
        {
            _pos++;
            while (char.IsAsciiDigit(Peek())) _pos++;
        }

        var text = _text[start.._pos];
        if (isDouble) return new Literal(double.Parse(text, CultureInfo.InvariantCulture));
        if (long.TryParse(text, CultureInfo.InvariantCulture, out var n)) return new Literal(n);
        throw Fail($"{text} is too big");
    }

    string ReadQuoted(char quote)
    {
        _pos++;
        var text = new StringBuilder();
        while (true)
        {
            if (_pos >= _text.Length) throw Fail("missing closing quote");
            var c = _text[_pos++];
            if (c == quote) return text.ToString();
            if (c != '\\') { text.Append(c); continue; }

            if (_pos >= _text.Length) throw Fail("missing closing quote");
            var escaped = _text[_pos++];
            text.Append(escaped switch { 'n' => '\n', 't' => '\t', 'r' => '\r', '0' => '\0', _ => escaped });
        }
    }
}
