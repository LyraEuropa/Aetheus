// SPDX-License-Identifier: EUPL-1.2
using System.Text.RegularExpressions;

namespace Aetheus.Front.Tests.Architecture;

/// <summary>
/// The form rule decided in recette R3-6, R3-10 and R3-13, for every form of the front: a required
/// field shows the required mark that LE draws (<c>LyraFormField.Required</c>, or the model's
/// <c>[Required]</c> it follows), never a star written by hand; a field's description sits behind
/// the "?" of <c>LyraFormField.Help</c>, never as text between the label and the control
/// (<c>LyraFormField.Description</c>) or as a muted line under the control; and that "?" is LE's, never
/// a local look-alike (a component named <c>*HelpRow</c>, <c>*HelpIcon</c>... or a question-mark icon
/// drawn by hand in or beside a field).
/// </summary>
public class FormFieldHelpAndRequiredMarkGuardTests
{
    private const string Field =
        @"<LyraFormField\b(?<open>(?:(?:""[^""]*"")|[^>])*)>(?<body>.*?)</LyraFormField>";

    // A line of help text: a small or muted LyraText, a <small>, or an element styled as a hint.
    private const string HintElement =
        @"<(?<tag>LyraText)\b(?:""[^""]*""|[^>""])*?""[^""]*?(?:LyraTextElement\.Small|LyraTextTone\.Muted|lyra-u-text-muted)[^""]*""(?:""[^""]*""|[^>""])*>"
        + @"|<(?<tag>small)\b[^>]*>"
        + @"|<(?<tag>p|span|div)\b[^>]*\bclass=""[^""]*\b(?:form-text|text-muted|hint|help-text|field-description)\b[^""]*""[^>]*>";

    // A local component that imitates the "?" of LyraFormField.Help (ParameterHelpRow, FieldHelpIcon...).
    private const string HelpLookAlikeComponent =
        @"<(?!Lyra)(?<name>[A-Z]\w*Help(?:Row|Icon|Mark|Button|Tooltip|Tip|Badge))\b";

    // The question-mark icon LE draws for Help, when written by hand.
    private const string QuestionIcon = @"<LyraIcon\b[^>]*?\bLyraIconName\.Question\b[^>]*>";

    // An optional tooltip and span around a hand-made icon, so the icon beside a field is found either way.
    private const string IconWrapperOpen = @"(?:<LyraTooltip\b(?:""[^""]*""|[^>""])*>\s*)?(?:<span\b[^>]*>\s*)?";
    private const string IconWrapperClose = @"(?:</LyraIcon>\s*)?(?:</span>\s*)?(?:</LyraTooltip>\s*)?";

    [Fact]
    public void Forms_UseTheOeRequiredMarkAndTheHelpQuestionMark()
    {
        var front = Path.Combine(RepositoryScan.Root, "src", "Aetheus.Front");
        var violations = RepositoryScan.Enumerate(front, "*.razor")
            .SelectMany(file => Scan(File.ReadAllText(file))
                .Select(violation => $"{Path.GetRelativePath(front, file)}:{violation}"))
            .ToList();

        Assert.True(violations.Count == 0,
            "Formulaires (R3-6, R3-10, R3-13) : l'étoile d'un champ obligatoire vient de LE "
            + "(LyraFormField.Required ou le [Required] du modèle), jamais écrite à la main ; le descriptif "
            + "d'un champ va dans LyraFormField.Help (le « ? » du libellé), jamais en texte sous le champ, "
            + "ni dans LyraFormField.Description, ni derrière un « ? » fait main (composant *HelpRow, "
            + "icône Question à côté du champ) :\n  " + string.Join("\n  ", violations));
    }

