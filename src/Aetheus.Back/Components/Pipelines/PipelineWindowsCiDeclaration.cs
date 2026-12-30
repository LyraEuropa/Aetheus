// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Pipelines;

/// <summary>
/// Orchestrator decision 2026-12-22: a candidate launched with <c>APPLICATION_WINDOWS_CI_PIPELINE</c> emptied while its
/// project declares one is capped like a candidate whose Windows CI was skipped, never graded A as if the project had no
/// Windows part. Only the launch can tell the two apart: the run sees an empty variable in both cases. It writes what the
/// skip would have written, under its own reason, in the variables of the run, where the conditions of
/// application-candidate@10 read it. A definition without <c>APPLICATION_WINDOWS_CI_SKIPPED</c> has no cap to raise and is
/// left alone.
/// </summary>
internal static class PipelineWindowsCiDeclaration
{
    private const string PipelineVariable = "APPLICATION_WINDOWS_CI_PIPELINE";
    private const string SkippedVariable = "APPLICATION_WINDOWS_CI_SKIPPED";
    private const string ReasonVariable = "CANDIDATE_GRADE_CAP_REASON";

    /// <summary>Marks the run in <paramref name="variables"/> (what the launch keeps of it) when the pipeline its project
    /// declares is empty in <paramref name="launched"/>, the variables the run starts with. A run launched again from such a
    /// one, with the pipeline this time, loses the mark.</summary>
    public static async Task ApplyAsync(
        IPipelineVariableResolver resolver, PipelineRunPreparation preparation, int? projectId,
        IReadOnlyDictionary<string, string> launched, Dictionary<string, string> variables, CancellationToken ct)
    {
        if (!preparation.Definition.Variables.ContainsKey(SkippedVariable)) return;
        if (!string.IsNullOrWhiteSpace(launched.GetValueOrDefault(PipelineVariable)))
        {
            if (variables.GetValueOrDefault(ReasonVariable) != GradeCapReasons.WindowsCiEmptiedAtLaunch) return;
            variables.Remove(ReasonVariable);
            variables.Remove(SkippedVariable);
            return;
        }

        if (!await IsDeclaredAsync(resolver, preparation, projectId, ct).ConfigureAwait(false)) return;
        variables[SkippedVariable] = "true";
        variables[ReasonVariable] = GradeCapReasons.WindowsCiEmptiedAtLaunch;
    }

    // What the project declares is what a launch that sets nothing would read: its definition before the parameters of this
    // launch, with their defaults, its libraries included.
    private static async Task<bool> IsDeclaredAsync(
        IPipelineVariableResolver resolver, PipelineRunPreparation preparation, int? projectId, CancellationToken ct)
    {
        var defaults = PipelineParameterResolver.Defaults(preparation.Definition.Parameters)
            .ToDictionary(entry => PipelineCommandBuilder.ParameterKeyPrefix + entry.Key, entry => entry.Value, StringComparer.OrdinalIgnoreCase);
        var (declared, _, _) = await resolver.ResolveVariablesWithWarningsAsync(
            preparation.Definition, projectId, defaults, ct,
            pipelineId: preparation.PipelineId, pipelineName: preparation.Pipeline.Name).ConfigureAwait(false);
        return !string.IsNullOrWhiteSpace(declared.GetValueOrDefault(PipelineVariable));
    }
}
