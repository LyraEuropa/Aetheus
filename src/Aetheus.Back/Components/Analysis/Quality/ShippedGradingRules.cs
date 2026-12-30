// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;

namespace Aetheus.Back.Components.Analysis.Quality;

/// <summary>The grading rules the pipeline templates of Aetheus shipped, version after version, frozen in
/// <c>shipped-grading-rules.json</c> from the Git history of <c>deploy/pipeline-templates</c>. A rule equal to one of them is
/// a copy of the default, not a choice of the pipeline: the settings apply in its place (PLAN-004). A template that ships a
/// new rule adds it to the file.</summary>
internal static class ShippedGradingRules
{
    private const string ResourceName = "Analysis/shipped-grading-rules.json";

    private static readonly Lazy<HashSet<PipelineAnalysisGradeRuleDefinition>> Rules = new(Load);

    public static bool Contains(PipelineAnalysisGradeRuleDefinition rule) => Rules.Value.Contains(Comparable(rule));

    private static HashSet<PipelineAnalysisGradeRuleDefinition> Load()
    {
        using var stream = typeof(ShippedGradingRules).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"The embedded resource {ResourceName} is missing.");
        return [.. JsonSerializer.Deserialize<List<PipelineAnalysisGradeRuleDefinition>>(stream, JsonSerializerOptions.Web)!.Select(Comparable)];
    }

    // Whether the measure is required is the pipeline's own: the settings never touch it.
    private static PipelineAnalysisGradeRuleDefinition Comparable(PipelineAnalysisGradeRuleDefinition rule) => rule with
    {
        Key = Text(rule.Key)!,
        Domain = Text(rule.Domain)!,
        Direction = Text(rule.Direction)!,
        Metric = Text(rule.Metric),
        Category = Text(rule.Category),
        Severity = Text(rule.Severity),
        FindingScore = Text(rule.FindingScore),
        Required = true
    };

    private static string? Text(string? value) => value?.Trim().ToLowerInvariant();
}
