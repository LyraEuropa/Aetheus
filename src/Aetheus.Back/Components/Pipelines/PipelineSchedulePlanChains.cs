// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Pipelines;

/// <summary>
/// Recette R-40: draws the pipelines started after another one (<c>trigger: after</c>). Such a pipeline has no schedule of
/// its own: each of its occurrences starts where an expected run of the followed pipeline ends (that run's start plus the
/// followed pipeline's duration) and lasts its own duration. A chain of followers is resolved hop by hop,
/// up to the engine's depth limit; a followed pipeline absent from the plan (not drawn, or not readable by the reader) and a
/// cycle leave the follower listed without occurrences.
/// </summary>
internal static class PipelineSchedulePlanChains
{
    // The engine refuses a chain deeper than this (PipelineRunCompletedAfterHandler), so the plan draws no deeper.
    private const int MaxDepth = 10;

    /// <param name="items">The tasks of the plan with the name of the project of each pipeline (null: no project).</param>
    public static List<ScheduledTaskDto> Resolve(IReadOnlyList<(ScheduledTaskDto Task, string? ProjectName)> items)
    {
        var result = items.Select(item => item.Task).ToList();
        var byName = new Dictionary<(string Project, string Pipeline), int>();
        for (var i = 0; i < items.Count; i++)
        {
            if (items[i].ProjectName is { } project) byName.TryAdd((project, items[i].Task.PipelineName), i);
        }

        for (var depth = 0; depth < MaxDepth; depth++)
        {
            var changed = false;
            for (var i = 0; i < result.Count; i++)
            {
                var task = result[i];
                if (task.AfterPipelineName is not { } name || task.AfterProjectName is not { } project || task.AfterPipelineId is not null
                    || !byName.TryGetValue((project, name), out var j) || j == i)
                    continue;
                var upstream = result[j];
                if (upstream.AfterPipelineName is not null && upstream.AfterPipelineId is null) continue; // not placed yet
                result[i] = Follow(task, upstream);
                changed = true;
            }

            if (!changed) break;
        }

        return result;
    }

    private static ScheduledTaskDto Follow(ScheduledTaskDto task, ScheduledTaskDto upstream) => task with
    {
        AfterPipelineId = upstream.PipelineId,
        Occurrences = [.. upstream.Occurrences.Select(occurrence => new ScheduleOccurrenceDto
        {
            StartUtc = occurrence.EndUtc,
            EndUtc = occurrence.EndUtc.AddMinutes(task.DurationMinutes)
        })],
        OccurrencesTruncated = upstream.OccurrencesTruncated,
        NextRunUtc = upstream.NextRunUtc?.AddMinutes(upstream.DurationMinutes)
    };
}