    /// <summary>
    /// Files that still draw a bare <c>LyraLabel</c> beside a control, with the reason. A filter or toolbar
    /// selector is no form field (no save, so no star and no help). The "form to migrate" entries are
    /// known debt of recette R-30 rule 8: each one must move into an <c>LyraFormField</c> and leave this
    /// list; a new form is never added here.
    /// </summary>
    private static readonly Dictionary<string, string> BareLabelAllowList = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Components/Logs/SystemLogs.razor"] = "filter toolbar",
        ["Components/Servers/ServerDetailSections/DockerRelationsGraph.razor"] = "graph filter",
        ["Components/Shared/AppMetricsView.razor"] = "chart filters",
        ["Components/Pipelines/PipelineLaunchDialog.razor"] = "form to migrate (R-30 rule 8)",
        ["Components/Servers/ServerDetailSections/DockerImagesTab.razor"] = "form to migrate (R-30 rule 8)",
        ["Components/Servers/ServerDetailSections/ServerPortsentrySection.razor"] = "form to migrate (R-30 rule 8)",
        ["Components/Servers/ServerDetailSections/ServerRkhunterSection.razor"] = "form to migrate (R-30 rule 8)",
        ["Components/Settings/AdminSettings.razor"] = "form to migrate (R-30 rule 8)",
    };

    [Fact]
    public void Forms_PutEveryLabelledControlInAnLyraFormField()
    {
        var front = Path.Combine(RepositoryScan.Root, "src", "Aetheus.Front");
        var violations = RepositoryScan.Enumerate(front, "*.razor")
            .Where(file => !BareLabelAllowList.ContainsKey(Path.GetRelativePath(front, file).Replace('\\', '/')))
            .SelectMany(file => ScanBareLabels(File.ReadAllText(file))
                .Select(violation => $"{Path.GetRelativePath(front, file)}:{violation}"))
            .ToList();

        Assert.True(violations.Count == 0,
            "Formulaires (R-30 règle 8) : un contrôle libellé est dans un LyraFormField (étoile Required, « ? » Help), "
            + "jamais un LyraLabel nu à côté de lui :\n  " + string.Join("\n  ", violations));
    }

    [Fact]
    public void BareLabelAllowList_NamesOnlyFilesThatStillHaveABareLabel()
    {
        var front = Path.Combine(RepositoryScan.Root, "src", "Aetheus.Front");
        var stale = BareLabelAllowList.Keys
            .Where(path => !File.Exists(Path.Combine(front, path))
                           || ScanBareLabels(File.ReadAllText(Path.Combine(front, path))).Count == 0)
            .ToList();

        Assert.True(stale.Count == 0, "Entrées de la liste d'exceptions sans LyraLabel nu, à retirer :\n  " + string.Join("\n  ", stale));
    }

    [Theory]
    [InlineData("<LyraStack>\n  <LyraLabel For=\"a\">A</LyraLabel>\n  <LyraTextBox Id=\"a\" />\n</LyraStack>", 2)]
    [InlineData("<LyraFormField Label=\"A\" For=\"a\"><LyraTextBox Id=\"a\" /></LyraFormField>\n<LyraLabel For=\"b\">B</LyraLabel>", 2)]
    public void ScanBareLabels_CatchesALabelOutsideAnLyraFormField(string source, int expectedLine)
    {
        Assert.Equal([$"{expectedLine}: bare LyraLabel beside a control; wrap the control in an LyraFormField (Label, Required, Help)"],
            ScanBareLabels(source));
    }

    [Theory]
    [InlineData("<LyraFormField For=\"a\"><LabelContent><LyraLabel For=\"a\">A</LyraLabel></LabelContent><ChildContent><LyraTextBox Id=\"a\" /></ChildContent></LyraFormField>")]
    [InlineData("@* <LyraLabel For=\"a\">A</LyraLabel> *@\n<LyraFormField Label=\"A\" For=\"a\"><LyraTextBox Id=\"a\" /></LyraFormField>")]
    public void ScanBareLabels_AcceptsAFieldAndAComment(string source)
    {
        Assert.Empty(ScanBareLabels(source));
    }

    /// <summary>The <c>LyraLabel</c> elements of one Razor source that sit outside any <c>LyraFormField</c>.</summary>
    internal static IReadOnlyList<string> ScanBareLabels(string source)
    {
        var code = MaskRazorComments(source);
        var withoutFields = Regex.Replace(code, Field,
            field => Regex.Replace(field.Value, @"[^\r\n]", " "), RegexOptions.Singleline);
        return Regex.Matches(withoutFields, @"<LyraLabel\b")
            .Select(label => $"{LineOf(withoutFields, label.Index)}: bare LyraLabel beside a control; wrap the control in an LyraFormField (Label, Required, Help)")
            .ToList();
    }

    [Theory]
    [InlineData("<LyraFormField Label=\"Nom\" Description=\"Le nom affiché\" For=\"n\"><LyraTextBox Id=\"n\" /></LyraFormField>", "Description")]
    [InlineData("<LyraFormField Label=\"Hôtes\" For=\"h\">\n  <LyraTextArea Id=\"h\" />\n  <LyraText Element=\"LyraTextElement.Small\" Tone=\"LyraTextTone.Muted\">@L[\"HostsHelp\"]</LyraText>\n</LyraFormField>", "help text under the control")]
    [InlineData("<LyraFormField For=\"h\"><LabelContent>Hôtes</LabelContent><ChildContent>\n  <LyraTextBox Id=\"h\" />\n  <small>Un par ligne</small>\n</ChildContent></LyraFormField>", "help text under the control")]
    [InlineData("<LyraFormField Label=\"Canal\" For=\"c\"><LyraTextBox Id=\"c\" /></LyraFormField>\n<LyraText Element=\"LyraTextElement.Small\" Tone=\"LyraTextTone.Muted\" Class=\"lyra-u-text-muted\">@L[\"ChannelHint\"]</LyraText>", "help text right under the field")]
    [InlineData("<LyraFormField Label=\"Nom *\" For=\"n\"><LyraTextBox Id=\"n\" /></LyraFormField>", "hand-written required mark")]
    [InlineData("<LyraLabel For=\"@p.Name\">@($\"{label}{(p.Required ? \" *\" : \"\")}\")</LyraLabel>", "hand-written required mark")]
    [InlineData("<label for=\"n\">Nom <span class=\"req\">*</span></label>", "hand-written required mark")]
    // The local "?" the template parameters used before LyraFormField.Help.
    [InlineData("<ParameterHelpRow Description=\"@help\" DescriptionId=\"@id\">\n  <LyraFormField Label=\"Cible\" For=\"t\"><LyraTextBox Id=\"t\" /></LyraFormField>\n</ParameterHelpRow>", "local help look-alike ParameterHelpRow")]
    [InlineData("<LyraFormField Label=\"Cible\" For=\"t\"><LyraTextBox Id=\"t\" /></LyraFormField><FieldHelpIcon Text=\"@help\" />", "local help look-alike FieldHelpIcon")]
    [InlineData("<LyraFormField For=\"t\"><LabelContent>Cible <LyraTooltip Text=\"@help\"><LyraIcon Name=\"LyraIconName.Question\" /></LyraTooltip></LabelContent><ChildContent><LyraTextBox Id=\"t\" /></ChildContent></LyraFormField>", "hand-made help icon in an LyraFormField")]
    [InlineData("<LyraFormField Label=\"Cible\" For=\"t\"><LyraTextBox Id=\"t\" /></LyraFormField>\n<LyraTooltip Text=\"@help\" Focusable=\"true\">\n  <span role=\"img\" aria-label=\"@help\"><LyraIcon Name=\"LyraIconName.Question\" aria-hidden=\"true\" /></span>\n</LyraTooltip>", "hand-made help icon beside an LyraFormField")]
    [InlineData("<LyraTooltip Text=\"@help\"><LyraIcon Name=\"LyraIconName.Question\" /></LyraTooltip>\n<LyraFormField Label=\"Cible\" For=\"t\"><LyraTextBox Id=\"t\" /></LyraFormField>", "hand-made help icon beside an LyraFormField")]
    public void Scan_CatchesEachKindOfViolation(string source, string expected)
    {
        var violations = Scan(source);

        Assert.Contains(violations, violation => violation.Contains(expected, StringComparison.Ordinal));
    }

    /// <summary>One hint must not swallow the next field: each muted line under a field is reported.</summary>
    [Fact]
    public void Scan_ReportsEveryHintOfAFormWithSeveralFields()
    {
        const string source =
            "<LyraFormField Label=\"@L[\"Type\"]\" For=\"t\"><LyraDropDown Id=\"t\" /></LyraFormField>\n"
            + "<LyraText Element=\"LyraTextElement.Small\" Tone=\"LyraTextTone.Muted\" Class=\"lyra-u-text-muted\">\n"
            + "    @L[\"TypeHint\"]\n</LyraText>\n"
            + "<LyraFormField For=\"u\"><LabelContent>@L[\"Url\"]</LabelContent><ChildContent><LyraTextBox Id=\"u\" /></ChildContent></LyraFormField>\n"
            + "<LyraText Element=\"LyraTextElement.Small\" Tone=\"LyraTextTone.Muted\">@L[\"UrlHint\"]</LyraText>";

        Assert.Equal(["1: help text right under the field; use LyraFormField.Help",
                      "5: help text right under the field; use LyraFormField.Help"], Scan(source));
    }

    [Theory]
    // The rule's own form: Required and Help on the field.
    [InlineData("<LyraFormField Label=\"Nom\" Required=\"true\" Help=\"@L[\"NameHelp\"]\" For=\"n\"><LyraTextBox Id=\"n\" /></LyraFormField>")]
    // A value shown after the control (a domain suffix) is content, not a description.
    [InlineData("<LyraFormField Label=\"Adresse\" For=\"a\"><ChildContent><LyraTextBox Id=\"a\" /></ChildContent><EndContent><LyraText Tone=\"LyraTextTone.Muted\">@domain</LyraText></EndContent></LyraFormField>")]
    // The empty state of a list the field edits sits above its Add button, not under the control.
    [InlineData("<LyraFormField For=\"add\" Help=\"x\"><LabelContent>Fichiers</LabelContent><ChildContent><LyraStack>@if (none) { <LyraText Class=\"lyra-u-text-muted\">Aucun</LyraText> }<LyraButton Id=\"add\" /></LyraStack></ChildContent></LyraFormField>")]
    // The muted title of the next group of fields.
    [InlineData("<LyraFormField Label=\"Tags\" For=\"t\"><LyraTextBox Id=\"t\" /></LyraFormField>\n<LyraText Element=\"LyraTextElement.Strong\" Class=\"lyra-u-text-muted\">@L[\"CiSettings\"]</LyraText>")]
    // A Razor comment and a cron placeholder hold stars that are no required mark.
    [InlineData("@* A comment *@\n<LyraFormField Label=\"Planification\" For=\"s\"><LyraTextBox Id=\"s\" Placeholder=\"0 0 */6 * * *\" /></LyraFormField>")]
    // A help panel of a page is no field help, and a question-mark icon away from any field means "unknown".
    [InlineData("<MailClientSettingsHelp ServerId=\"@id\" />\n<LyraCard><LyraIcon Name=\"LyraIconName.Question\" /><LyraText>@L[\"PatchUnknown\"]</LyraText></LyraCard>")]
    public void Scan_AcceptsTheRuleAndWhatIsNotADescription(string source)
    {
        Assert.Empty(Scan(source));
    }

    /// <summary>The violations of one Razor source, each as "line: what".</summary>
    internal static IReadOnlyList<string> Scan(string source)
    {
        var code = MaskRazorComments(source);
        var violations = new List<string>();

        foreach (Match field in Regex.Matches(code, Field, RegexOptions.Singleline))
        {
            if (Regex.IsMatch(field.Groups["open"].Value, @"\bDescription="))
                violations.Add($"{LineOf(code, field.Index)}: LyraFormField.Description shows the description as text; use Help");

            var body = field.Groups["body"];
            foreach (Match icon in Regex.Matches(body.Value, QuestionIcon, RegexOptions.Singleline))
                violations.Add($"{LineOf(code, body.Index + icon.Index)}: hand-made help icon in an LyraFormField; use LyraFormField.Help");

            foreach (Match hint in Regex.Matches(body.Value, HintElement, RegexOptions.Singleline))
            {
                if (IsHeading(hint.Value)) continue;
                var close = body.Value.IndexOf($"</{hint.Groups["tag"].Value}>", hint.Index, StringComparison.Ordinal);
                if (close < 0) continue;
                var rest = body.Value[(close + hint.Groups["tag"].Value.Length + 3)..];
                if (Regex.IsMatch(rest, @"^\s*(?:</ChildContent>\s*)?$"))
                    violations.Add($"{LineOf(code, body.Index + hint.Index)}: help text under the control of an LyraFormField; use Help");
            }
        }

        foreach (Match after in Regex.Matches(code, @"</LyraFormField>\s*(?:" + HintElement + ")", RegexOptions.Singleline))
            if (!IsHeading(after.Value))
                violations.Add($"{LineOf(code, after.Index)}: help text right under the field; use LyraFormField.Help");

        foreach (Match beside in Regex.Matches(code,
                     @"</LyraFormField>\s*" + IconWrapperOpen + QuestionIcon
                     + "|" + QuestionIcon + @"\s*" + IconWrapperClose + @"<LyraFormField\b", RegexOptions.Singleline))
            violations.Add($"{LineOf(code, beside.Index)}: hand-made help icon beside an LyraFormField; use LyraFormField.Help");

        foreach (Match lookAlike in Regex.Matches(code, HelpLookAlikeComponent))
            violations.Add($"{LineOf(code, lookAlike.Index)}: local help look-alike {lookAlike.Groups["name"].Value}; use LyraFormField.Help");

        foreach (Match star in Regex.Matches(code,
                     @"\bLabel=""[^""]*\*\s*""|>\s*\*\s*<|""\s*\*\s*""|&#42;|&ast;"))
            violations.Add($"{LineOf(code, star.Index)}: hand-written required mark; use LyraFormField.Required or the model's [Required]");

        return violations;
    }

    // A strong muted line under a field opens the next group of the form: a title, not a description.
    private static bool IsHeading(string element) => element.Contains("LyraTextElement.Strong", StringComparison.Ordinal);

    private static string MaskRazorComments(string source) =>
        Regex.Replace(source, @"@\*.*?\*@",
            comment => Regex.Replace(comment.Value, @"[^\r\n]", " "), RegexOptions.Singleline);

    private static int LineOf(string source, int index) => source.AsSpan(0, index).Count('\n') + 1;
}
