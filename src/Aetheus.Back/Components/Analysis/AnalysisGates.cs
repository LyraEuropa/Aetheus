// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Analysis;

/// <summary>The <c>analysis-gate</c> steps of a pipeline.</summary>
internal static class AnalysisGates
{
    public static IEnumerable<PipelineStepDefinition> In(IEnumerable<PipelineStageDefinition> stages) => stages
        .SelectMany(stage => stage.Steps)
        .Where(step => string.Equals(step.Type, "analysis-gate", StringComparison.OrdinalIgnoreCase));

    /// <summary>The gate of a scope; null when the pipeline has none.</summary>
    public static PipelineStepDefinition? Find(IEnumerable<PipelineStageDefinition> stages, string scope) =>
        In(stages).FirstOrDefault(step => AnalysisGateScopes.Normalize(step.AnalysisScope) == scope);
}
