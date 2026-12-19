// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Servers;
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Pipelines;

/// <summary>What a stage asks of the runner that takes it, for a choice among several servers (O-31b).</summary>
/// <param name="ContainerIsolated">The stage runs in a container (<c>isolation: container</c>), the only kind a runner with a
/// containers-only policy (<see cref="Server.RequireContainerIsolation"/>) takes.</param>
public sealed record RunnerPlacementNeeds(
    OsType Os, bool DeploymentStage, bool RequireDocker, bool RequirePosixShell, bool ContainerIsolated = false)
{
    /// <summary>The needs of a stage as its selectors are read (<see cref="IPipelineDispatchServerResolver.ResolveEffectiveStageTarget"/>).</summary>
    public static RunnerPlacementNeeds Of(PipelineStageDefinition effectiveStage, bool deploymentStage) => new(
        OsTypeHelper.Parse(effectiveStage.Os), deploymentStage,
        PipelineStageDockerNeeds.RequiresDocker(effectiveStage),
        PipelineStagePosixShellNeeds.RequiresHostPosixShell(effectiveStage),
        effectiveStage.Isolation?.IsContainer == true);
}

/// <summary>
/// O-31b: the servers one selector of a launched chain may use, and what its stage needs of them, for the reboot-window
/// guard. For an imported pipeline (R-11) the servers are already restricted to those linked to its own project.
/// </summary>
public sealed record PipelineRunnerCandidateSet(IReadOnlyCollection<int> ServerIds, RunnerPlacementNeeds Needs);

/// <summary>
/// O-31b: the expected duration of a run, read at most once (its pipeline included) by whoever needs it first: the reboot
/// placement asks for it only when a candidate runner has something that may reboot it.
/// </summary>
public sealed class RunExpectedDuration(Func<CancellationToken, Task<int?>> pipelineId)
{
    private int? _minutes;

    /// <summary>A run whose pipeline is already known (or null: the planner's default duration).</summary>
    public static RunExpectedDuration Of(int? pipelineId) => new(_ => Task.FromResult(pipelineId));

    internal async Task<int> MinutesAsync(IPipelineScheduleRepository durations, CancellationToken ct)
    {
        if (_minutes is { } known) return known;
        var id = await pipelineId(ct).ConfigureAwait(false);
        var minutes = id is { } readId
            ? await PipelineRebootWindowGuard.ExpectedMinutesAsync(durations, readId, ct).ConfigureAwait(false)
            : ScheduleDefaults.PlannedMinutes;
        _minutes = minutes;
        return minutes;
    }
}

/// <summary>
/// O-31b (follow-up of O-31, option B): when several servers can take a stage, the runner chosen for it is not one whose
/// known reboot window (an Aetheus schedule or a reboot the machine decides itself) is active or falls within the run's
/// expected duration, as long as another server that can take the stage now is out of any window: the stage goes there
/// instead of being killed by the reboot. Without such a server the first choice stays; holding a run is the launch
/// guard's decision (<see cref="IPipelineRebootWindowGuard"/>), which holds when no server that can take the stage is out
/// of its window.
///
/// It is asked only for a fresh choice (no run affinity yet, a deploy stage, a stage whose selector excludes the affinity
/// runner): a stage that follows the run's workspace stays on it, since moving it away from the checkout would break the run.
/// </summary>
public interface IPipelineRebootWindowPlacement
{
    /// <param name="chosen">The runner the usual fair choice gave.</param>
    /// <param name="candidates">Every server the stage's selector allows (online or not), already restricted to the
    /// project's linked servers for an imported pipeline (R-11).</param>
    /// <param name="needs">What the replacement must offer, like the first choice.</param>
    /// <param name="duration">The run's expected duration, read only when the chosen runner may be rebooted.</param>
    Task<Server> AvoidRebootWindowAsync(
        Server chosen, IReadOnlyCollection<int> candidates, RunnerPlacementNeeds needs, RunExpectedDuration duration,
        CancellationToken ct);
}

internal sealed class PipelineRebootWindowPlacement(
    IPipelineRunnerTargetReader targets,
    IServerRebootWindowReader windows,
    IPipelineScheduleRepository durations,
    TimeProvider clock,
    ILogger<PipelineRebootWindowPlacement> logger) : IPipelineRebootWindowPlacement
{
    public async Task<Server> AvoidRebootWindowAsync(
        Server chosen, IReadOnlyCollection<int> candidates, RunnerPlacementNeeds needs, RunExpectedDuration duration,
        CancellationToken ct)
    {
        List<int> others = [.. candidates.Where(id => id != chosen.Id).Distinct()];
        if (others.Count == 0) return chosen;

        // The reboot sources first: the duration is read only when the chosen runner may be rebooted at all.
        var sources = await windows.LoadAsync([chosen.Id, .. others], ct).ConfigureAwait(false);
        if (!sources.MayReboot(chosen.Id)) return chosen;

        var minutes = await duration.MinutesAsync(durations, ct).ConfigureAwait(false);
        var now = clock.GetUtcNow().UtcDateTime;
        var found = sources.Between(now, now.AddMinutes(minutes));
        var window = found.FirstOrDefault(item => item.ServerId == chosen.Id);
        if (window is null) return chosen;

        HashSet<int> inWindow = [.. found.Select(item => item.ServerId)];
        List<int> free = [.. others.Where(other => !inWindow.Contains(other))];
        var replacement = free.Count == 0
            ? null
            : await targets.FindOnlineRunnerAmongAsync(free, needs, ct).ConfigureAwait(false);
        if (replacement is null)
        {
            logger.LogInformation(
                "Runner {ServerId} has a reboot window at {WindowStart:o} within the run's {Minutes} min and no other runner that can take the stage is out of a window: it keeps the stage",
                chosen.Id, window.StartUtc, minutes);
            return chosen;
        }

        logger.LogInformation(
            "Runner {ServerId} has a reboot window at {WindowStart:o} within the run's {Minutes} min: the stage goes to runner {ReplacementId}",
            chosen.Id, window.StartUtc, minutes, replacement.Id);
        return replacement;
    }
}
