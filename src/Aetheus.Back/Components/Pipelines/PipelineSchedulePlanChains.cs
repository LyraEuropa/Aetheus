// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Pipelines;

/// <summary>
/// Recette R-40: draws the pipelines started after another one (<c>trigger: after</c>). Such a pipeline has no schedule of
/// its own: each of its occurrences starts where an expected run of the followed pipeline ends (that run's start plus the
/// followed pipeline's duration) and lasts its own duration. A chain of followers is resolved hop by hop,
/// up to the engine's depth limit; a followed pipeline absent from the plan (not drawn, or not readable by the reader) and a
/// cycle leave the follower listed without occurrences. D21-29: a follower whose start is bounded (<c>after.not_after</c>)
/// draws no occurrence where the followed run is expected to end outside its night window: the engine skips that
/// night, listed apart (<see cref="ScheduledTaskDto.ExcludedStartsUtc"/>) so that the planner says why nothing is drawn.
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

    private static ScheduledTaskDto Follow(ScheduledTaskDto task, ScheduledTaskDto upstream)
    {
        var window = new PipelineAfterTrigger
        {
            Pipeline = task.AfterPipelineName ?? string.Empty,
            NotAfter = task.AfterNotAfter,
            NotBefore = task.AfterNotBefore,
            TimeZone = task.AfterTimeZone
        };
        var bounded = PipelineAfterTriggers.HasStartWindow(window) && PipelineAfterTriggers.StartWindowError(window) is null;
        bool Starts(DateTime startUtc) => !bounded || PipelineAfterTriggers.OutsideStartWindow(window, startUtc) is null;

        var next = upstream.NextRunUtc?.AddMinutes(upstream.DurationMinutes);
        List<ScheduleOccurrenceDto> occurrences = [.. upstream.Occurrences
            .Where(occurrence => Starts(occurrence.EndUtc))
            .Select(occurrence => new ScheduleOccurrenceDto
            {
                StartUtc = occurrence.EndUtc,
                EndUtc = occurrence.EndUtc.AddMinutes(task.DurationMinutes)
            })];
        return task with
        {
            AfterPipelineId = upstream.PipelineId,
            Occurrences = occurrences,
            ExcludedStartsUtc = [.. upstream.Occurrences.Select(occurrence => occurrence.EndUtc).Where(startUtc => !Starts(startUtc))],
            OccurrencesTruncated = upstream.OccurrencesTruncated,
            // The next start the engine would take: the upstream's next expected end when inside the window, otherwise the
            // first drawn occurrence after it (none in the plan: unknown).
            NextRunUtc = next is not { } nextStart || Starts(nextStart)
                ? next
                : occurrences.Where(occurrence => occurrence.StartUtc > nextStart).Select(occurrence => (DateTime?)occurrence.StartUtc).FirstOrDefault()
        };
    }
}
