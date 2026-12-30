// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Analysis;

internal static class AnalysisDefaultPolicyCatalog
{
    private static readonly DateTime CatalogDate = new(2026, 7, 26, 0, 0, 0, DateTimeKind.Utc);

    // The keys of the three rules whose threshold and behavior are quality settings (PLAN-004, QualitySettingsPolicies).
    public const string CoverageLinePolicyKey = "quality.coverage.line";
    public const string DuplicationPolicyKey = "quality.duplication.percentage";
    public const string ComplexityPolicyKey = "quality.complexity.maximum";

    /// <summary>System rules removed for good. A stored override (platform, organization, project) or a pipeline rule under
    /// one of these keys is ignored, no new rule can take the key, and the findings the rule opened are closed at the
    /// next analysis of their project (<see cref="AnalysisFindingResolution.RuleRetired"/>).</summary>
    public static IReadOnlyList<string> RetiredPolicyKeys { get; } =
        ["quality.complexity.average", "quality.complexity.high-methods", "quality.metric.degradation"];

    public static bool IsRetired(string policyKey) =>
        RetiredPolicyKeys.Contains(policyKey, StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<AnalysisPolicy> Policies { get; } =
    [
        Finding(-1, "system.security.new-high.sast", AnalysisCategory.Sast, AnalysisSeverity.High, AnalysisGateBehavior.Warn),
        Finding(-2, "system.security.new-high.secrets", AnalysisCategory.Secrets, AnalysisSeverity.High, AnalysisGateBehavior.Warn),
        Finding(-3, "system.security.new-high.dependencies", AnalysisCategory.Dependencies, AnalysisSeverity.High, AnalysisGateBehavior.Warn),
        Finding(-4, "system.security.new-high.container", AnalysisCategory.Container, AnalysisSeverity.High, AnalysisGateBehavior.Warn),
        Finding(-5, "system.security.new-high.iac", AnalysisCategory.InfrastructureAsCode, AnalysisSeverity.High, AnalysisGateBehavior.Warn),
        Finding(-6, "system.security.new-high.dast", AnalysisCategory.Dast, AnalysisSeverity.High, AnalysisGateBehavior.Warn),
        Finding(-7, "system.quality.new-medium.code", AnalysisCategory.CodeQuality, AnalysisSeverity.Medium, AnalysisGateBehavior.Warn),
        Finding(-8, "system.quality.new-medium.coverage", AnalysisCategory.Coverage, AnalysisSeverity.Medium, AnalysisGateBehavior.Warn),
        Finding(-9, "system.quality.new-medium.duplication", AnalysisCategory.Duplication, AnalysisSeverity.Medium, AnalysisGateBehavior.Warn),
        Finding(-10, "system.quality.new-medium.architecture", AnalysisCategory.Architecture, AnalysisSeverity.Medium, AnalysisGateBehavior.Warn),
        // Serious and critical accessibility findings match the suite blocking threshold.
        Finding(-18, "system.quality.new-high.accessibility", AnalysisCategory.Accessibility, AnalysisSeverity.High, AnalysisGateBehavior.Warn),
        // Every warning of the build is a medium finding (ADR-067).
        Finding(-19, "system.quality.new-medium.build-warnings", AnalysisCategory.BuildWarnings, AnalysisSeverity.Medium, AnalysisGateBehavior.Warn),
        // The one minimum of line coverage (REG-27b, user decision 2026-12-27): 85 % by default, moved by the quality
        // settings as the two maximums below. The A of the measure ends at the same value.
        // It stays Warn: every policy in this catalog warns, because the
        // catalog is the system-wide DEFAULT and a default that blocks would fail projects that never opted into it.
        Metric(-11, CoverageLinePolicyKey, null, "coverage.line.percent",
            AnalysisPolicyOperator.LessThan, AnalysisQualityThresholds.MinimumLineCoverage),
        Metric(-12, DuplicationPolicyKey, null, "duplication.percentage",
            AnalysisPolicyOperator.GreaterThan, AnalysisQualityThresholds.MaximumDuplication),
        // -13 was "quality.complexity.average" (REG-27c, user decision 2026-12-27): an average hides the method to fix, and
        // each method over the maximum is a finding. Its key is retired, its id left unused.
        Metric(-14, ComplexityPolicyKey, null, "complexity.cyclomatic.maximum",
            AnalysisPolicyOperator.GreaterThan, AnalysisQualityThresholds.MaximumComplexity)
        // -16 was "quality.architecture.cycles" (cycles > 0). Recette R1-36 / ADR-056: a dependency cycle is a
        // finding of its own, one per group of cycles with its members, so it warns when it is new through
        // "system.quality.new-medium.architecture" and no longer as a threshold alert on a count. The id is
        // left unused so a stored override of the old rule is never mistaken for another one.
        // -15 ("quality.complexity.high-methods") and -17 ("quality.metric.degradation") compared a measure with the
        // previous analysis. REG-27, user decision 2026-12-27: a measure that got worse never lowers a grade, only the
        // absolute thresholds count. Their keys are retired (RetiredPolicyKeys), their ids left unused as well.
    ];

    private static AnalysisPolicy Finding(
        int id,
        string key,
        AnalysisCategory category,
        AnalysisSeverity severity,
        AnalysisGateBehavior behavior)
    {
        var policy = Base(id, key, behavior);
        policy.Category = category;
        policy.SeverityThreshold = severity;
        policy.NewFindingsOnly = true;
        return policy;
    }

    private static AnalysisPolicy Metric(
        int id,
        string key,
        AnalysisCategory? category,
        string metricKey,
        AnalysisPolicyOperator policyOperator,
        double threshold,
        AnalysisGateBehavior behavior = AnalysisGateBehavior.Warn)
    {
        var policy = Base(id, key, behavior);
        policy.Category = category;
        policy.MetricKey = metricKey;
        policy.Operator = policyOperator;
        policy.Threshold = threshold;
        return policy;
    }

    private static AnalysisPolicy Base(int id, string key, AnalysisGateBehavior behavior) => new()
    {
        Id = id,
        PolicyKey = key,
        Name = key,
        Behavior = behavior,
        Priority = -10_000,
        Enabled = true,
        Version = 1,
        CreatedAt = CatalogDate,
        UpdatedAt = CatalogDate
    };
}
