// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Shared.Components.Analysis;

/// <summary>The copies of the rule of a quality gate policy (<see cref="IAnalysisPolicyRules"/>), written once: every
/// property as it is, nothing normalized (the callers that clean a value, the back-end validator and the editor's
/// request, still do it themselves).</summary>
public static class AnalysisPolicyRules
{
    /// <summary>Writes every rule property of <paramref name="source"/> into <paramref name="target"/>.</summary>
    public static void CopyRulesTo(this IAnalysisPolicyRules source, IAnalysisPolicyRulesTarget target)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);
        target.PolicyKey = source.PolicyKey;
        target.Name = source.Name;
        target.Category = source.Category;
        target.ScannerKey = source.ScannerKey;
        target.RuleId = source.RuleId;
        target.SeverityThreshold = source.SeverityThreshold;
        target.NewFindingsOnly = source.NewFindingsOnly;
        target.MetricKey = source.MetricKey;
        target.Operator = source.Operator;
        target.Threshold = source.Threshold;
        target.BranchPattern = source.BranchPattern;
        target.EnvironmentPattern = source.EnvironmentPattern;
        target.Behavior = source.Behavior;
        target.Priority = source.Priority;
        target.Enabled = source.Enabled;
    }

    /// <summary>The request that writes the rule of <paramref name="source"/> as it is.</summary>
    public static UpsertAnalysisPolicyRequest ToUpsertRequest(this IAnalysisPolicyRules source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return new UpsertAnalysisPolicyRequest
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
}
