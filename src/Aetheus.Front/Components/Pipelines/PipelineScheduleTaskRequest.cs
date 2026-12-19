// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Front.Components.Pipelines;

/// <summary>What the reader asked for a scheduled pipeline from the small info of its block (recette R-40).</summary>
public enum PipelineScheduleTaskAction
{
    /// <summary>"Lancer après...": the pipeline starts after another pipeline of its organization.</summary>
    StartAfter,

    /// <summary>"Planifier à heure fixe": the pipeline gets a schedule of its own again.</summary>
    FixedTime
}

/// <summary>An action asked for <paramref name="Task"/> in the small info of its block, handed to the planner page, which opens
/// the matching dialog.</summary>
public sealed record PipelineScheduleTaskRequest(ScheduledTaskDto Task, PipelineScheduleTaskAction Action);
