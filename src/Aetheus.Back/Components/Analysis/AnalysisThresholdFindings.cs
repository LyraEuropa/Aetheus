// SPDX-License-Identifier: EUPL-1.2
using System.Security.Cryptography;
using System.Text;
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Analysis;

/// <summary>
/// ADR-056, "every detected problem is a finding": a metric rule the analysis crosses (coverage under its
/// minimum, duplication over its maximum, a measure that got worse than in the previous analysis) produces
/// a finding, the unit to fix, track and decide, instead of an alert with no identity.
///
/// Only aggregate rows (project or language scope) produce one. The analysis receives coverage and
/// duplication per report (one per tool, language and report file), so the finding is per module, the
/// module being the report; a row about one file, one symbol or one dependency edge would flood the list and
/// has no actionable unit here (cycles and complex methods are findings of their own, published by the
/// agent with their members and symbol).
///
/// The finding's identity is the rule, the measure, its scope, language, scanner and module, never the
/// value: it is the same finding from one run to the next while the rule stays crossed, and it is marked
/// fixed when the measure is back inside its threshold, or, for a degradation, no longer worse than the previous
/// one of the same system (<see cref="AnalysisThresholdClosureRepository"/>).
/// </summary>
internal static class AnalysisThresholdFindings
{
    /// <summary>The rule id of every finding born of a crossed metric rule; the policy key follows.</summary>
    public const string RulePrefix = "threshold.metric.";

    public static bool IsThresholdRule(string? ruleId) =>
        ruleId?.StartsWith(RulePrefix, StringComparison.Ordinal) == true;

    /// <summary>True when the crossing of this rule by this metric was decided on: the finding it produced is
    /// accepted, a false positive or mitigated. The rule then neither warns nor blocks for it.</summary>
    public static bool IsDecided(AnalysisReport report, AnalysisPolicy policy, AnalysisMetric metric)
    {
        if (!IsAggregate(metric)) return false;
        var fingerprint = Fingerprint(report, policy, metric);
        return report.Occurrences.Any(occurrence =>
            string.Equals(occurrence.AnalysisFinding.Fingerprint, fingerprint, StringComparison.Ordinal)
            && occurrence.AnalysisFinding.Status.IsDecision());
    }

    internal static bool IsAggregate(AnalysisMetric metric) =>
        metric.FilePath is null
        && metric.Symbol is null
        && (metric.Scope is null
            || string.Equals(metric.Scope, "project", StringComparison.OrdinalIgnoreCase)
            || string.Equals(metric.Scope, "language", StringComparison.OrdinalIgnoreCase));

    /// <summary>True when the scanner that measured this maximum complexity also reports its method as a finding: the crossing
    /// is then that method's finding, never a second one (REG-27c). A method no scanner names (under what it reports, or a
    /// metrics report from elsewhere) leaves the crossing its own finding.</summary>
    /// <param name="maximum">The maximum in force, over which a method is a finding.</param>
    internal static bool IsReportedOnEachMethod(AnalysisReport report, AnalysisPolicy policy, AnalysisMetric metric, double maximum) =>
        policy.Operator is AnalysisPolicyOperator.GreaterThan or AnalysisPolicyOperator.GreaterThanOrEqual
        && string.Equals(metric.Key, "complexity.cyclomatic.maximum", StringComparison.OrdinalIgnoreCase)
        && metric.Value > MethodComplexityFindings.ReportedOver(report.ScannerKey, maximum)
        && MethodComplexityScanners.Contains(report.ScannerKey, StringComparer.OrdinalIgnoreCase);

    /// <summary>The metrics reports published with the findings of their methods: C# (roslyn-complexity), GDScript and
    /// Python (source-complexity), JavaScript and TypeScript (the same eslint-complexity report).</summary>
    private static readonly string[] MethodComplexityScanners = ["roslyn-metrics", "source-metrics", "eslint-complexity"];

    private static string? ModuleOf(AnalysisReport report) => AnalysisMetricIdentity.ModuleOf(report);

    internal static string Fingerprint(AnalysisReport report, AnalysisPolicy policy, AnalysisMetric metric) =>
        Fingerprint(report, policy, metric, ModuleOf(report));

