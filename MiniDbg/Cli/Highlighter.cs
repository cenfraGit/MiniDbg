using Terminal.Gui.Drawing;
using TextMateSharp.Grammars;
using TextMateSharp.Registry;

namespace MiniDbg.Cli;

/// colors c# source with the textmate grammar that ships with terminal.gui. the result is one
/// color per character per line, null meaning the default text color.
static class Highlighter
{
    static readonly Lazy<(Registry Registry, string Scope)> Grammar = new(() =>
    {
        var options = new RegistryOptions(ThemeName.DarkPlus);
        return (new Registry(options), options.GetScopeByExtension(".cs"));
    });

    public static ColorName16?[][] Colorize(string file, string[] lines)
    {
        var result = lines.Select(l => new ColorName16?[l.Length]).ToArray();
        if (!file.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) return result;

        try
        {
            var grammar = Grammar.Value.Registry.LoadGrammar(Grammar.Value.Scope);
            IStateStack? stack = null;
            for (var n = 0; n < lines.Length; n++)
            {
                var tokens = grammar.TokenizeLine(lines[n], stack, TimeSpan.FromMilliseconds(200));
                stack = tokens.RuleStack;
                foreach (var t in tokens.Tokens)
                {
                    var color = ColorFor(t.Scopes);
                    for (var i = t.StartIndex; i < Math.Min(t.EndIndex, lines[n].Length); i++) result[n][i] = color;
                }
            }
        }
        catch
        {
            // highlighting is cosmetic, so plain text is fine if the grammar fails
        }
        return result;
    }

    // the most specific scope is last, so walk backwards
    static ColorName16? ColorFor(List<string> scopes)
    {
        for (var i = scopes.Count - 1; i >= 0; i--)
        {
            var s = scopes[i];
            if (s.StartsWith("comment")) return ColorName16.Green;
            if (s.StartsWith("string")) return ColorName16.BrightRed;
            if (s.StartsWith("constant.numeric")) return ColorName16.BrightGreen;
            if (s.StartsWith("keyword") || s.StartsWith("storage")) return ColorName16.BrightBlue;
            if (s.StartsWith("entity.name.type") || s.StartsWith("support.type")) return ColorName16.BrightCyan;
            if (s.StartsWith("entity.name.function")) return ColorName16.BrightYellow;
        }
        return null;
    }
}
