// SPDX-License-Identifier: EUPL-1.2
using System.ComponentModel.DataAnnotations;

namespace Aetheus.Shared.Components.Analysis;

/// <summary>What a rule decides in the place of a setting.</summary>
public enum QualityDecidingRuleKind
{
    /// <summary>A rule stored for the platform, the organization or the project: when the finding opens and whether it stops
    /// the delivery. The grade keeps the setting.</summary>
    StoredRule = 0,

    /// <summary>A rule of the pipeline (<c>analysis_rules</c>): the same as a stored rule.</summary>
    PipelineRule = 1,

    /// <summary>A rule of the pipeline's <c>analysis_grading</c>: the grade of its measure. The finding keeps the
    /// setting.</summary>
    GradingRule = 2
}

/// <summary>A deciding rule as a stored grade writes it.</summary>
/// <param name="Rule">The rule, its name empty when it is its key.</param>
/// <param name="Settings">The positions, in the settings of the grade, of those it decides instead of.</param>
public sealed record StoredQualityDecidingRule(QualityDecidingRule Rule, IReadOnlyList<int> Settings);

/// <summary>A rule that decides instead of a setting (PLAN-004).</summary>
public sealed record QualityDecidingRule
{
    public QualityDecidingRuleKind Kind { get; init; }
    [StringLength(200)] public string Key { get; init; } = string.Empty;
    [StringLength(200)] public string Name { get; init; } = string.Empty;

    /// <summary>The level that holds the rule.</summary>
    public AnalysisPolicyScope Scope { get; init; }

    /// <summary>The version of a stored rule; 0 for a rule of the pipeline, which Git versions.</summary>
    public int Version { get; init; }

    /// <summary>False when the rule is turned off: nothing then opens a finding for this measure.</summary>
    public bool Enabled { get; init; } = true;
}
