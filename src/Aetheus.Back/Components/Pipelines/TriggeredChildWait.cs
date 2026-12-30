// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Pipelines;

/// <summary>A task of a triggered run (or of a run it triggered itself): when it was queued, handed out and ended, and until
/// when the agent of its server is known to poll.</summary>
internal readonly record struct TriggeredChildTask(
    int ServerId, DateTime QueuedAt, DateTime? HandedAt, DateTime? EndedAt, DateTime? AgentPollsUntil);

/// <summary>
/// D21-27: how long a triggered run waited for a server that was busy with something else (the place of another run, a
/// deployment that keeps the server, a scheduled reboot), once its first step was handed out. That is not the child's doing,
/// so the timeouts of the trigger step leave it out. It is the time during which one of its steps was queued on a server
/// that executed nothing of the child:
/// <list type="bullet">
/// <item>steps queued behind the child's own steps on the same server do not count: that is its work;</item>
/// <item>a step still queued waits only as long as the agent of its server polls: past that, a machine is missing;</item>
/// <item>a step queued again because its agent was lost waits since it was first queued: the lost attempt is no work;</item>
/// <item>waits on several servers at the same time count once.</item>
/// </list>
/// </summary>
internal static class TriggeredChildWait
{
    internal static TimeSpan Since(DateTime firstStepHandedAt, IReadOnlyCollection<TriggeredChildTask> tasks, DateTime now)
    {
        var waits = tasks.GroupBy(task => task.ServerId).SelectMany(server => WaitsOn([.. server], firstStepHandedAt, now));
        return Union(waits).Aggregate(TimeSpan.Zero, (total, wait) => total + (wait.To - wait.From));
    }

    private static List<Period> WaitsOn(List<TriggeredChildTask> tasks, DateTime since, DateTime now)
    {
        var waits = Union(tasks.Select(task => new Period(Latest(task.QueuedAt, since), QueuedUntil(task, now))));
        var executions = Union(tasks.Where(task => task.HandedAt is not null)
            .Select(task => new Period(task.HandedAt!.Value, task.EndedAt ?? now)));
        foreach (var execution in executions)
            waits = [.. waits.SelectMany(wait => new[]
                {
                    wait with { To = Earliest(wait.To, execution.From) },
                    wait with { From = Latest(wait.From, execution.To) }
                })
                .Where(period => period.From < period.To)];
        return waits;
    }

    private static DateTime QueuedUntil(TriggeredChildTask task, DateTime now) =>
        task.HandedAt ?? task.EndedAt ?? Earliest(task.AgentPollsUntil ?? task.QueuedAt, now);

    /// <summary>The same instants as separate periods, in order.</summary>
    private static List<Period> Union(IEnumerable<Period> periods)
    {
        var merged = new List<Period>();
        foreach (var period in periods.Where(period => period.From < period.To).OrderBy(period => period.From))
        {
            if (merged.Count > 0 && period.From <= merged[^1].To)
                merged[^1] = merged[^1] with { To = Latest(merged[^1].To, period.To) };
            else
                merged.Add(period);
        }
        return merged;
    }

    private static DateTime Earliest(DateTime left, DateTime right) => left < right ? left : right;

    private static DateTime Latest(DateTime left, DateTime right) => left > right ? left : right;

    private readonly record struct Period(DateTime From, DateTime To);
}
