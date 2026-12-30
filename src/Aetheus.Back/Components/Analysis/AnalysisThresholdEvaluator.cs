// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Analysis;

/// <summary>What a report's aggregate metrics make of the effective metric rules: the findings the crossed
/// rules produce, and the rules that are not crossed. A rule not crossed closes its finding only once
/// <see cref="AnalysisThresholdClosureRepository"/> has read what else is stored about it. A crossing in
/// <see cref="ReportedOnEachMethod"/> has the findings of its methods and needs none of its own.</summary>
internal sealed record AnalysisThresholdOutcome(
    IReadOnlyList<ParsedAnalysisFinding> Crossed,
    IReadOnlyList<AnalysisUncrossedRule> Uncrossed,
    IReadOnlyList<ParsedAnalysisFinding> ReportedOnEachMethod)
{
    public IReadOnlyList<string> NoLongerCrossed { get; } =
        [.. Uncrossed.SelectMany(rule => rule.Fingerprints).Distinct(StringComparer.Ordinal)];
}

/// <summary>
/// ADR-056: reads a report's aggregate metrics against the metric rules in force (the same ones the gate
/// counts, through <see cref="AnalysisPolicyEngine"/>) and turns the crossed ones into findings built by
/// <see cref="AnalysisThresholdFindings"/>. Kept apart from <see cref="AnalysisThresholdFindings"/> because
/// the policy engine reads that type to know which findings and crossings were decided on, so the two must
/// not depend on each other.
/// </summary>
internal static class AnalysisThresholdEvaluator
{
    public static AnalysisThresholdOutcome Evaluate(
        AnalysisReport report,
        AnalysisRunContext context,
        IReadOnlyList<ResolvedAnalysisPolicy> policies,
        IReadOnlyCollection<string>? storedModuleForms = null)
    {
        var forms = storedModuleForms ?? [];
        var maximumComplexity = context.Quality.Settings.Complexity.A;
        var crossed = new List<ParsedAnalysisFinding>();
        var uncrossed = new List<AnalysisUncrossedRule>();
        var onEachMethod = new List<ParsedAnalysisFinding>();
        foreach (var metric in report.Metrics.Where(AnalysisThresholdFindings.IsAggregate))
            foreach (var (policy, isCrossed) in AnalysisPolicyEngine.MetricRuleStates(
                policies, metric, report, context.BranchName, context.EnvironmentName))
            {
                if (isCrossed)
                    (AnalysisThresholdFindings.IsReportedOnEachMethod(report, policy.Policy, metric, maximumComplexity) ? onEachMethod : crossed)
                        .Add(AnalysisThresholdFindings.Build(report, policy.Policy, metric, forms));
                else uncrossed.Add(new AnalysisUncrossedRule(
                    [AnalysisThresholdFindings.Fingerprint(report, policy.Policy, metric),
                        .. AnalysisThresholdFindings.FormerFingerprints(report, policy.Policy, metric, forms)],
                    policy.Policy.Operator,
                    metric));
            }
        // A rule crossed by one row of the report is not closed by another row of the same identity.
        var crossedIdentities = crossed.Select(finding => finding.Fingerprint).ToHashSet(StringComparer.Ordinal);
        return new AnalysisThresholdOutcome(
            crossed, [.. uncrossed.Where(rule => !crossedIdentities.Contains(rule.Fingerprints[0]))], onEachMethod);
    }
}
