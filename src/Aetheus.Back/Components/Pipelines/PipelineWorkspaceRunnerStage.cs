// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Back.Components.Pipelines;

/// <summary>
/// PLAN-003: the target a run's workspace (System:Prepare, the clone) is placed with. The stages that name no runner
/// of their own (no pool, environment or agent, no native deploy step) run where the workspace is, through the run's
/// affinity; placing the clone by the first stage alone would let an OS-less first stage take a Windows runner and
/// strand a later <c>os: linux</c> stage on another machine, without the checkout. So the clone is placed with the
/// first stage's selector plus what every such stage needs: their one OS family, and Docker or a POSIX shell when one of
/// them needs it. A stage whose condition is certainly false on the run's variables never runs, so it asks for neither
/// (application-qa demands Docker only with a COMPOSE_FILE); a condition that cannot be decided yet keeps its needs. The
/// OS family counts every stage, whatever its condition: the launch authorizes the run on it before the variables are
/// resolved, and the preview, the preflight and the dispatch must read the same one.
/// A pipeline whose affinity stages ask for two OS families keeps the first stage alone, as before: it mixes systems
/// on purpose and moves its outputs with artifacts.
/// </summary>
internal static class PipelineWorkspaceRunnerStage
{
    /// <summary>The first stage that follows the workspace and may run on <paramref name="resolvedVariables"/> (the run's:
    /// project, inherited, overridden and launch values), widened to the needs of the others that may run; null without
    /// stages. The stage itself (same instance) when nothing has to be added.</summary>
    /// <remarks>A variable that is absent, still references another one, is set by the control plane or is published by a
    /// step decides nothing, and neither does a status function such as <c>failed()</c>: the stage's needs are kept
    /// (<see cref="PipelineStepReach"/>).</remarks>
    public static PipelineStageDefinition? For(
        PipelineYamlDefinition definition, IReadOnlyDictionary<string, string> resolvedVariables)
    {
        var setDuringTheRun = PipelineUnresolvedVariableGuard.BuildNamesSetDuringTheRun(definition);
        return Widen(
            YamlParsingHelper.FlattenJobs(definition),
            stage => !PipelineStepReach.StageNeverRuns(stage, resolvedVariables, setDuringTheRun));
    }

    private static PipelineStageDefinition? Widen(
        IReadOnlyList<PipelineStageDefinition> stages, Func<PipelineStageDefinition, bool> mayRun)
    {
        var declaredFirst = stages.FirstOrDefault();
        if (declaredFirst is null || !FollowsWorkspace(declaredFirst)) return declaredFirst;

        var families = FollowerOsFamilies(stages);
        if (families.Count > 1) return declaredFirst;

        var followers = stages.Where(stage => FollowsWorkspace(stage) && mayRun(stage)).ToList();
        var first = followers.FirstOrDefault() ?? declaredFirst;
        var os = families.Count == 1
            ? OsTypeHelper.ToToken(families[0])
            : RunnerDemands.EffectiveOs(declaredFirst.Os, declaredFirst.Demands);
        return WithNeedsOf(followers, first, os);
    }

    private static PipelineStageDefinition WithNeedsOf(
        List<PipelineStageDefinition> followers, PipelineStageDefinition first, string? os)
    {
        var addDocker = followers.Any(PipelineStageDockerNeeds.RequiresDocker) && !PipelineStageDockerNeeds.RequiresDocker(first);
        // L51: a Windows runner without Git's bash would strand a later shell.posix stage away from the checkout.
        var addPosixShell = followers.Any(PipelineStagePosixShellNeeds.RequiresHostPosixShell)
                            && !RunnerDemands.RequiresPosixShell(first.Demands);
        if (string.Equals(os, RunnerDemands.EffectiveOs(first.Os, first.Demands), StringComparison.Ordinal) && !addDocker && !addPosixShell)
            return first;
        List<string> demands = [.. first.Demands];
        if (addDocker) demands.Add(RunnerDemands.Docker);
        if (addPosixShell) demands.Add(RunnerDemands.PosixShell);
        return first with { Os = os, Demands = demands };
    }

    /// <summary>
    /// The OS family of the run's workspace: the one the clone is placed with, or null when it asks none or when the
    /// stages that follow the workspace ask two families (they mix systems on purpose and follow the affinity as it moves).
    /// </summary>
    public static string? WorkspaceOs(IReadOnlyList<PipelineStageDefinition> stages)
    {
        var workspace = Widen(stages, _ => true);
        return workspace is null || FollowerOsFamilies(stages).Count > 1
            ? null
            : RunnerDemands.EffectiveOs(workspace.Os, workspace.Demands);
    }

    /// <summary>
    /// The target a stage is placed and authorized with. A stage that follows the workspace and asks no OS of its own
    /// runs on the workspace runner (the run's affinity), so it is placed, previewed and authorized against the runners of
    /// the workspace's OS family, not against every runner of the organization: an OS-less stage of a Linux pipeline
    /// never reaches a Windows runner, and its launch is never refused for lack of rights on one. Every other stage
    /// (an OS of its own, an explicit selector, a native deploy step) is returned unchanged, same instance.
    /// </summary>
    public static PipelineStageDefinition Placed(IReadOnlyList<PipelineStageDefinition> stages, PipelineStageDefinition stage)
    {
        if (!FollowsWorkspace(stage) || RunnerDemands.EffectiveOs(stage.Os, stage.Demands) is not null) return stage;
        return WorkspaceOs(stages) is { } os ? stage with { Os = os } : stage;
    }

    /// <summary><see cref="Placed"/> applied to every stage of a flattened definition.</summary>
    public static List<PipelineStageDefinition> PlaceAll(IReadOnlyList<PipelineStageDefinition> stages) =>
        [.. stages.Select(stage => Placed(stages, stage))];

    /// <summary>True when a stage that runs where the workspace is holds a scanner step: the workspace's runner is then
    /// the one that runs it (<see cref="PipelineScannerManifestPlacement"/>).</summary>
    public static bool FollowersRunScanners(PipelineYamlDefinition definition) =>
        YamlParsingHelper.FlattenJobs(definition)
            .Any(stage => FollowsWorkspace(stage) && PipelineStageDockerNeeds.FirstScannerStep(stage) is not null);

    private static List<OsType> FollowerOsFamilies(IReadOnlyList<PipelineStageDefinition> stages) =>
        [.. stages.Where(FollowsWorkspace)
            .Select(stage => OsTypeHelper.Parse(RunnerDemands.EffectiveOs(stage.Os, stage.Demands)))
            .Where(os => os != OsType.Unknown)
            .Distinct()];

    // A stage that runs where the workspace is: it names no runner of its own and deploys nothing across agents.
    private static bool FollowsWorkspace(PipelineStageDefinition stage) =>
        !PipelineDispatchServerResolver.HasExplicitSelector(stage) && !PipelineDispatchServerResolver.HasDeployStep(stage);
}