    /// <summary>The other fingerprints a finding of this crossing can be stored under: those it had while the module
    /// kept the separators its agent wrote (N24-2), for the all-backslash form, the form of this report and the
    /// <paramref name="storedModuleForms"/> (a path with mixed separators). Empty when the module has none.</summary>
    internal static IReadOnlyList<string> FormerFingerprints(
        AnalysisReport report, AnalysisPolicy policy, AnalysisMetric metric, IReadOnlyCollection<string> storedModuleForms) =>
        [.. storedModuleForms
            .Prepend(AnalysisMetricIdentity.PublishedModuleOf(report))
            .Prepend(AnalysisMetricIdentity.WithBackslashes(ModuleOf(report)))
            .Select(form => Fingerprint(report, policy, metric, form))
            .Where(former => former != Fingerprint(report, policy, metric))
            .Distinct(StringComparer.Ordinal)];

    private static string Fingerprint(AnalysisReport report, AnalysisPolicy policy, AnalysisMetric metric, string? module) =>
        Hash(string.Join('|',
            "v2",
            "threshold",
            AnalysisPolicyKey.ForExisting(policy).ToLowerInvariant(),
            metric.Key.ToLowerInvariant(),
            (metric.Scope ?? string.Empty).ToLowerInvariant(),
            (metric.Language ?? string.Empty).ToLowerInvariant(),
            report.ScannerKey.ToLowerInvariant(),
            (module ?? string.Empty).ToLowerInvariant()));

    internal static ParsedAnalysisFinding Build(
        AnalysisReport report, AnalysisPolicy policy, AnalysisMetric metric, IReadOnlyCollection<string> storedModuleForms)
    {
        var policyKey = AnalysisPolicyKey.ForExisting(policy);
        var fingerprint = Fingerprint(report, policy, metric);
        var module = ModuleOf(report);
        var where = string.Join(", ", new[] { metric.Language, module }.Where(item => !string.IsNullOrWhiteSpace(item)));
        var scope = where.Length == 0 ? string.Empty : $" ({where})";
        var unit = string.IsNullOrWhiteSpace(metric.Unit) ? string.Empty : $" {metric.Unit}";
        var (verb, reason) = Describe(policy, metric);
        return new ParsedAnalysisFinding
        {
            Fingerprint = fingerprint,
            FormerFingerprints = FormerFingerprints(report, policy, metric, storedModuleForms),
            LocationHash = Hash($"{fingerprint}|{report.ScannerKey}"),
            ToolName = Truncate(metric.ToolName, 200),
            RuleId = Truncate(RulePrefix + policyKey, 300),
            Category = report.Category,
            Severity = AnalysisSeverity.Medium,
            Confidence = AnalysisConfidence.High,
            Title = Truncate($"{metric.Key}{scope} {verb}", 500),
            Message = Truncate(
                $"{metric.Key}{scope} is {Format(metric.Value)}{unit}: {reason} (rule {policyKey}).", 4000),
            Symbol = Truncate(module ?? metric.Key, 500)
        };
    }

    private static (string Verb, string Reason) Describe(AnalysisPolicy policy, AnalysisMetric metric)
    {
        var threshold = policy.Threshold.HasValue ? Format(policy.Threshold.Value) : "-";
        return policy.Operator switch
        {
            AnalysisPolicyOperator.Degraded => ("got worse than in the previous analysis",
                $"it was {(metric.BaselineValue.HasValue ? Format(metric.BaselineValue.Value) : "-")} in the previous analysis"),
            AnalysisPolicyOperator.LessThan or AnalysisPolicyOperator.LessThanOrEqual =>
                ("is below its threshold", $"the threshold is {threshold}"),
            AnalysisPolicyOperator.GreaterThan or AnalysisPolicyOperator.GreaterThanOrEqual =>
                ("is above its threshold", $"the threshold is {threshold}"),
            _ => ("breaks its rule", $"the rule expects {threshold}")
        };
    }

    private static string Format(double value) => AnalysisMetricPrecision.Format(value);

    private static string Truncate(string value, int maximum) => value.Length <= maximum ? value : value[..maximum];

    private static string Hash(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
