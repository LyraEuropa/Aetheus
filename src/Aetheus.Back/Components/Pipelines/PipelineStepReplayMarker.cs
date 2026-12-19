// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Back.Components.Pipelines;

/// <summary>
/// O-31 (option C of 2026-12-13): the step marker <c>replay_on_agent_restart: true</c>. A step that was running when its
/// agent's session was replaced (an agent restart, the host's reboot) is replayed once, automatically, only when its
/// author declared it replayable without risk. The default is off (opt-in): BACK-025 still holds for every other step, a
/// started command may already have had an effect on the outside and Aetheus cannot tell, so it fails rather than run twice.
///
/// Never eligible, whatever the YAML says: a step of a deployment kind (deploy, release, blue-green, Apache, certificate,
/// backup restore, package publication, branch advance, a deployment function), a trigger step (its child run is a run of
/// its own), and every step of a stage that deploys. The validator refuses the marker there, and the step run is created
/// without it, so a definition saved before the rule cannot reach a replay either.
/// </summary>
internal static class PipelineStepReplayMarker
{
    private static readonly HashSet<string> NeverReplayedTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "deploy", "release", "apache-proxy", "apache-config", "certbot", "trigger", "restore-backup",
        "publish-observability", "advance-branch", "bluegreen-migrate", "bluegreen-up", "bluegreen-switch",
        "bluegreen-commit", "bluegreen-rollback", "bluegreen-retire", "bluegreen-revert"
    };

    /// <summary>Whether the step's own kind could ever be replayed (the marker aside).</summary>
    internal static bool KindMayReplay(PipelineStepDefinition step)
    {
        if (step.Type is { } type && NeverReplayedTypes.Contains(type)) return false;
        return !string.Equals(step.Type, PipelineFunctionCatalog.StepType, StringComparison.OrdinalIgnoreCase)
            || PipelineFunctionCatalog.Find(step.Function)?.Access != PipelineFunctionAccess.Deployment;
    }

    /// <summary>True when a step of <paramref name="stageSteps"/> deploys: none of that stage's steps is ever replayed.</summary>
    internal static bool StageDeploys(IEnumerable<PipelineStepDefinition> stageSteps) =>
        stageSteps.Any(step => string.Equals(step.Type, "deploy", StringComparison.OrdinalIgnoreCase));

    /// <summary>The marker the step run carries: declared, of a replayable kind, outside a deploying stage.</summary>
    internal static bool IsEffective(PipelineStepDefinition step, IEnumerable<PipelineStepDefinition> stageSteps) =>
        step.ReplayOnAgentRestart && KindMayReplay(step) && !StageDeploys(stageSteps);

    /// <summary>Refuses the marker where it can never apply, so the author is told instead of trusting a replay that will not come.</summary>
    internal static void Validate(List<string> errors, List<PipelineStepDefinition> stageSteps, PipelineStepDefinition step, string context)
    {
        if (!step.ReplayOnAgentRestart) return;
        if (!KindMayReplay(step))
            errors.Add($"Step '{step.Name}' in {context} cannot declare replay_on_agent_restart: a step of type '{step.Type}' is never replayed after an agent restart.");
        else if (StageDeploys(stageSteps))
            errors.Add($"Step '{step.Name}' in {context} cannot declare replay_on_agent_restart: the steps of a stage that deploys are never replayed after an agent restart.");
    }
}
