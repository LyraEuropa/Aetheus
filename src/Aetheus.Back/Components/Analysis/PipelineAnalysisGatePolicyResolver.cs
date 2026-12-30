// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Analysis;

internal static class PipelineAnalysisGatePolicyResolver
{
    public static List<ResolvedAnalysisPolicy> Apply(
        IReadOnlyCollection<ResolvedAnalysisPolicy> inherited,
        string pipelineYaml,
        AnalysisCategory reportCategory,
        DateTime now,
        EffectiveQualitySettings settings)
    {
        var definition = YamlParsingHelper.ParseAndValidate(pipelineYaml);
        if (definition is null) return [.. inherited];
        var scope = AnalysisGateScopes.ForCategory(reportCategory);
        var gate = AnalysisGates.Find(YamlParsingHelper.FlattenJobs(definition), scope);
        if (gate is null) return [.. inherited];

        // The recommended preset is the default itself and adds nothing. A rule written in analysis_rules has the last word. A
        // rule on a retired key applies nothing.
        var rules = StrictRules(gate, settings)
            .Concat(MinimumCoverageRule(gate, settings))
            .Concat(gate.AnalysisRules)
            .Where(rule => !AnalysisDefaultPolicyCatalog.IsRetired(rule.Key))
            .GroupBy(rule => rule.Key, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.Last())
            .ToList();
        if (rules.Count == 0) return [.. inherited];

        var resolved = inherited.ToDictionary(
            item => AnalysisPolicyKey.ForExisting(item.Policy),
            StringComparer.OrdinalIgnoreCase);
        var id = int.MinValue;
        foreach (var rule in rules)
        {
            resolved.TryGetValue(rule.Key, out var parent);
            var policy = ApplyRule(parent?.Policy, rule, id++, now);
            resolved[rule.Key] = new ResolvedAnalysisPolicy(
                policy,
                AnalysisPolicyScope.Pipeline,
                false,
                parent is not null,
                parent?.Scope);
        }
        return resolved.Values
            .OrderByDescending(item => item.Policy.Priority)
            .ThenBy(item => AnalysisPolicyKey.ForExisting(item.Policy), StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>The strict preset stops the delivery where the default warns, on the duplication and the complexity, whatever
    /// rule holds their threshold, unless the quality_settings block of the pipeline says that this measure stops nothing. A
    /// low coverage lowers the grade and stops nothing (user decision 2026-12-27).</summary>
    private static IEnumerable<PipelineAnalysisGateRuleDefinition> StrictRules(
        PipelineStepDefinition gate, EffectiveQualitySettings settings) =>
        PipelineQualitySettings.IsStrict(gate)
            ? new[] { AnalysisDefaultPolicyCatalog.DuplicationPolicyKey, AnalysisDefaultPolicyCatalog.ComplexityPolicyKey }
                .Where(key => settings[QualitySettingsPolicies.Find(key)!.BlockingKey].Value.GetBoolean())
                .Select(key => new PipelineAnalysisGateRuleDefinition { Key = key, Behavior = "block" })
            : [];

    /// <summary>The minimum of coverage the gate chose (<c>analysis_minimum_coverage</c>), over a stored rule too, with the
    /// behavior of that rule. None when it left the default, or when the quality_settings block wrote another one.</summary>
    private static IEnumerable<PipelineAnalysisGateRuleDefinition> MinimumCoverageRule(
        PipelineStepDefinition gate, EffectiveQualitySettings settings)
    {
        var minimum = settings[QualitySettingKeys.LineCoverageMinimum];
        if (minimum.Scope == AnalysisPolicyScope.Pipeline
            && AnalysisQualityThresholds.TryReadMinimumCoverage(gate.AnalysisMinimumCoverage, out var chosen)
            && chosen != AnalysisQualityThresholds.MinimumLineCoverage
            && chosen == minimum.Value.GetDouble())
            yield return new() { Key = AnalysisDefaultPolicyCatalog.CoverageLinePolicyKey, Minimum = chosen };
    }

    private static AnalysisPolicy ApplyRule(
        AnalysisPolicy? parent,
        PipelineAnalysisGateRuleDefinition rule,
        int id,
        DateTime now)
    {
        PipelineAnalysisGateRuleValidator.TryParseEnum<AnalysisCategory>(rule.Category, out var category);
        PipelineAnalysisGateRuleValidator.TryParseEnum<AnalysisSeverity>(rule.Severity, out var severity);
        PipelineAnalysisGateRuleValidator.TryParseEnum<AnalysisGateBehavior>(rule.Behavior, out var behavior);
        PipelineAnalysisGateRuleValidator.TryParseEnum<AnalysisPolicyOperator>(rule.Operator, out var policyOperator);
        var policy = parent is null ? new AnalysisPolicy() : Clone(parent);
        policy.Id = id;
        policy.OrganizationId = null;
        policy.ProjectId = null;
        policy.PolicyKey = rule.Key;
        policy.Name = parent?.Name ?? rule.Key;
        policy.Category = category ?? policy.Category;
        policy.ScannerKey = rule.Scanner ?? policy.ScannerKey;
        policy.RuleId = rule.Rule ?? policy.RuleId;
        policy.SeverityThreshold = severity ?? policy.SeverityThreshold;
        policy.NewFindingsOnly = rule.NewFindingsOnly ?? policy.NewFindingsOnly;
        policy.MetricKey = rule.Metric ?? policy.MetricKey;
        ApplyThreshold(policy, rule, policyOperator);
        ApplyPolicyMetadata(policy, parent, rule, behavior, now);
        return policy;
    }

    private static void ApplyThreshold(
        AnalysisPolicy policy,
        PipelineAnalysisGateRuleDefinition rule,
        AnalysisPolicyOperator? policyOperator)
    {
        if (rule.Minimum.HasValue)
        {
            policy.Operator = AnalysisPolicyOperator.LessThan;
            policy.Threshold = rule.Minimum;
        }
        else if (rule.Maximum.HasValue)
        {
            policy.Operator = AnalysisPolicyOperator.GreaterThan;
            policy.Threshold = rule.Maximum;
        }
        else if (policyOperator.HasValue)
        {
            policy.Operator = policyOperator;
            policy.Threshold = rule.Threshold;
        }
    }

    private static void ApplyPolicyMetadata(
        AnalysisPolicy policy,
        AnalysisPolicy? parent,
        PipelineAnalysisGateRuleDefinition rule,
        AnalysisGateBehavior? behavior,
        DateTime now)
    {
        policy.BranchPattern = rule.Branch ?? policy.BranchPattern;
        policy.EnvironmentPattern = rule.Environment ?? policy.EnvironmentPattern;
        policy.Behavior = behavior ?? parent?.Behavior ?? AnalysisGateBehavior.Block;
        policy.Priority = rule.Priority ?? parent?.Priority ?? 100;
        policy.Enabled = rule.Enabled ?? parent?.Enabled ?? true;
        policy.Version = 1;
        policy.CreatedAt = now;
        policy.UpdatedAt = now;
    }

    private static AnalysisPolicy Clone(AnalysisPolicy source) => new()
    {
        PolicyKey = source.PolicyKey,
        Name = source.Name,
        Category = source.Category,
        ScannerKey = source.ScannerKey,
        RuleId = source.RuleId,
        SeverityThreshold = source.SeverityThreshold,
        NewFindingsOnly = source.NewFindingsOnly,
        MetricKey = source.MetricKey,
        Operator = source.Operator,
        Threshold = source.Threshold,
        BranchPattern = source.BranchPattern,
        EnvironmentPattern = source.EnvironmentPattern,
        Behavior = source.Behavior,
        Priority = source.Priority,
        Enabled = source.Enabled
    };
}
