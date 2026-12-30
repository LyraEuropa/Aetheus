// SPDX-License-Identifier: EUPL-1.2

using System.Text.RegularExpressions;

namespace Aetheus.Back.Tests.Architecture;

/// <summary>Controls outside tables share the control-height token; guards reject per-call size
/// overrides and literal control heights. Grid actions use their row-specific size.</summary>
public sealed class ControlHeightAuditTests
{
    private const string Token = "var(--aetheus-control-height)";

    /// <summary>
    /// Selectors that name a control rather than a layout box. A block whose selector list touches
    /// one of these may not carry a literal height.
    /// </summary>
    private static readonly string[] ControlSelectors =
    [
        ".lyra-button", ".lyra-badge", ".lyra-text-box", ".lyra-input", ".lyra-combo", ".header-action-btn",
    ];

    /// <summary>
    /// Written exceptions, each with its reason. Anything else must use the token.
    /// </summary>
    private static readonly string[] ExemptSelectors =
    [
        // A row action is governed by the grid row height, not by the page control token.
        ".lyra-data-grid", ".aetheus-grid",
        // The grade letter follows the text line it annotates (lots 7 and 18).
        ".grade-badge",
    ];

    [Fact]
    public void No_Call_Site_Sets_Its_Own_Button_Size()
    {
        var files = FrontRazorFiles();
        Assert.True(files.Count >= 100, $"Only {files.Count} razor files scanned; the guard is not seeing the app.");

        var offenders = files
            .Where(file => file.Text.Contains("Size=\"ButtonSize.", StringComparison.Ordinal))
            .Select(file => file.Name)
            .ToList();

        Assert.True(offenders.Count == 0,
            "A per-call-site ButtonSize is a second control height. Remove it and let "
            + $"{Token} decide: {string.Join(", ", offenders)}");
    }

    [Fact]
    public void No_Control_Selector_Carries_A_Literal_Height()
    {
        var css = File.ReadAllText(Path.Combine(
            RepositoryScan.Root, "src", "Aetheus.Front", "wwwroot", "css", "app.css"));

        var blocks = Regex.Matches(css, @"(?<selector>[^{}]+)\{(?<body>[^{}]*)\}", RegexOptions.Singleline)
            .Select(match => (Selector: match.Groups["selector"].Value, Body: match.Groups["body"].Value))
            .Where(block => ControlSelectors.Any(selector =>
                Regex.IsMatch(block.Selector, Regex.Escape(selector) + @"(?![\w-])")))
            .Where(block => !ExemptSelectors.Any(exempt =>
                block.Selector.Contains(exempt, StringComparison.Ordinal)))
            .ToList();

        Assert.True(blocks.Count >= 5, $"Only {blocks.Count} control blocks found; the scan is not reading app.css.");

        var offenders = blocks
            .Where(block => Regex.IsMatch(block.Body, @"(?<!-)\b(?:min-|max-)?height:\s*[0-9.]+(?:rem|px)"))
            .Select(block => block.Selector.Trim().ReplaceLineEndings(" "))
            .ToList();

        Assert.True(offenders.Count == 0,
            $"These write a control height instead of using {Token}: {string.Join(" | ", offenders)}");
    }

    /// <summary>
    /// The maintained LE controls use the shared token as their height rather than inheriting the
    /// package's larger default geometry.
    /// </summary>
    [Fact]
    public void Lyra_Controls_Use_The_Shared_Height()
    {
        var css = Regex.Replace(File.ReadAllText(Path.Combine(
            RepositoryScan.Root, "src", "Aetheus.Front", "wwwroot", "css", "app.css")), @"/\*.*?\*/", string.Empty, RegexOptions.Singleline);
        string Body(string selector) =>
            string.Join("\n", Regex.Matches(css, @"(?<selector>[^{}]+)\{(?<body>[^{}]*)\}", RegexOptions.Singleline)
                .Where(match => match.Groups["selector"].Value.Split(',').Any(part => part.Trim() == selector))
                .Select(match => match.Groups["body"].Value));

        foreach (var selector in new[] { ".lyra-button", ".lyra-text-box", ".lyra-input", ".lyra-combo" })
        {
            Assert.Contains($"min-height: {Token};", Body(selector), StringComparison.Ordinal);
            Assert.Contains($"height: {Token};", Body(selector), StringComparison.Ordinal);
        }
    }

