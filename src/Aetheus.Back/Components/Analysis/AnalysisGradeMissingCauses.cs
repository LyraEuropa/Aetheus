// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Pipelines;

namespace Aetheus.Back.Components.Analysis;

/// <summary>
/// Says why nobody took a measure, when the run itself said it (ADR-067). The stage that publishes a measure's evidence runs
/// on a condition, <c>eq(variables['X'], 'true')</c>, on a variable an earlier step of the run published: a value that is a
/// known cause instead of <c>false</c> is the reason that stage was skipped.
/// </summary>
internal static class AnalysisGradeMissingCauses
{
    /// <summary>The value of <see cref="AnalysisMeasureMissingCause.AgentTooOld"/>, as the pipeline templates publish it.</summary>
    public const string AgentTooOld = "agent-too-old";

    public static AnalysisMeasureMissingCause? Find(
        IEnumerable<PipelineStageDefinition> stages,
        PipelineAnalysisGradeRuleDefinition rule,
        IReadOnlyList<string>? stepOutputs)
    {
        if (stepOutputs is not { Count: > 0 }) return null;
        var outputs = stepOutputs.Select(PipelineRunHelpers.DeserializeResolvedVariables).ToList();
        var saidSo = AnalysisGradeProducerSteps.Producers(stages, rule)
            .Select(producer => PipelineConditionEvaluator.FindComparedVariable(producer.Stage.Condition))
            .OfType<string>()
            .Any(name => outputs.Exists(variables => variables.GetValueOrDefault(name) == AgentTooOld));
        return saidSo ? AnalysisMeasureMissingCause.AgentTooOld : null;
    }
}
