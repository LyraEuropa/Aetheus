// SPDX-License-Identifier: EUPL-1.2
using System.Text.RegularExpressions;

namespace Aetheus.Front.Tests.Architecture;

/// <summary>
/// The spacing inside a card never rests on a vertical margin of inline text (recette R-25, R-33,
/// STD-CARDSPACE): a span, strong, em or small ignores <c>margin-top</c>/<c>margin-bottom</c>, so a
/// title given <c>lyra-u-mb-sm</c> still touches the table below it. The title is block text
/// (<c>LyraTextElement.Title</c> or <c>Caption</c>, <c>lyra-u-block</c>, a paragraph, a heading) or sits in a
/// gapped <c>LyraStack</c>.
/// </summary>
public sealed class InlineMarginGuardTests
{
    private static readonly Regex CssRule = new(@"(?<sel>[^{}]+)\{(?<body>[^{}]*)\}", RegexOptions.CultureInvariant);

    private static readonly Regex DisplayDeclaration = new(
        @"(?<![\w-])display\s*:\s*(?!inline\s*(?:;|$)|contents)", RegexOptions.CultureInvariant);

    private static readonly Regex ClassName = new(@"\.(?<c>-?[_a-zA-Z][\w-]*)", RegexOptions.CultureInvariant);

    [Fact]
    public void CardContent_NeverAsksAnInlineElementForAVerticalMargin()
    {
        var front = Path.Combine(RepositoryScan.Root, "src", "Aetheus.Front");
        var displayClasses = LoadDisplayClasses(front);
        var files = RepositoryScan.Enumerate(front, "*.razor");
        var violations = files.SelectMany(file =>
            BlockSpacingScanner.ScanInlineMargins(File.ReadAllText(file), displayClasses)
                .Select(v => $"{Path.GetRelativePath(front, file)}:{v.Line}  {v.First} in {v.Parent}")).ToList();

        Assert.True(files.Count >= 300, $"Expected the front to hold many pages, found {files.Count}.");
        Assert.True(violations.Count == 0,
            "An inline text element (span, strong, em, small, LyraText that is not a paragraph) carries an "
            + "lyra-u-mt-*/mb-*/my-* class that does nothing. Make it LyraTextElement.Title or Caption (block text "
            + "since LE 1.9.0), a paragraph "
            + "or an LyraHeading, or put it in an LyraStack with a Gap (STD-CARDSPACE):\n  "
            + string.Join("\n  ", violations));
    }

    [Theory]
    [InlineData("<LyraCard><LyraText Element=\"LyraTextElement.Strong\" Class=\"lyra-u-mb-sm\">t</LyraText><LyraDataGrid/></LyraCard>")]
    [InlineData("<LyraCard><LyraText Class=\"lyra-u-mt-md\">t</LyraText></LyraCard>")]
    [InlineData("<div><strong class=\"lyra-u-mb-sm\">t</strong></div>")]
    [InlineData("<LyraCard><LyraText Element=\"LyraTextElement.Small\" Class=\"lyra-u-text-muted lyra-u-mb-xs\">t</LyraText></LyraCard>")]
    public void Scanner_FlagsInlineTextWithAVerticalMarginInAFlowParent(string markup) =>
        Assert.Single(Scan(markup));

    [Theory]
    [InlineData("<LyraCard><LyraText Element=\"LyraTextElement.Strong\" Class=\"lyra-u-mb-sm lyra-u-block\">t</LyraText></LyraCard>")]
    [InlineData("<LyraCard><LyraText Element=\"LyraTextElement.Paragraph\" Class=\"lyra-u-mb-sm\">t</LyraText></LyraCard>")]
    [InlineData("<LyraCard><LyraText Element=\"LyraTextElement.Title\" Class=\"lyra-u-mb-sm\">t</LyraText></LyraCard>")]
    [InlineData("<LyraCard><LyraText Element=\"LyraTextElement.Caption\" Class=\"lyra-u-mt-sm\">t</LyraText></LyraCard>")]
    [InlineData("<LyraCard><LyraText Truncate=\"true\" Class=\"lyra-u-mb-sm\">t</LyraText></LyraCard>")]
    [InlineData("<LyraCard><LyraHeading Class=\"lyra-u-mb-sm\">t</LyraHeading></LyraCard>")]
    [InlineData("<LyraCard><LyraText Element=\"LyraTextElement.Strong\">t</LyraText></LyraCard>")]
    [InlineData("<LyraCard><LyraText Element=\"LyraTextElement.Strong\" Class=\"lyra-u-ms-sm\">t</LyraText></LyraCard>")]
    [InlineData("<LyraStack><LyraText Element=\"LyraTextElement.Strong\" Class=\"lyra-u-mb-sm\">t</LyraText></LyraStack>")]
    [InlineData("<div class=\"flex-row\"><LyraText Class=\"lyra-u-mb-sm\">t</LyraText></div>")]
    [InlineData("<LyraCard><LyraText Class=\"lyra-u-mb-sm blocky\">t</LyraText></LyraCard>")]
    public void Scanner_AcceptsBlockTextOrAParentThatAlreadyLaysItOut(string markup) =>
        Assert.Empty(Scan(markup, "blocky"));

    private static List<BlockSpacingScanner.Violation> Scan(string markup, params string[] displayClasses) =>
        BlockSpacingScanner.ScanInlineMargins(markup, new HashSet<string>(displayClasses));

    private static HashSet<string> LoadDisplayClasses(string front)
    {
        var classes = new HashSet<string>(StringComparer.Ordinal);
        var sheets = RepositoryScan.Enumerate(Path.Combine(front, "wwwroot", "css"), "*.css")
            .Concat(RepositoryScan.EnumerateOptional(front, "*.razor.css"));
        foreach (var sheet in sheets)
        {
            foreach (Match rule in CssRule.Matches(File.ReadAllText(sheet)))
            {
                if (!DisplayDeclaration.IsMatch(rule.Groups["body"].Value))
                {
                    continue;
                }

                foreach (var selector in rule.Groups["sel"].Value.Split(','))
                {
                    var subject = selector.Trim().Split([' ', '>', '+', '~'], StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
                    foreach (Match name in ClassName.Matches(subject ?? string.Empty))
                    {
                        classes.Add(name.Groups["c"].Value);
                    }
                }
            }
        }

        return classes;
    }
}