    private const string PhoneMedia = "@media (max-width: 39.99rem)";

    /// <summary>
    /// The only declarations that may touch the header's height, and only directly inside the phone media block:
    /// they let the header grow with a title that wraps. To remove with the move to LyraEuropa 1.2.0, which does
    /// it itself.
    /// </summary>
    private static readonly HashSet<(string Selector, string Property, string Value)> PhoneHeaderGrowth =
    [
        (".lyra-page-header__frame", "block-size", "auto"),
        (".lyra-page-header__row", "block-size", "auto"),
        (".lyra-page-header__row", "min-block-size", "var(--lyra-page-header-line)"),
        (".lyra-page-header .lyra-page-header__title", "line-height", "1.25"),
    ];

    /// <summary>LE owns fixed page-header geometry; application CSS may size title text but not the
    /// frame, except to expand an opened compact header. On a phone only (max-width: 39.99rem), the header may also
    /// grow with its title, through exactly the declarations of <see cref="PhoneHeaderGrowth"/>: any other value
    /// there, and the same declarations anywhere else, are refused. That exception goes away with the move to
    /// LyraEuropa 1.2.0.</summary>
    [Fact]
    public void The_Page_Header_Frame_Has_One_Height()
    {
        var css = File.ReadAllText(Path.Combine(
            RepositoryScan.Root, "src", "Aetheus.Front", "wwwroot", "css", "app.css"));
        Assert.Contains(StyleRules(css), rule => IsPageHeaderRule(rule.Context, rule.Selector));

        var offenders = PageHeaderOffenders(css);

        Assert.True(offenders.Count == 0,
            "These app.css rules change the page header's fixed geometry: " + string.Join(", ", offenders));
    }

    [Theory]
    // A fixed value on a phone.
    [InlineData("@media (max-width: 39.99rem) { .lyra-page-header__frame { block-size: 4rem; } }")]
    [InlineData("@media (max-width: 39.99rem) { .lyra-page-header__row { height: 48px } }")]
    [InlineData("@media (max-width: 39.99rem) { .lyra-page-header__row { min-block-size: 4rem; } }")]
    [InlineData("@media (max-width: 39.99rem) { .lyra-page-header .lyra-page-header__title { line-height: 3rem; } }")]
    [InlineData("@media (max-width: 39.99rem) { .lyra-page-header__row { block-size: auto; block-size: 3rem; } }")]
    // The allowed declarations outside the phone block.
    [InlineData(".lyra-page-header__row { block-size: auto; }")]
    [InlineData(".lyra-page-header__row { min-block-size: var(--lyra-page-header-line); }")]
    [InlineData(".lyra-page-header .lyra-page-header__title { line-height: 1.25; }")]
    [InlineData("@media (max-width: 40rem) { .lyra-page-header__row { block-size: auto; } }")]
    [InlineData("@media (min-width: 39.99rem) { .lyra-page-header__row { block-size: auto; } }")]
    [InlineData("@media (max-width: 39.99rem) { .other { color: red; } } .lyra-page-header__row { block-size: auto; }")]
    // The allowed values on another part of the header, or on a selector that reaches further.
    [InlineData("@media (max-width: 39.99rem) { .lyra-page-header .lyra-page-header__title { block-size: auto; } }")]
    [InlineData("@media (max-width: 39.99rem) { .lyra-page-header__row, .lyra-page-header__title { block-size: auto; } }")]
    [InlineData("@media (max-width: 39.99rem) { .lyra-page-header__row { & > a { block-size: auto; } } }")]
    public void The_Page_Header_Guard_Refuses(string css) => Assert.NotEmpty(PageHeaderOffenders(css));

