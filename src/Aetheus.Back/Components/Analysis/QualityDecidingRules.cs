// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Analysis;

/// <summary>The rules that decide in the place of a setting, for the value in force to say it.</summary>
internal static class QualityDecidingRules
{
    /// <summary>The rules among <paramref name="policies"/> that took the place of the system rule of a setting: when the
    /// finding opens and whether it stops the delivery.</summary>
    public static IEnumerable<(string SettingKey, QualityDecidingRule Rule)> OfPolicies(
        IEnumerable<ResolvedAnalysisPolicy> policies, EffectiveQualitySettings settings) =>
        from policy in policies
        let system = QualitySettingsPolicies.Find(AnalysisPolicyKey.ForExisting(policy.Policy))
        where system is not null && !system.IsSaidBy(settings, policy)
        let rule = new QualityDecidingRule
        {
            Kind = policy.Scope == AnalysisPolicyScope.Pipeline ? QualityDecidingRuleKind.PipelineRule : QualityDecidingRuleKind.StoredRule,
            Key = AnalysisPolicyKey.ForExisting(policy.Policy),
            Name = policy.Policy.Name,
            Scope = policy.Scope,
            Version = policy.Scope == AnalysisPolicyScope.Pipeline ? 0 : policy.Policy.Version,
            Enabled = policy.Policy.Enabled
        }
        from key in new[] { system.ThresholdKey, system.BlockingKey }
        select (key, rule);

    /// <summary>The grading rules of the pipeline that keep limits of their own, whatever the gate.</summary>
    public static IEnumerable<(string SettingKey, QualityDecidingRule Rule)> OfGrading(
        IEnumerable<PipelineStepDefinition> gates, EffectiveQualitySettings settings) =>
        gates.SelectMany(gate => QualityGradingRules.Deciding(gate, settings)).Select(item => (item.SettingKey, new QualityDecidingRule
        {
            Kind = QualityDecidingRuleKind.GradingRule,
            Key = item.RuleKey,
            Name = item.RuleKey,
            Scope = AnalysisPolicyScope.Pipeline
        }));
}
