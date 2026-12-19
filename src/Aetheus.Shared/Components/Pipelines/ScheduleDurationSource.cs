// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Shared.Components.Pipelines;

/// <summary>Where the duration of a scheduled pipeline (<see cref="ScheduledTaskDto.DurationMinutes"/>) comes from, so that the
/// planner always shows a time and says which one.</summary>
public enum ScheduleDurationSource
{
    /// <summary>The planned default (<see cref="ScheduleDefaults.PlannedMinutes"/>): no run of the pipeline ever completed.</summary>
    Planned = 0,

    /// <summary>The execution time of its latest successful run (no average: older, slower runs do not weigh on it).</summary>
    LastSuccess = 1,

    /// <summary>No run succeeded yet: the execution time of its latest completed run, whatever its end (failed, cancelled...).</summary>
    LastRun = 2
}
