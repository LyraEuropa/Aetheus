// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Analysis;

/// <summary>Names, for a grading rule, the pipeline step that publishes the evidence the rule reads, so a required
/// measure nobody observed can say which step did not produce it (recette R-73, R-74). Read from the pipeline
/// definition, not from the run: a step a condition skipped has no task, and it is exactly the one to name.</summary>
internal static class AnalysisGradeProducerSteps
{
    private const int MaxNamed = 3;

    /// <summary>The name of the step or steps of the pipeline that publish reports of the category the rule is bound to;
    /// null when the rule has no category (it reads every report of its scope) or the pipeline holds no such step.</summary>
    public static string? Find(
        IEnumerable<PipelineStageDefinition> stages,
        PipelineAnalysisGradeRuleDefinition rule)
    {
        var names = Producers(stages, rule)
            .Select(producer => producer.Step.Name)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.Ordinal)
            .Take(MaxNamed)
            .ToList();
        return names.Count == 0 ? null : string.Join(", ", names);
    }

    /// <summary>The steps that publish the evidence the rule reads, each with its stage; empty when the rule has no
    /// category.</summary>
    public static IEnumerable<(PipelineStageDefinition Stage, PipelineStepDefinition Step)> Producers(
        IEnumerable<PipelineStageDefinition> stages,
        PipelineAnalysisGradeRuleDefinition rule)
    {
        ArgumentNullException.ThrowIfNull(stages);
        ArgumentNullException.ThrowIfNull(rule);
        if (!PipelineAnalysisGateRuleValidator.TryParseEnum<AnalysisCategory>(rule.Category, out var parsed)
            || parsed is not { } category)
            return [];
        var readsAMetric = !string.IsNullOrWhiteSpace(rule.Metric);
        return stages
            .SelectMany(stage => stage.Steps.Select(step => (Stage: stage, Step: step)))
            .Where(item => Produces(item.Step, category, readsAMetric));
    }

    private static bool Produces(PipelineStepDefinition step, AnalysisCategory category, bool readsAMetric) =>
        step.Type?.Trim().ToLowerInvariant() switch
        {
            "coverage" => category == AnalysisCategory.Coverage,
            // The complexity step publishes the complexity metrics and the architecture reports.
            "complexity" => category is AnalysisCategory.CodeQuality or AnalysisCategory.Architecture,
            // A lint step publishes findings only: it never produces the value of a metric.
            "lint" => !readsAMetric
                && LintAnalysisCategories.TryParse(step.AnalysisCategory, out var published)
                && category == published,
            // A scanner publishes findings; the only metrics it publishes are the duplication of the clone detector and
            // the JavaScript and TypeScript complexity of eslint-complexity.
            "scanner" => (!readsAMetric || category == AnalysisCategory.Duplication
                    || string.Equals(step.Scanner?.Trim(), "eslint-complexity", StringComparison.OrdinalIgnoreCase))
                && !string.IsNullOrWhiteSpace(step.Scanner)
                && string.Equals(ScannerManifestCatalog.Find(step.Scanner)?.Category, category.ToString(), StringComparison.OrdinalIgnoreCase),
            _ => false
        };
}
