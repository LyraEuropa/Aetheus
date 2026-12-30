// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using System.Text.RegularExpressions;

namespace Aetheus.Back.Components.Analysis;

/// <summary>
/// The findings of the methods over the maximum complexity in force (PLAN-004). The agent names the C#, GDScript and Python
/// methods over Aetheus's own maximum: a maximum set higher leaves out those within it. A lower one cannot add the methods
/// the agent does not name: the measure itself then opens the finding (<see cref="AnalysisThresholdFindings"/>). The
/// JavaScript report names every function, so the server applies the maximum either way.
/// </summary>
internal static partial class MethodComplexityFindings
{
    /// <summary>The rule of the agent's complexity steps (ComplexityFindingsPublisher.RuleId).</summary>
    internal const string RuleId = "complexity-method";

    /// <summary>The complexity over which the scanner's methods are findings.</summary>
    internal static double ReportedOver(string scannerKey, double maximum) =>
        string.Equals(scannerKey, "eslint-complexity", StringComparison.OrdinalIgnoreCase)
            ? maximum
            : Math.Max(maximum, AnalysisQualityThresholds.MaximumComplexity);

    /// <summary>The parsed findings without the methods within <paramref name="maximum"/>; the others say that maximum.</summary>
    internal static IReadOnlyList<ParsedAnalysisFinding> Over(IReadOnlyList<ParsedAnalysisFinding> parsed, double maximum) =>
        maximum <= AnalysisQualityThresholds.MaximumComplexity
            ? parsed
            : [.. parsed.Select(finding => Read(finding, maximum)).OfType<ParsedAnalysisFinding>()];

    private static ParsedAnalysisFinding? Read(ParsedAnalysisFinding finding, double maximum)
    {
        if (!string.Equals(finding.RuleId, RuleId, StringComparison.Ordinal)) return finding;
        var match = ComplexityMessage().Match(finding.Message);
        // Another wording says no value to compare: the finding stays rather than disappear on a guess.
        if (!match.Success || !double.TryParse(match.Groups["complexity"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var complexity))
            return finding;
        return complexity <= maximum ? null : finding with
        {
            Message = string.Create(CultureInfo.InvariantCulture, $"{match.Groups["before"].Value}, above the threshold of {maximum}.")
        };
    }

    [GeneratedRegex(@"^(?<before>.+ has a cyclomatic complexity of (?<complexity>\d+)), above the threshold of \d+\.$",
        RegexOptions.CultureInvariant | RegexOptions.Singleline, 1000)]
    private static partial Regex ComplexityMessage();
}
