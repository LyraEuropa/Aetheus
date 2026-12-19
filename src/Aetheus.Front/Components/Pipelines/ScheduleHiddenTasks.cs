// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;

namespace Aetheus.Front.Components.Pipelines;

/// <summary>One task the reader hid from the planner (recette R-39): its identity (<see cref="ScheduleHiddenTasks.KeyOf(ScheduledTaskDto)"/>)
/// and the name it had when it was hidden, so the list of hidden tasks names it even when the plan no longer holds it.</summary>
public sealed record HiddenScheduleTask(string Key, string Title);

/// <summary>
/// The tasks the reader hid from the planner (recette R-39). Hiding a task hides every occurrence of it, on the calendar and in the
/// cards: a pipeline by its id, a server action by its id (<c>ai:3</c>, <c>backup:5</c>, <c>reboot:7</c>), and a job or a reboot the
/// machine schedules itself by what it is on its server (its source, user, program and schedule), not by its place in the agent's
/// report, which changes when another job is added. The list is kept per user with the other preferences
/// (<see cref="PreferenceKeys.ScheduleHiddenTasks"/>), never in the URL, and holds at most <see cref="MaxEntries"/> tasks.
/// </summary>
internal static class ScheduleHiddenTasks
{
    /// <summary>The most tasks one reader may hide: the oldest hidden one is shown again past it.</summary>
    internal const int MaxEntries = 200;

    internal static string KeyOf(ScheduledTaskDto task) =>
        string.Create(CultureInfo.InvariantCulture, $"pipeline:{task.PipelineId}");

    internal static string KeyOf(ScheduledServerActionDto action) => action switch
    {
        { Kind: ServerActionKind.MachineJob, MachineJob: { } job } => string.Create(CultureInfo.InvariantCulture,
            $"machine-job:{action.ServerId}:{job.Source}:{job.Detail}:{job.User}:{job.Name}:{job.CronExpression ?? "at"}"),
        { Kind: ServerActionKind.MachineReboot, MachineReboot: { } reboot } => string.Create(CultureInfo.InvariantCulture,
            $"machine-reboot:{action.ServerId}:{action.CronExpression}:{action.DailyTime}:{reboot.Detail}"),
        _ => action.Id
    };

    /// <summary>The plan without the hidden tasks; the same plan, unchanged, when none of its tasks is hidden.</summary>
    internal static SchedulePlanDto Apply(SchedulePlanDto plan, IReadOnlySet<string> hidden)
    {
        if (hidden.Count == 0) return plan;
        var tasks = plan.Tasks.Where(task => !hidden.Contains(KeyOf(task))).ToList();
        var actions = plan.ServerActions.Where(action => !hidden.Contains(KeyOf(action))).ToList();
        return tasks.Count == plan.Tasks.Count && actions.Count == plan.ServerActions.Count
            ? plan
            : plan with { Tasks = tasks, ServerActions = actions };
    }

    /// <summary>The list with one more task hidden, last; a task already hidden keeps its place, and the oldest go past the limit.</summary>
    internal static IReadOnlyList<HiddenScheduleTask> Add(IReadOnlyList<HiddenScheduleTask> hidden, HiddenScheduleTask task) =>
        hidden.Any(item => item.Key == task.Key)
            ? hidden
            : [.. hidden.Append(task).TakeLast(MaxEntries)];
}
