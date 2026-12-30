using System.Text.RegularExpressions;
using Xunit;

namespace TayOs.Tests;

/// <summary>Pane and shell styles take shape, elevation, type and weight from the design tokens in designs.css.</summary>
[Trait("Category", "Unit")]
public sealed partial class DesignTokenStyleTests
{
    // The printable Today Paper keeps its own newspaper look, and the radar map keeps its data styling.
    private static readonly string[] Excluded = ["today-paper.css", "TodayPaper.razor.css", "WeatherRadarView.razor.css"];

    private static readonly HashSet<string> AllowedWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "0", "none", "inherit", "initial", "unset", "revert", "normal", "50%", "inset", "currentColor", "transparent", "max", "min", "calc", "+", "-"
    };

    [Fact]
    public void PaneAndShellStylesUseDesignTokens()
    {
        var violations = StyleSheets()
            .SelectMany(file => LiteralDeclarations(File.ReadAllText(file))
                .Select(declaration => $"{Path.GetRelativePath(PaneLayoutPage.Repository, file)}: {declaration}"))
            .ToList();

        Assert.True(violations.Count == 0,
            "Use a design token from src/os-web/wwwroot/designs.css instead of a literal value:\n" + string.Join('\n', violations));
    }

    [Theory]
    [InlineData(".a { border-radius: 0.5rem; }", true)]
    [InlineData(".a { border-top-left-radius: 4px; }", true)]
    [InlineData(".a { box-shadow: 0 1px 2px var(--shadow); }", true)]
    [InlineData(".a { font-family: Georgia, serif; }", true)]
    [InlineData(".a { font: 600 1rem/1.5 system-ui; }", true)]
    [InlineData(".a { font-weight: 600; }", true)]
    [InlineData(".a { font-weight: bold; }", true)]
    [InlineData(".a { font-weight: var(--weight-label); }", false)]
    [InlineData(".a { font-weight: normal; }", false)]
    [InlineData(".a { border-radius: var(--radius-small) var(--radius-small) 0 0; }", false)]
    [InlineData(".a { border-radius: 50%; box-shadow: none; }", false)]
    [InlineData(".a { box-shadow: inset 0 0 0 var(--selected-ring-width) currentColor; }", false)]
    [InlineData(".a { font: 1rem/1.5 var(--font-body); font-family: inherit; font-size: 2rem; }", false)]
    [InlineData("/* border-radius: 4px; */ .a:hover { color: red; }", false)]
    public void FlagsLiteralShapeElevationFontAndWeightValues(string css, bool flagged)
        => Assert.Equal(flagged, LiteralDeclarations(css).Any());

    private static IEnumerable<string> StyleSheets()
    {
        var src = Path.Combine(PaneLayoutPage.Repository, "src");
        return new[] { Path.Combine(src, "os-web", "Components"), Path.Combine(src, "TayOs.Panes") }
            .SelectMany(root => Directory.EnumerateFiles(root, "*.css", SearchOption.AllDirectories))
            .Append(Path.Combine(src, "os-web", "wwwroot", "app.css"))
            .Where(file => !Excluded.Contains(Path.GetFileName(file)));
    }

    private static IEnumerable<string> LiteralDeclarations(string css)
    {
        foreach (Match match in Declaration().Matches(Comment().Replace(css, "")))
        {
            var property = match.Groups["property"].Value;
            var value = match.Groups["value"].Value.Replace("!important", "").Trim();
            if (!IsTokenized(property, value))
                yield return $"{property}: {value}";
        }
    }

    private static bool IsTokenized(string property, string value)
    {
        if (property == "font")
            return AllowedWords.Contains(value) || value.EndsWith(')') && value.Contains("var(--font-", StringComparison.Ordinal);

        var remaining = value;
        for (string previous = ""; previous != remaining;)
        {
            previous = remaining;
            remaining = Variable().Replace(remaining, " ");
        }
        return Words().Split(remaining).Where(word => word.Length > 0).All(AllowedWords.Contains);
    }

    [GeneratedRegex(@"/\*.*?\*/", RegexOptions.Singleline)]
    private static partial Regex Comment();

    [GeneratedRegex(@"(?<![\w-])(?<property>border(?:-[a-z]+)*-radius|box-shadow|font-family|font-weight|font)\s*:\s*(?<value>[^;{}]+)")]
    private static partial Regex Declaration();

    [GeneratedRegex(@"var\([^()]*\)")]
    private static partial Regex Variable();

    [GeneratedRegex(@"[\s,/()]+")]
    private static partial Regex Words();
}
