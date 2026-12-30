// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Back.Data.Entities;

public class PipelineStepRun
{
    public int Id { get; set; }
    public int PipelineRunId { get; set; }
    public string StageName { get; set; } = string.Empty;
    public string StepName { get; set; } = string.Empty;
    public int Order { get; set; }
    public TaskExecutionStatus Status { get; set; } = TaskExecutionStatus.Pending;
    public int? ServerId { get; set; }
    public int? TaskId { get; set; }
    public int? ExitCode { get; set; }
    /// <summary>Structured category for failures produced by the pipeline scheduler itself.</summary>
    public string? FailureCode { get; set; }
    /// <summary>Bounded human-readable diagnostic for failures that did not create a server task.</summary>
    public string? FailureReason { get; set; }
    public string? OutputVariablesJson { get; set; }
    public int RetryCount { get; set; }
    public bool ContinueOnError { get; set; }

    /// <summary>
    /// <see cref="ContinueOnError"/> is set only because the run was launched in "run to end" mode
    /// (<see cref="PipelineRun.RunToEnd"/>), the step itself not declaring it. Such a step lets the run
    /// go on, but its failure still fails the run: it is never a swallowed (Partial) failure.
    /// </summary>
    public bool ContinueOnErrorForced { get; set; }
    /// <summary>O-31 (option C): the step's <c>replay_on_agent_restart</c>, as it applies (never on a deployment step nor in a
    /// stage that deploys, <see cref="Components.Pipelines.PipelineStepReplayMarker"/>), snapshotted when the run starts.</summary>
    public bool ReplayOnAgentRestart { get; set; }

    /// <summary>O-31 (option C): when the step was replayed after its agent's session was replaced. Set once: a step is
    /// never replayed twice, a second loss fails it.</summary>
    public DateTime? AgentRestartReplayedAt { get; set; }

    /// <summary>D21-27: the step's stage deploys (role <c>deploy</c>, or a <c>deploy</c> or <c>bluegreen-*</c> step in it), as
    /// recorded when the step is dispatched, whatever its type. The claim never holds such a step. Null for a step not
    /// dispatched yet, or dispatched before this was recorded.</summary>
    public bool? IsDeployment { get; set; }

    /// <summary>D21-27: on a deployment step, whether its stage may change the host, as recorded when it is dispatched: the
    /// deployment has begun, and keeps the server, once the agent has been handed such a step. Null for a step that does not
    /// deploy, and for a deployment step dispatched before this was recorded, which then counts as a change.</summary>
    public bool? ChangesHost { get; set; }

    public string? MatrixLeg { get; set; }
    public bool IsSystem { get; set; }
    public string? GroupName { get; set; }
    public DateTime? StartedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    public string? SkippedCondition { get; set; }
    public string? SkippedConditionVariablesJson { get; set; }
    /// <summary>Explains why a successful allow_missing restore did no work when no artifact was
    /// found, so the UI does not imply that bytes were restored.</summary>
    public string? SkippedReason { get; set; }

    /// <summary>type: trigger - the id of the child pipeline run this step launched and is waiting on.
    /// The step stays <see cref="TaskExecutionStatus.Running"/> (no agent task) until that run completes;
    /// <c>PipelineRunCompletedTriggerHandler</c> then mirrors the child's status onto this step and
    /// advances the parent stage. Null for every non-trigger step.</summary>
    public int? TriggeredRunId { get; set; }

    // Navigation
    public PipelineRun PipelineRun { get; set; } = null!;
    public Server? Server { get; set; }
    public ServerTask? Task { get; set; }
}
