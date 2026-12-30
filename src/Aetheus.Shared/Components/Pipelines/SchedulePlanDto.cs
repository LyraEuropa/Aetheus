// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Shared.Components.Pipelines;

/// <summary>One occurrence of a scheduled task inside the requested UTC window. The interval is
/// half-open: <c>[StartUtc, EndUtc)</c>, so an end equal to the next start is not an overlap.</summary>
public sealed record ScheduleOccurrenceDto
{
    public DateTime StartUtc { get; init; }
    public DateTime EndUtc { get; init; }

    /// <summary>Minutes shared with another task of the same organisation; 0 when none.</summary>
    public int OverlapMinutes { get; init; }
}

public sealed record ScheduledTaskDto
{
    public int PipelineId { get; init; }
    public string PipelineName { get; init; } = string.Empty;

    /// <summary>True when <c>trigger: schedule</c>; false when the schedule value is kept but the
    /// pipeline is switched to manual.</summary>
    public bool Enabled { get; init; }

    /// <summary>The cron expression as written in the YAML (six fields, seconds first, UTC).</summary>
    public string CronExpression { get; init; } = string.Empty;

    public ScheduleFrequency Frequency { get; init; } = ScheduleFrequency.Custom;

    /// <summary>Day of week (0 = Sunday) for <see cref="ScheduleFrequency.Weekly"/>, day of month
    /// (1 to 28) for <see cref="ScheduleFrequency.Monthly"/>, the mask of the days of the week (bit 0 for Sunday) for <see cref="ScheduleFrequency.ChosenWeekdays"/>, the interval in days for <see cref="ScheduleFrequency.EveryNDays"/>, otherwise null.</summary>
    public int? Day { get; init; }

    /// <summary>UTC hour and minute; null for a custom expression that is not a single time.</summary>
    public int? Hour { get; init; }
    public int? Minute { get; init; }

    /// <summary>The execution time of the latest successful run (no average); with no successful run, the execution time of the
    /// latest completed run whatever its end; with no completed run, <see cref="ScheduleDefaults.PlannedMinutes"/>
    /// (<see cref="DurationSource"/> says which). The length of each occurrence.</summary>
    public int DurationMinutes { get; init; } = ScheduleDefaults.PlannedMinutes;

    /// <summary>True when <see cref="DurationMinutes"/> is the planned default (no run ever completed).</summary>
    public bool IsPlanned { get; init; } = true;

    /// <summary>Where <see cref="DurationMinutes"/> comes from.</summary>
    public ScheduleDurationSource DurationSource { get; init; } = ScheduleDurationSource.Planned;

    public DateTime? NextRunUtc { get; init; }
    public List<ScheduleOccurrenceDto> Occurrences { get; init; } = [];

    /// <summary>True when the task fires more often in the window than <see cref="Occurrences"/> can
    /// hold: the time after its last occurrence is not free, whatever the list shows.</summary>
    public bool OccurrencesTruncated { get; init; }

    /// <summary>The pipeline's latest run, for the small info of its block (recette R-44); null when it never ran.</summary>
    public ScheduleLastRunDto? LastRun { get; init; }

    /// <summary>The branch of the project's repository whose definition this task's schedule was read from (recette R-5):
    /// the pipeline's own source branch, or the branch the reader chose in the planner (see
    /// <see cref="ScheduleDefaults.SourceBranchChoices"/>). Null: the repository's default branch.</summary>
    public string? SourceBranch { get; init; }

    /// <summary>The source branch set on the pipeline itself (null: the repository's default branch). It differs from
    /// <see cref="SourceBranch"/> when the reader chose another branch: that choice only changes what the planner shows.</summary>
    public string? OwnSourceBranch { get; init; }

    /// <summary>True when the pipeline's definition lives in a project's repository, so that the planner can read it on another
    /// branch; false for a pipeline of no project.</summary>
    public bool CanChooseSourceBranch { get; init; }

    /// <summary>True when the reader chose a branch (<see cref="SourceBranch"/>) on which no readable definition of this
    /// pipeline exists: the schedule shown is then the pipeline's own (<see cref="OwnSourceBranch"/>), and the card says so.</summary>
    public bool ChosenBranchMissing { get; init; }

    /// <summary>Recette R-40: the name of the pipeline this one starts after (<c>trigger: after</c>), null for a pipeline
    /// started at a fixed time. Such a task has no schedule of its own: its occurrences start where the followed
    /// pipeline's expected runs end (their start plus its duration), and it cannot be moved in time.</summary>
    public string? AfterPipelineName { get; init; }

    /// <summary>The project of <see cref="AfterPipelineName"/>, as its <c>after:</c> block names it.</summary>
    public string? AfterProjectName { get; init; }

    /// <summary>The followed pipeline when the reader may read it and it is in the plan, else null: the task is then
    /// listed without occurrences.</summary>
    public int? AfterPipelineId { get; init; }

    /// <summary>True when the task starts only after a successful run of the followed pipeline (<c>when: success</c>),
    /// false when it starts after any end (<c>when: completed</c>, the default).</summary>
    public bool AfterSuccessOnly { get; init; }

    /// <summary>D21-29: the latest start of a chained task (<c>after.not_after</c>, <c>HH:mm</c> in
    /// <see cref="AfterTimeZone"/>), null when its start is not bounded. An expected run of the followed pipeline that ends
    /// outside the night window draws no occurrence: the engine skips that night.</summary>
    public string? AfterNotAfter { get; init; }

    /// <summary>D21-29: the opening of the night window (<c>after.not_before</c>), null for its default (12 hours before
    /// <see cref="AfterNotAfter"/>).</summary>
    public string? AfterNotBefore { get; init; }

    /// <summary>D21-29: the time zone of the window (<c>after.time_zone</c>), null for UTC.</summary>
    public string? AfterTimeZone { get; init; }

    /// <summary>The moments of the plan (UTC) at which this chained task will not start: the followed pipeline is expected to
    /// end then, outside the night window (<see cref="AfterNotAfter"/>). Empty when its start is not bounded.</summary>
    public List<DateTime> ExcludedStartsUtc { get; init; } = [];
}

public sealed record SchedulePlanDto
{
    public int OrganizationId { get; init; }
    public DateTime FromUtc { get; init; }
    public DateTime ToUtc { get; init; }

    /// <summary>How many runs the organization can execute at once (recette R-39): its pipeline runners, at least
    /// one. Runs side by side within it are not an overlap; <see cref="ScheduleOccurrenceDto.OverlapMinutes"/>
    /// counts only the time beyond it.</summary>
    public int ExecutionCapacity { get; init; } = 1;

    public List<ScheduledTaskDto> Tasks { get; init; } = [];

    /// <summary>The scheduled actions of the organization's servers the reader may read (recette R-8), drawn beside
    /// the pipelines; their overlap minutes count the pipelines too.</summary>
    public List<ScheduledServerActionDto> ServerActions { get; init; } = [];
}
