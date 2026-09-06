namespace MiniDbg.Cli;

/// ansi colouring, centralised so it can be switched off wholesale.
///
/// disabled automatically when output is redirected (which is how the test suite runs)
/// or when NO_COLOR is set, per https://no-color.org.
public static class Theme
{
    // built from the char code rather than an escape literal, so no raw control
    // byte ever ends up sitting in this source file
    static readonly string Esc = ((char)0x1b).ToString();
    static readonly string Reset = Esc + "[0m";

    public static bool Enabled { get; private set; } = Detect();

    static bool Detect()
    {
        if (Environment.GetEnvironmentVariable("NO_COLOR") is { Length: > 0 }) return false;
        if (Console.IsOutputRedirected) return false;
        return true;
    }

    public static void Disable() => Enabled = false;

    static string Wrap(string text, string code) => Enabled ? $"{Esc}[{code}m{text}{Reset}" : text;

    // debugger chrome
    public static string Prefix(string s) => Wrap(s, "36");
    public static string Banner(string s) => Wrap(s, "1;33");
    public static string Error(string s) => Wrap(s, "31");
    public static string Dim(string s) => Wrap(s, "2;37");
    public static string Prompt(string s) => Wrap(s, "1;32");

    // values
    public static string Name(string s) => Wrap(s, "36");
    public static string StringValue(string s) => Wrap(s, "32");
    public static string Number(string s) => Wrap(s, "33");
    public static string Null(string s) => Wrap(s, "2;31");
    public static string TypeName(string s) => Wrap(s, "2;37");

    // source listing
    public static string LineNumber(string s) => Wrap(s, "2;37");
    public static string CurrentLine(string s) => Wrap(s, "1;37");
    public static string Marker(string s) => Wrap(s, "1;33");

    /// colours an already-formatted value by inferring its shape, so callers do not have
    /// to thread type information through every site
    public static string Value(string formatted)
    {
        if (!Enabled) return formatted;
        if (formatted == "null") return Null(formatted);
        if (formatted.StartsWith('"') || formatted.StartsWith('\'')) return StringValue(formatted);
        if (formatted.StartsWith('<')) return TypeName(formatted);
        if (formatted is "True" or "False") return Number(formatted);
        return double.TryParse(formatted, out _) ? Number(formatted) : formatted;
    }
}
