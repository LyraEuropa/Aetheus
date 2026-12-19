// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Shared.Components.Pipelines;

public static class ScheduleDefaults
{
    /// <summary>Duration assumed for a scheduled pipeline that has never completed a successful run.
    /// The task then carries <see cref="ScheduledTaskDto.IsPlanned"/>.</summary>
    public const int PlannedMinutes = 60;

    /// <summary>The shortest duration the planner uses for a task or a server action (user decision 2026-11-25): a 3-minute run
    /// or a 5-minute machine job is planned, drawn, counted in overlaps and shown as this many minutes. The latest run of a
    /// block still says its real execution time.</summary>
    public const int MinimumMinutes = 15;

    /// <summary>A duration raised to <see cref="MinimumMinutes"/>.</summary>
    public static int AtLeastMinimum(int minutes) => Math.Max(MinimumMinutes, minutes);

    /// <summary>Longest window the schedule plan accepts, in days: one month of the calendar.</summary>
    public const int MaxWindowDays = 31;

    /// <summary>The branches the planner can read a pipeline's definition on (recette R-5): the selector of a card and the
    /// <c>sourceBranch</c> query of the plan endpoint accept these two. It only changes what the planner shows.</summary>
    public static readonly IReadOnlyList<string> SourceBranchChoices = ["main", "develop"];
}
