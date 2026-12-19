// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using Aetheus.Back.Components.Tasks;
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Pipelines;

/// <summary>
/// O-31 (option C of 2026-12-13): a step that was running when its agent's session was replaced (the agent restarted, the
/// host rebooted; the failure <c>AgentSessionReplaced</c>) is replayed once, automatically, when the step's author marked it
/// replayable (<c>replay_on_agent_restart</c>, <see cref="PipelineStepReplayMarker"/>). The new session is the agent being
/// back, so the task simply returns to the queue of the same server and the agent claims it again.
///
/// Never replayed: a step without the marker (BACK-025 stands: a started command may already have had its effect), a
/// deployment operation (<see cref="PipelineOutageReplayPolicy.MayReplayMarkedStepOnceStarted"/>), a step already replayed
/// once (<see cref="PipelineStepRun.AgentRestartReplayedAt"/>), a step whose run no longer waits for it. Every replay is
/// written to the run's warnings and to the audit log.
/// </summary>
internal static class PipelineAgentRestartReplay
{
    internal const string AuditAction = "PipelineStepReplayedAfterAgentRestart";

    /// <summary>One replay decided by <see cref="Requeue"/>, to report once the requeue is saved.</summary>
    internal sealed record Replay(int TaskId, int RunId, string StageName, string StepName);

    /// <summary>
    /// Requeues, among <paramref name="supersededTasks"/>, the started tasks of marked, not yet replayed steps, and removes
    /// them from the list (the caller fails the rest). The step runs must be the tracked ones the caller saves.
    /// </summary>
    public static List<Replay> Requeue(
        List<ServerTask> supersededTasks, IReadOnlyDictionary<int, PipelineStepRun> stepRuns, DateTime now)
    {
        ArgumentNullException.ThrowIfNull(supersededTasks);
        ArgumentNullException.ThrowIfNull(stepRuns);
        List<Replay> replays = [];
        foreach (var task in supersededTasks.ToList())
        {
            if (task.StartedAt is null || task.PipelineRunId is not { } runId || task.PipelineStepRunId is not { } stepRunId
                || !stepRuns.TryGetValue(stepRunId, out var step)
                || !MayReplay(task, step))
                continue;

            step.AgentRestartReplayedAt = now;
            task.Status = TaskExecutionStatus.Pending;
            task.AssignedAt = null;
            task.AssignedAgentSessionId = null;
            task.StartedAt = null;
            task.CompletedAt = null;
            task.ExitCode = null;
            supersededTasks.Remove(task);
            replays.Add(new Replay(task.Id, runId, step.StageName, step.StepName));
        }

        return replays;
    }

    /// <summary>The rule, apart from the persistence: marked, never replayed before, still awaited by its run, of a kind
    /// a second run cannot harm.</summary>
    internal static bool MayReplay(ServerTask task, PipelineStepRun step) =>
        step.ReplayOnAgentRestart
        && step.AgentRestartReplayedAt is null
        && step.Status is TaskExecutionStatus.Pending or TaskExecutionStatus.Assigned or TaskExecutionStatus.Running
        && PipelineOutageReplayPolicy.MayReplayMarkedStepOnceStarted(task.Operation);

    /// <summary>The run warning that shows the replay (English, stored like every run warning).</summary>
    internal static string Warning(Replay replay, DateTime now) => string.Create(CultureInfo.InvariantCulture,
        $"Step '{replay.StepName}' (stage '{replay.StageName}') was replayed once at {now:yyyy-MM-dd HH:mm} UTC: its agent's session was replaced (agent restart or host reboot) while it ran, and the step is marked replay_on_agent_restart. A second loss fails it.");

    /// <summary>Writes each replay to its run's warnings and to the audit log, once the requeue is saved.</summary>
    public static async Task ReportAsync(
        IReadOnlyList<Replay> replays, IPipelineRepository runs, IAuditService audit, DateTime now, ILogger logger, CancellationToken ct)
    {
        foreach (var replay in replays)
        {
            logger.LogWarning(
                "Task #{TaskId} of run #{RunId} ({Stage} / {Step}) is replayed once: its agent session was replaced while it ran",
                replay.TaskId, replay.RunId, replay.StageName, replay.StepName);
            await runs.AppendRunWarningsAsync(replay.RunId, [Warning(replay, now)], ct).ConfigureAwait(false);
            await audit.LogAsync(AuditAction, "PipelineRun", replay.RunId,
                string.Create(CultureInfo.InvariantCulture, $"{replay.StageName} / {replay.StepName} | task {replay.TaskId}"), ct)
                .ConfigureAwait(false);
        }
    }
}
