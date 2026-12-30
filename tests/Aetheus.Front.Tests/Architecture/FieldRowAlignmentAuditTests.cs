// SPDX-License-Identifier: EUPL-1.2
using System.Text.RegularExpressions;

namespace Aetheus.Front.Tests.Architecture;

/// <summary>ORG25-8: LyraFormField keeps a line under its control for the error, so what stands beside a field in a row
/// aligned on its end needs that line too, else it sits lower than the field it goes with. One stylesheet rule says so for
/// every page, whatever the neighbour is. The pixels themselves are measured in a browser (layout checker); here, the rule
/// stays general and every field of such a row stays a labelled field.</summary>
public sealed class FieldRowAlignmentAuditTests
{
    private static readonly string FrontRoot = Path.Combine(RepositoryScan.Root, "src", "Aetheus.Front");

    private const string EndAlignedRowWithAField =
        ":is(.lyra-row--align-end, .lyra-stack--horizontal.lyra-stack--align-end):has(> .lyra-form-field, > * > .lyra-form-field)";

    private static readonly Regex AlignedRow = new(
        @"<(LyraRow|LyraStack)\b(?:[^>""]|""[^""]*"")*?Align=""LyraAlignment\.(End|Start)""(?:[^>""]|""[^""]*"")*>", RegexOptions.Compiled);

    /// <summary>What a row of fields may hold beside them without needing its end: what the stylesheet puts on the controls.</summary>
    private static readonly Regex NeighbourOfItsOwn = new(@"<(?!LyraColumn\b|LyraSwitch\b|LyraCheckBox\b)[A-Za-z]\w*", RegexOptions.Compiled);

    private static readonly Regex Comment = new(@"@\*.*?\*@", RegexOptions.Compiled | RegexOptions.Singleline);

    private static readonly Regex Field = new(@"<LyraFormField\b.*?</LyraFormField>", RegexOptions.Compiled | RegexOptions.Singleline);

    private static readonly Regex BareControl = new(
        @"<(LyraDropDown|LyraTextBox|LyraNumeric|LyraPassword|LyraAutocomplete|LyraMultiSelect|LyraDatePicker|LyraDateTimePicker|LyraTextArea|LyraSelectBar)\b",
        RegexOptions.Compiled);

    [Fact]
    public void WhateverStandsBesideAFieldInAnEndAlignedRow_KeepsTheErrorLine()
    {
        var css = File.ReadAllText(Path.Combine(FrontRoot, "wwwroot", "css", "app.css"));

        // No component is named: the exception list of the first version let a text and a bare drop-down through.
        Assert.Matches(Regex.Escape(EndAlignedRowWithAField + " > :not(.lyra-form-field, :has(.lyra-form-field)) {")
            + @"\s*margin-block-end: 1\.125rem;\s*\}", css);
    }

    [Fact]
    public void ASwitchOrACheckBoxOfAStartAlignedRow_StandsOnTheControls()
    {
        var css = File.ReadAllText(Path.Combine(FrontRoot, "wwwroot", "css", "app.css"));

        const string row = ".lyra-row--align-start:has(> .lyra-form-field, > * > .lyra-form-field)";
        // Directly in the row, or alone in a column of it.
        foreach (var neighbour in new[] { " > :is(.lyra-switch, .lyra-checkbox-label) {", " > .lyra-column > :is(.lyra-switch, .lyra-checkbox-label):only-child {" })
        {
            Assert.Matches(Regex.Escape(row + neighbour)
                + @"\s*margin-block-start: calc\(1\.3 \* var\(--lyra-font-size-label\) \+ var\(--lyra-field-gap\)\);\s*min-block-size: var\(--lyra-control-height\);\s*\}", css);
        }
    }

    /// <summary>In a row aligned on its end, a message of two lines lifts its own field off the line of the others. Only a
    /// neighbour that needs the end (a button, a text) justifies it.</summary>
    [Fact]
    public void ARowMadeOnlyOfFields_IsNotAlignedOnItsEnd()
    {
        var offenders = new List<string>();
        foreach (var (file, alignment, row) in RowsWithFields())
        {
            if (alignment == "End" && !NeighbourOfItsOwn.IsMatch(Field.Replace(Comment.Replace(row, string.Empty), string.Empty)))
                offenders.Add($"{file}: a row made only of fields is aligned on its end");
        }

        Assert.True(offenders.Count == 0, string.Join("\n", offenders));
    }

    [Fact]
    public void EveryControlOfAnAlignedRowWithFields_IsALabelledField()
    {
        var rows = 0;
        var offenders = new List<string>();
        foreach (var (file, _, row) in RowsWithFields())
        {
            rows++;
            offenders.AddRange(BareControl.Matches(Field.Replace(row, string.Empty))
                .Select(control => $"{file}: <{control.Groups[1].Value}> without its LyraFormField"));
        }

        Assert.True(rows >= 12, $"Only {rows} aligned rows with a field found: the scan no longer reads the markup.");
        Assert.True(offenders.Count == 0, string.Join("\n", offenders));
    }

    /// <summary>Every row or stack aligned on its start or its end that holds a field: its file, its alignment, its content.</summary>
    private static IEnumerable<(string File, string Alignment, string Row)> RowsWithFields()
    {
        foreach (var file in RepositoryScan.Enumerate(FrontRoot, "*.razor"))
        {
            var source = File.ReadAllText(file);
            foreach (Match open in AlignedRow.Matches(source))
            {
                var row = Body(source, open);
                if (row.Contains("<LyraFormField", StringComparison.Ordinal))
                    yield return (Path.GetFileName(file), open.Groups[2].Value, row);
            }
        }
    }

    /// <summary>What an element holds, up to its own closing tag.</summary>
    private static string Body(string source, Match open)
    {
        var name = open.Groups[1].Value;
        var start = open.Index + open.Length;
        var depth = 1;
        foreach (Match tag in Regex.Matches(source[start..], $@"<(/?){name}\b(?:[^>""]|""[^""]*"")*?(/?)>"))
        {
            if (tag.Groups[2].Length > 0) continue;
            depth += tag.Groups[1].Length > 0 ? -1 : 1;
            if (depth == 0) return source.Substring(start, tag.Index);
        }

        throw new InvalidOperationException($"Unterminated {name}.");
    }
}
