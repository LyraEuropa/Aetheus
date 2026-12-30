// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Projects;

/// <summary>Puts on each pipeline of a project its latest runs, with only the columns the project page shows: a full run
/// carries its YAML snapshot and its variables, and its step the whole server row, which made the page read megabytes to
/// show a status, two dates and a server name (D23-7b).</summary>
internal static class ProjectRecentRuns
{
    internal const int RunsPerPipeline = 10;

    internal static async Task AttachAsync(AppDbContext db, Project project, CancellationToken ct)
    {
        if (project.Pipelines.Count == 0) return;
        var pipelineIds = project.Pipelines.Select(pipeline => pipeline.Id).ToList();
        // The pipelines are named on the runs as well: the provider numbers the runs of the inner query before joining it,
        // and without them it numbers those of every project.
        var runs = await db.Pipelines.AsNoTracking()
            .Where(pipeline => pipelineIds.Contains(pipeline.Id))
            .SelectMany(pipeline => pipeline.Runs
                .Where(run => pipelineIds.Contains(run.PipelineId))
                .OrderByDescending(run => run.StartedAt).Take(RunsPerPipeline))
            .Select(run => new { run.Id, run.PipelineId, run.BuildNumber, run.Status, run.StartedAt, run.CompletedAt })
            .ToListAsync(ct).ConfigureAwait(false);
        var runIds = runs.ConvertAll(run => run.Id);
        // The steps an agent took: the first of a run names its server. A server deleted since has no name to show.
        var steps = await db.PipelineStepRuns.AsNoTracking()
            .Where(step => runIds.Contains(step.PipelineRunId) && !step.IsSystem && step.ServerId != null)
            .Select(step => new
            {
                step.Id,
                step.PipelineRunId,
                step.Order,
                ServerId = step.ServerId!.Value,
                Server = step.Server == null ? null : new { step.Server.Name, step.Server.OsDescription }
            })
            .ToListAsync(ct).ConfigureAwait(false);
        var firstSteps = steps.GroupBy(step => step.PipelineRunId)
            .ToDictionary(group => group.Key, group => group.OrderBy(step => step.Order).ThenBy(step => step.Id).First());

        var byPipeline = runs.ToLookup(run => run.PipelineId);
        foreach (var pipeline in project.Pipelines)
            pipeline.Runs = [.. byPipeline[pipeline.Id]
                .OrderByDescending(run => run.StartedAt).ThenBy(run => run.Id)
                .Select(run => new PipelineRun
                {
                    Id = run.Id,
                    PipelineId = run.PipelineId,
                    BuildNumber = run.BuildNumber,
                    Status = run.Status,
                    StartedAt = run.StartedAt,
                    CompletedAt = run.CompletedAt,
                    StepRuns = firstSteps.GetValueOrDefault(run.Id) is { } step
                        ? [new PipelineStepRun
                        {
                            Id = step.Id,
                            PipelineRunId = run.Id,
                            ServerId = step.ServerId,
                            Server = step.Server is { } server
                                ? new Server { Id = step.ServerId, Name = server.Name, OsDescription = server.OsDescription }
                                : null
                        }]
                        : []
                })];
    }
}
