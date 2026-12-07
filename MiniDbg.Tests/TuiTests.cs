using Xunit;
using MiniDbg.Cli;

namespace MiniDbg.Tests;

public class TuiTests
{
    [Theory]
    [InlineData(@"C:\src\app\Program.cs", "Program.cs", true)]
    [InlineData(@"C:\src\app\Program.cs", "program.CS", true)]
    [InlineData(@"C:\src\app\Program.cs", "app/Program.cs", true)]
    [InlineData(@"C:\src\app\Program.cs", @"C:\src\app\Program.cs", true)]
    // a longer file name ending in the same text is a different file
    [InlineData(@"C:\src\app\MyProgram.cs", "Program.cs", false)]
    [InlineData(@"C:\src\app\Program.cs", "other/Program.cs", false)]
    public void SameFile_matches_what_users_type_against_full_paths(string full, string spec, bool expected)
    {
        Assert.Equal(expected, Tui.SameFile(full, spec));
    }

    [Fact]
    public void ShortNames_drops_the_folder_every_file_shares()
    {
        Assert.Equal(["Program.cs"], Tui.ShortNames([@"C:\src\app\Program.cs"]));
        Assert.Equal(
            ["Program.cs", @"Models\Item.cs", "Shop.cs"],
            Tui.ShortNames([@"C:\src\app\Program.cs", @"C:\src\app\Models\Item.cs", @"C:\src\app\Shop.cs"]));
        // a shared prefix that is not a whole folder must not be cut mid-name
        Assert.Equal(
            [@"app\A.cs", @"app2\B.cs"],
            Tui.ShortNames([@"C:\src\app\A.cs", @"C:\src\app2\B.cs"]));
        Assert.Empty(Tui.ShortNames([]));
    }

    [Fact]
    public void Filter_needs_every_word_in_any_order_and_ignores_case()
    {
        string[] names = ["Program.cs", @"Models\Item.cs", "Shop.cs"];

        Assert.Equal([0, 1, 2], Tui.Filter(names, ""));
        Assert.Equal([1], Tui.Filter(names, "item"));
        Assert.Equal([1], Tui.Filter(names, "cs models"));
        Assert.Equal([0, 2], Tui.Filter(names, "p"));
        Assert.Empty(Tui.Filter(names, "item shop"));
    }

    [Theory]
    [InlineData(0, "0 B")]
    [InlineData(1536, "1.5 KB")]
    [InlineData(10L * 1024 * 1024, "10.0 MB")]
    public void Bytes_picks_a_readable_unit(long bytes, string expected)
    {
        Assert.Equal(expected, Renderer.Bytes(bytes));
    }

    [Fact]
    public void StateText_names_the_flags_it_knows()
    {
        Assert.Equal("", Renderer.StateText(0));
        Assert.Equal("background, threadpool", Renderer.StateText(0x104));
        Assert.Equal("background", Renderer.StateText(0x84));
    }

    [Fact]
    public void PaneWriter_emits_whole_lines_only()
    {
        var lines = new List<string>();
        var writer = new PaneWriter(lines.Add);

        writer.Write("first\r\nsec");
        Assert.Equal(["first"], lines);

        writer.WriteLine("ond");
        writer.WriteLine();
        Assert.Equal(["first", "second", ""], lines);
    }
}

public class HighlighterTests
{
    [Fact]
    public void ColorsKeywordsStringsAndCommentsAndKeepsMultiLineComments()
    {
        string[] lines = ["int x = 5; // hi", "var s = \"a\";", "/* one", "two */ return;"];
        var colors = Cli.Highlighter.Colorize("a.cs", lines);

        Assert.NotNull(colors[0][0]);                 // int
        Assert.NotNull(colors[0][8]);                 // 5
        Assert.NotNull(colors[0][12]);                // comment
        Assert.NotNull(colors[1][9]);                 // string
        Assert.Null(colors[0][5]);                    // plain identifier area (the = sign)
        Assert.NotNull(colors[3][1]);                 // inside a comment that began on an earlier line
        Assert.All(Cli.Highlighter.Colorize("a.txt", lines)[0], c => Assert.Null(c));
    }
}
