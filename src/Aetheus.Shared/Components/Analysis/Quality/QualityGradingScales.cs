// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Shared.Components.Analysis.Quality;

/// <summary>Fills the A a grading rule leaves out with the settings: the finding of a measure and its A then share one
/// value.</summary>
public static class QualityGradingScales
{
    /// <summary>The step's grading with the A of each measure above at its threshold wherever the rule states no <c>a</c>, read
    /// with the settings of the step alone. An invalid minimum fills nothing: the rule is then refused for its missing
    /// threshold, never graded on a guess.</summary>
    public static PipelineAnalysisGradingDefinition? GradingOf(PipelineStepDefinition step)
    {
        ArgumentNullException.ThrowIfNull(step);
        if (step.AnalysisGrading is not { } grading || !AnalysisQualityThresholds.TryReadMinimumCoverage(step.AnalysisMinimumCoverage, out _))
            return step.AnalysisGrading;
        var level = PipelineQualitySettings.Read(null, step, null).Level;
        return WithMissingA(grading, QualitySettingsMerge.Merge(level is null ? [] : [level]));
    }

    /// <summary>The grading with the A of the coverage, the duplication and the complexity taken from
    /// <paramref name="settings"/> wherever the rule states no <c>a</c>. A limit the rule writes better than that A is brought
    /// back to it, as the settings do between their own limits.</summary>
    public static PipelineAnalysisGradingDefinition WithMissingA(
        PipelineAnalysisGradingDefinition grading, EffectiveQualitySettings settings)
    {
        ArgumentNullException.ThrowIfNull(grading);
        ArgumentNullException.ThrowIfNull(settings);
        return grading with
        {
            Rules = [.. grading.Rules.Select(rule => rule.A is null && ScaleOf(rule.Metric, settings) is { } scale
                ? BroughtBackTo(scale, rule)
                : rule)]
        };
    }

    private static PipelineAnalysisGradeRuleDefinition BroughtBackTo(QualityGradeScale scale, PipelineAnalysisGradeRuleDefinition rule)
    {
        double? Limit(double? value) => value is not { } limit ? null
            : scale.HigherIsBetter ? Math.Min(limit, scale.A) : Math.Max(limit, scale.A);
        return rule with { A = scale.A, B = Limit(rule.B), C = Limit(rule.C), D = Limit(rule.D), E = Limit(rule.E) };
    }

    private static QualityGradeScale? ScaleOf(string? metric, EffectiveQualitySettings settings) => metric?.Trim().ToLowerInvariant() switch
    {
        "coverage.line.percent" => settings.LineCoverage,
        "duplication.percentage" => settings.Duplication,
        "complexity.cyclomatic.maximum" => settings.Complexity,
        _ => null
    };
}
