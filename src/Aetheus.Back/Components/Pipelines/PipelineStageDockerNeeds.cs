// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Back.Components.Pipelines;

/// <summary>
/// PLAN-002 L4 (ADR-065): what makes a stage need Docker on its runner besides <c>isolation: container</c>. Every
/// platform scanner (<c>type: scanner</c>) runs in a Linux container, OpenGrep's verified binary included (it is mounted
/// into a pinned runtime image), on a Linux agent as on a Windows one; a runner that does not report Docker cannot run
/// any of them.
/// </summary>
internal static class PipelineStageDockerNeeds
{
    /// <summary>The first scanner step of the stage, or null when it has none.</summary>
    public static PipelineStepDefinition? FirstScannerStep(PipelineStageDefinition stage) =>
        stage.Steps.FirstOrDefault(step => string.Equals(step.Type, "scanner", StringComparison.OrdinalIgnoreCase));

    /// <summary>True when the stage cannot run on a runner without Docker.</summary>
    public static bool RequiresDocker(PipelineStageDefinition stage) =>
        stage.Isolation?.IsContainer == true || FirstScannerStep(stage) is not null || DemandsDocker(stage);

    /// <summary>PLAN-003: the stage declares <c>demands: [docker]</c>.</summary>
    public static bool DemandsDocker(PipelineStageDefinition stage) =>
        RunnerDemands.Contains(stage.Demands, RunnerDemands.Docker);
}
