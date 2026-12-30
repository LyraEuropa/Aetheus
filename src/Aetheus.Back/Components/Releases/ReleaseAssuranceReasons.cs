// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using System.Text.RegularExpressions;

namespace Aetheus.Back.Components.Releases;

/// <summary>
/// R-24: what lowered the letter of a candidate's sealed verdict, read from the output variables its run published
/// (the same variables the seal graded from): the flaky tests of each suite (<c>UNIT_TEST_FLAKY_TESTS</c>,
/// <c>QA_CURRENT_INTEGRATION_FLAKY_TESTS</c>, ...), the required tests that did not pass
/// (<c>CANDIDATE_BLOCKING_TESTS</c>, <c>name=Status</c> separated by commas), the cap of a candidate a part of which did
/// not run (<c>CANDIDATE_GRADE_CAP</c>, <c>CANDIDATE_GRADE_CAP_REASON</c>) and the grades of the Quality and Security
/// gates. A letter below A, or a refusal, that none of these explains still gets one reason saying the
/// detail was not recorded, so a grade below A is never stored without a reason.
/// </summary>
internal static partial class ReleaseAssuranceReasons
{
    private const string FlakySuffix = "_FLAKY_TESTS";
    private const int MaxDetailLength = 2000;

    // The suite names the sealed contract uses, by the prefix of their flaky-tests variable: exactly the five
    // variables the pipelines publish (aetheus-ci.yaml, aetheus-qa.yaml, carried by the nightly reuse step). The
    // other suites of the contract (analyzers, previous smoke, agent compatibility, performance) publish none.
    private static readonly Dictionary<string, string> SuiteByPrefix = new(StringComparer.OrdinalIgnoreCase)
    {
        ["UNIT_TEST"] = "unit",
        ["QA_CURRENT_INTEGRATION"] = "currentIntegration",
        ["QA_CURRENT_E2E"] = "currentE2E",
        ["QA_PREVIOUS_INTEGRATION"] = "previousIntegration",
        ["QA_PREVIOUS_E2E"] = "previousE2E"
    };

    [GeneratedRegex("^\\+([1-9][0-9]*) more\\z")]
    private static partial Regex MoreTail();

    internal static IReadOnlyList<AnalysisGradeReasonDto> From(
        IReadOnlyDictionary<string, string> variables, AnalysisGrade? grade, bool? deployable)
    {
        ArgumentNullException.ThrowIfNull(variables);
        var lowered = deployable == false || (grade is { } letter && letter != AnalysisGrade.A);
        if (!lowered) return [];

        var reasons = new List<AnalysisGradeReasonDto>();
        foreach (var (name, value) in variables.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            if (!name.EndsWith(FlakySuffix, StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(value)) continue;
            var prefix = name[..^FlakySuffix.Length];
            reasons.Add(new AnalysisGradeReasonDto
            {
                Kind = AnalysisGradeReasonKind.FlakyTests,
                Subject = SuiteByPrefix.GetValueOrDefault(prefix, prefix.ToLowerInvariant()),
                Detail = Truncate(value.Trim()),
                Count = CountTests(value)
            });
        }

        var failedTests = Split(variables.GetValueOrDefault("CANDIDATE_BLOCKING_TESTS"))
            .Select(entry => FailedTests(variables, entry)).ToList();
        reasons.AddRange(failedTests);

        if (Cap(variables) is { } cap) reasons.Add(cap);

        foreach (var (analysis, variable) in new[] { ("quality", "ANALYSIS_QUALITY_GRADE"), ("security", "ANALYSIS_SECURITY_GRADE") })
            if (Enum.TryParse<AnalysisGrade>(variables.GetValueOrDefault(variable), ignoreCase: true, out var analysisGrade)
                && analysisGrade != AnalysisGrade.A)
                reasons.Add(new AnalysisGradeReasonDto { Kind = AnalysisGradeReasonKind.AnalysisGrade, Subject = analysis, Grade = analysisGrade });

        if (deployable == false && failedTests.Count == 0)
            reasons.Add(new AnalysisGradeReasonDto { Kind = AnalysisGradeReasonKind.NotDeployable });
        if (reasons.Count == 0)
            reasons.Add(new AnalysisGradeReasonDto { Kind = AnalysisGradeReasonKind.SealWithoutDetail });
        return reasons;
    }

    /// <summary>One entry of the blocking tests, "suite=status".</summary>
    private static AnalysisGradeReasonDto FailedTests(IReadOnlyDictionary<string, string> variables, string entry)
    {
        var separator = entry.LastIndexOf('=');
        var suite = separator > 0 ? entry[..separator] : entry;
        return new AnalysisGradeReasonDto
        {
            Kind = AnalysisGradeReasonKind.FailedTests,
            Subject = Truncate(suite, 200),
            // PIPE-28: the failing tests by name when their suite published them, else the status the seal wrote.
            Detail = FailedTestNames(variables, suite) ?? (separator > 0 ? Truncate(entry[(separator + 1)..], 200) : null)
        };
    }

    private static string? FailedTestNames(IReadOnlyDictionary<string, string> variables, string suite) =>
        PipelineControlVerdict.TestGateStatusVariables.ContainsKey(suite)
        && variables.GetValueOrDefault(PipelineControlVerdict.FailedTestsVariable(suite))?.Trim() is { Length: > 0 } names
            ? Truncate(names)
            : null;

    /// <summary>The cap of a candidate a part of which did not run; null without a cap or without its reason.</summary>
    private static AnalysisGradeReasonDto? Cap(IReadOnlyDictionary<string, string> variables) =>
        Enum.TryParse<AnalysisGrade>(variables.GetValueOrDefault("CANDIDATE_GRADE_CAP"), ignoreCase: true, out var cap)
        && variables.GetValueOrDefault("CANDIDATE_GRADE_CAP_REASON")?.Trim() is { Length: > 0 } reason
            ? new AnalysisGradeReasonDto { Kind = AnalysisGradeReasonKind.GradeCapped, Grade = cap, Detail = Truncate(reason) }
            : null;

    private static IEnumerable<string> Split(string? list) =>
        (list ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string Truncate(string text, int max = MaxDetailLength) => text.Length <= max ? text : text[..max];

    /// <summary>The flaky tests a one-line list names: its entries, a "+N more" tail counting N more.</summary>
    private static int CountTests(string list)
    {
        var count = 0L;
        foreach (var entry in list.Split(", ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var tail = MoreTail().Match(entry);
            count += tail.Success && long.TryParse(tail.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var more)
                ? more
                : 1;
        }
        return (int)Math.Min(int.MaxValue, count);
    }
}