    [Theory]
    [InlineData("@media (max-width: 39.99rem) { .lyra-page-header__frame, .lyra-page-header__row { block-size: auto; } }")]
    [InlineData("@media (max-width: 39.99rem) { .a { top: 0 } .lyra-page-header__row { min-block-size: var(--lyra-page-header-line); } }")]
    [InlineData("@media (max-width: 39.99rem) { .lyra-page-header .lyra-page-header__title { font-size: 1.375rem; line-height: 1.25 } }")]
    [InlineData(".lyra-page-header__row:has(> .lyra-page-header__details--open) { block-size: auto; }")]
    public void The_Page_Header_Guard_Accepts(string css) => Assert.Empty(PageHeaderOffenders(css));

    private static List<string> PageHeaderOffenders(string css) =>
        StyleRules(css)
            .Where(rule => IsPageHeaderRule(rule.Context, rule.Selector))
            .Where(rule => !rule.Selector.Contains("lyra-page-header__details--open", StringComparison.Ordinal))
            .SelectMany(rule => rule.Declarations
                .Where(declaration => declaration.Property is "height" or "block-size" or "min-height" or "max-height"
                    or "min-block-size" or "max-block-size" or "line-height")
                .Where(declaration => !(rule.Context is [PhoneMedia]
                    && rule.Selector.Split(',').All(part =>
                        PhoneHeaderGrowth.Contains((part.Trim(), declaration.Property, declaration.Value)))))
                .Select(declaration =>
                    $"{string.Join(" ", rule.Context.Append(rule.Selector))} {{ {declaration.Property}: {declaration.Value} }}"))
            .ToList();

    private static bool IsPageHeaderRule(string[] context, string selector) =>
        context.Append(selector).Any(prelude => Regex.IsMatch(prelude, "lyra-page-header__(frame|title|row)"));

    /// <summary>Reads the CSS by its braces: each block that holds declarations, with the preludes of the blocks
    /// around it (outermost first).</summary>
    private static List<(string[] Context, string Selector, List<(string Property, string Value)> Declarations)> StyleRules(
        string css)
    {
        var rules = new List<(string[], string, List<(string, string)>)>();
        var open = new List<(string Prelude, List<(string, string)> Declarations)>();
        var text = new System.Text.StringBuilder();

        void EndDeclaration()
        {
            var declaration = text.ToString();
            var colon = declaration.IndexOf(':', StringComparison.Ordinal);
            if (open.Count > 0 && colon > 0)
            {
                open[^1].Declarations.Add((declaration[..colon].Trim().ToLowerInvariant(), declaration[(colon + 1)..].Trim()));
            }

            text.Clear();
        }

        // Comments are dropped; a quoted string is one token, so that a brace or a semicolon inside it opens nothing.
        foreach (Match token in Regex.Matches(css,
            @"/\*.*?\*/|""(?:\\.|[^""\\])*""|'(?:\\.|[^'\\])*'|[{};]|[^{};""'/]+|/", RegexOptions.Singleline))
        {
            switch (token.Value)
            {
                case "{":
                    open.Add((Regex.Replace(text.ToString(), @"\s+", " ").Trim(), []));
                    text.Clear();
                    break;
                case "}":
                    EndDeclaration();
                    Assert.NotEmpty(open);
                    var (prelude, declarations) = open[^1];
                    open.RemoveAt(open.Count - 1);
                    if (declarations.Count > 0)
                    {
                        rules.Add((open.Select(block => block.Prelude).ToArray(), prelude, declarations));
                    }

                    break;
                case ";":
                    EndDeclaration();
                    break;
                case var comment when comment.StartsWith("/*", StringComparison.Ordinal):
                    break;
                default:
                    text.Append(token.Value);
                    break;
            }
        }

        Assert.Empty(open);
        return rules;
    }

    private static List<(string Name, string Text)> FrontRazorFiles() =>
        RepositoryScan.Enumerate(Path.Combine(RepositoryScan.Root, "src", "Aetheus.Front"), "*.razor")
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Select(path => (Name: Path.GetFileName(path), Text: File.ReadAllText(path)))
            .ToList();
}
