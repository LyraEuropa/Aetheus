// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Shared.Components.Pipelines;

/// <summary>The named frequencies the build planner offers. The localized text belongs to the UI;
/// <see cref="Custom"/> stands for any cron expression the planner does not produce itself.</summary>
public enum ScheduleFrequency
{
    EveryEvening,
    Weekdays,
    EveryTwoDays,
    Weekly,
    Monthly,
    Custom,

    /// <summary>Recette R-41: chosen days of the week (two or more); the day is a mask, bit 0 for Sunday.</summary>
    ChosenWeekdays,

    /// <summary>Recette R-41: every N days counted from the 1st of each month (cron day-of-month step).</summary>
    EveryNDays
}
