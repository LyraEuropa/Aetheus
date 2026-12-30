// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Analysis;

/// <summary>A system rule whose threshold and behavior are settings: past the threshold the finding opens, and it stops the
/// delivery when the setting says so.</summary>
internal sealed record QualitySettingsPolicy(string PolicyKey, string ThresholdKey, string BlockingKey)
{
    public double ThresholdOf(EffectiveQualitySettings settings) => settings[ThresholdKey].Value.GetDouble();

    public AnalysisGateBehavior BehaviorOf(EffectiveQualitySettings settings) =>
        settings[BlockingKey].Value.GetBoolean() ? AnalysisGateBehavior.Block : AnalysisGateBehavior.Warn;

    /// <summary>True when the rule in force is the system one, or a pipeline's that repeats what the settings say.</summary>
    public bool IsSaidBy(EffectiveQualitySettings settings, ResolvedAnalysisPolicy resolved)
    {
        var system = AnalysisDefaultPolicyCatalog.Policies.Single(policy => policy.PolicyKey == PolicyKey);
        var rule = resolved.Policy;
        if (rule.Id == system.Id) return true;
        return resolved.Scope == AnalysisPolicyScope.Pipeline
            && (rule.Threshold, rule.Behavior, rule.Enabled) == (ThresholdOf(settings), BehaviorOf(settings), true)
            && (rule.MetricKey, rule.Operator, rule.Category) == (system.MetricKey, system.Operator, system.Category)
            && (rule.ScannerKey, rule.BranchPattern, rule.EnvironmentPattern) == (null, null, null);
    }
}

/// <summary>The system rules of the coverage, the duplication and the complexity, on the settings in force. They keep the
/// identifier of the catalog and never the one of a stored rule: an exception that names a stored rule stays its own.</summary>
internal static class QualitySettingsPolicies
{
    private static readonly QualitySettingsPolicy[] All =
    [
        new(AnalysisDefaultPolicyCatalog.CoverageLinePolicyKey, QualitySettingKeys.LineCoverageMinimum, QualitySettingKeys.LineCoverageBlocking),
        new(AnalysisDefaultPolicyCatalog.DuplicationPolicyKey, QualitySettingKeys.DuplicationMaximum, QualitySettingKeys.DuplicationBlocking),
        new(AnalysisDefaultPolicyCatalog.ComplexityPolicyKey, QualitySettingKeys.ComplexityMaximum, QualitySettingKeys.ComplexityBlocking)
    ];

    public static IReadOnlyList<string> PolicyKeys { get; } = [.. All.Select(policy => policy.PolicyKey)];

    public static QualitySettingsPolicy? Find(string policyKey) =>
        Array.Find(All, policy => string.Equals(policy.PolicyKey, policyKey, StringComparison.OrdinalIgnoreCase));

    /// <summary>The system rule with its values in force, and the most precise level that gives one of them.</summary>
    public static (AnalysisPolicy Policy, AnalysisPolicyScope Scope) Apply(AnalysisPolicy system, EffectiveQualitySettings settings)
    {
        if (Find(system.PolicyKey) is not { } definition) return (system, AnalysisPolicyScope.System);
        var threshold = settings[definition.ThresholdKey];
        var blocking = settings[definition.BlockingKey];
        var origin = blocking.Scope > threshold.Scope ? blocking : threshold;
        if (origin.Scope == AnalysisPolicyScope.System) return (system, AnalysisPolicyScope.System);
        return (new AnalysisPolicy
        {
            Id = system.Id,
            PolicyKey = system.PolicyKey,
            Name = system.Name,
            Category = system.Category,
            MetricKey = system.MetricKey,
            Operator = system.Operator,
            Threshold = definition.ThresholdOf(settings),
            Behavior = definition.BehaviorOf(settings),
            Priority = system.Priority,
            Enabled = true,
            // A pipeline has no version of its own (0): the evidence counts from 1.
            Version = Math.Max(1, origin.Version),
            CreatedAt = system.CreatedAt,
            UpdatedAt = system.UpdatedAt
        }, origin.Scope);
    }
}
