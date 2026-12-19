// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Pipelines;

internal sealed class PipelineScheduleRepository(AppDbContext db) : IPipelineScheduleRepository
{
    // The owner chain is the one of PipelineOrganizationScope.InOrganizations, written as a projection.
    public Task<PipelineScheduleTargetRow?> GetTargetAsync(int pipelineId, CancellationToken ct) =>
        db.Pipelines.AsNoTracking()
            .Where(pipeline => pipeline.Id == pipelineId)
            .Select(pipeline => new PipelineScheduleTargetRow(
                pipeline.Id,
                pipeline.Name,
                pipeline.YamlDefinition,
                pipeline.Project != null
                    ? pipeline.Project.OrganizationId
                    : pipeline.Environment != null && pipeline.Environment.Project != null
                        ? pipeline.Environment.Project.OrganizationId
                        : pipeline.ProjectServer != null ? pipeline.ProjectServer.Project.OrganizationId : 0))
            .FirstOrDefaultAsync(ct);

    public Task<List<PipelineScheduleRow>> GetCandidatesAsync(
        int organizationId, IReadOnlyCollection<int>? accessiblePipelineIds, CancellationToken ct)
    {
        var pipelines = db.Pipelines.AsNoTracking().InOrganizations([organizationId]);
        if (accessiblePipelineIds is not null)
        {
            pipelines = pipelines.Where(pipeline => accessiblePipelineIds.Contains(pipeline.Id));
        }

        // R-40: a pipeline started after another one (trigger: after, stored as Downstream) is drawn after it.
        return pipelines
            .Where(pipeline => pipeline.TriggerType == PipelineTriggerType.Schedule
                || pipeline.TriggerType == PipelineTriggerType.Downstream
                || (pipeline.TriggerType == PipelineTriggerType.Manual && pipeline.YamlDefinition.Contains("schedule")))
            .OrderBy(pipeline => pipeline.Name)
            .ThenBy(pipeline => pipeline.Id)
            .Select(pipeline => new PipelineScheduleRow(
                pipeline.Id, pipeline.Name, pipeline.TriggerType, pipeline.YamlDefinition,
                pipeline.ProjectId, pipeline.SourceRepositoryId, pipeline.SourceBranch,
                pipeline.Project != null ? pipeline.Project.Name : null))
            .ToListAsync(ct);
    }

    // Runners the scheduler can use in this organization (the same switch as PipelineServerResolver); a plan with
    // none still runs one thing at a time, so the capacity is never below one.
    public async Task<int> GetExecutionCapacityAsync(int organizationId, CancellationToken ct) =>
        Math.Max(1, await db.Servers.AsNoTracking()
            .CountAsync(server => server.OrganizationId == organizationId && server.PipelineRunnerEnabled, ct).ConfigureAwait(false));

    public async Task<Dictionary<int, ScheduleLastRunDto>> GetLastRunsAsync(IReadOnlyCollection<int> pipelineIds, CancellationToken ct = default)
    {
        if (pipelineIds.Count == 0)
        {
            return [];
        }

        var ids = pipelineIds.ToList();
        var rows = await db.Pipelines
            .AsNoTracking()
            .Where(p => ids.Contains(p.Id))
            .Select(p => db.PipelineRuns
                .Where(r => r.PipelineId == p.Id)
                .OrderByDescending(r => r.StartedAt)
                .ThenByDescending(r => r.Id)
                .Select(r => new LastRunRow(
                    p.Id, r.Id, r.BuildNumber, r.Status, r.StartedAt, r.CompletedAt,
                    db.AnalysisEvaluations
                        .Where(e => e.PipelineRunId == r.Id)
                        .OrderByDescending(e => e.EvaluatedAt)
                        .ThenByDescending(e => e.Id)
                        .Select(e => (AnalysisGateStatus?)e.Status)
                        .FirstOrDefault(),
                    db.AnalysisEvaluations
                        .Where(e => e.PipelineRunId == r.Id)
                        .OrderByDescending(e => e.EvaluatedAt)
                        .ThenByDescending(e => e.Id)
                        .Select(e => e.Grade)
                        .FirstOrDefault()))
                .FirstOrDefault())
            .ToListAsync(ct).ConfigureAwait(false);

        var runs = rows.Where(row => row is not null).Select(row => row!).ToList();
        var steps = await GetExecutedStepsAsync([.. runs.Where(row => row.CompletedAt is not null).Select(row => row.RunId)], ct)
            .ConfigureAwait(false);
        return runs.ToDictionary(
            row => row.PipelineId,
            row =>
            {
                int? duration = null;
                int? queued = null;
                if (row.CompletedAt is { } completed)
                {
                    var execution = ExecutionMinutes(row.StartedAt, completed, steps.GetValueOrDefault(row.RunId, []));
                    duration = WholeMinutes(execution);
                    var wait = (completed - row.StartedAt).TotalMinutes - execution;
                    queued = wait >= 1 ? (int)Math.Floor(wait) : null;
                }

                return new ScheduleLastRunDto
                {
                    RunId = row.RunId,
                    BuildNumber = row.BuildNumber,
                    Status = row.Status,
                    StartedAt = row.StartedAt,
                    DurationMinutes = duration,
                    QueuedMinutes = queued,
                    GateStatus = row.GateStatus,
                    Grade = row.Grade
                };
            });
    }

    public Task<Dictionary<int, int>> GetLastSuccessMinutesAsync(IReadOnlyCollection<int> pipelineIds, CancellationToken ct = default) =>
        GetLatestCompletedMinutesAsync(pipelineIds, successOnly: true, ct);

    public Task<Dictionary<int, int>> GetLastCompletedMinutesAsync(IReadOnlyCollection<int> pipelineIds, CancellationToken ct = default) =>
        GetLatestCompletedMinutesAsync(pipelineIds, successOnly: false, ct);

    // The execution time of each pipeline's latest completed run (by end), a successful one only when asked, in one query
    // for the runs and one for their steps.
    private async Task<Dictionary<int, int>> GetLatestCompletedMinutesAsync(
        IReadOnlyCollection<int> pipelineIds, bool successOnly, CancellationToken ct)
    {
        if (pipelineIds.Count == 0)
        {
            return [];
        }

        var ids = pipelineIds.ToList();
        var rows = await db.Pipelines
            .AsNoTracking()
            .Where(p => ids.Contains(p.Id))
            .Select(p => db.PipelineRuns
                .Where(r => r.PipelineId == p.Id && r.CompletedAt != null
                    && r.Status != PipelineStatus.Pending && r.Status != PipelineStatus.Running
                    && r.Status != PipelineStatus.WaitingForApproval
                    && (!successOnly || r.Status == PipelineStatus.Success))
                .OrderByDescending(r => r.CompletedAt)
                .ThenByDescending(r => r.Id)
                .Select(r => new CompletedRunRow(p.Id, r.Id, r.StartedAt, r.CompletedAt!.Value))
                .FirstOrDefault())
            .ToListAsync(ct).ConfigureAwait(false);

        var runs = rows.Where(row => row is not null).Select(row => row!).ToList();
        var steps = await GetExecutedStepsAsync([.. runs.Select(row => row.RunId)], ct).ConfigureAwait(false);
        return runs.ToDictionary(
            row => row.PipelineId,
            row => WholeMinutes(ExecutionMinutes(row.StartedAt, row.CompletedAt, steps.GetValueOrDefault(row.RunId, []))));
    }

    // The started steps of a batch of runs, by run, in one query.
    private async Task<Dictionary<int, List<ExecutedStep>>> GetExecutedStepsAsync(List<int> runIds, CancellationToken ct)
    {
        if (runIds.Count == 0)
        {
            return [];
        }

        var steps = await db.PipelineStepRuns
            .AsNoTracking()
            .Where(step => runIds.Contains(step.PipelineRunId) && step.StartedAt != null)
            .Select(step => new { step.PipelineRunId, StartedAt = step.StartedAt!.Value, step.CompletedAt })
            .ToListAsync(ct).ConfigureAwait(false);
        return steps
            .GroupBy(step => step.PipelineRunId)
            .ToDictionary(group => group.Key, group => group.Select(step => new ExecutedStep(step.StartedAt, step.CompletedAt)).ToList());
    }

    private static int WholeMinutes(double minutes) => Math.Max(1, (int)Math.Ceiling(minutes));

    private sealed record CompletedRunRow(int PipelineId, int RunId, DateTime StartedAt, DateTime CompletedAt);

    private sealed record LastRunRow(
        int PipelineId, int RunId, int BuildNumber, PipelineStatus Status, DateTime StartedAt, DateTime? CompletedAt,
        AnalysisGateStatus? GateStatus, AnalysisGrade? Grade);

    /// <summary>
    /// Recette R-38: the time a run really executed. <see cref="PipelineRun.StartedAt"/> is the launch (the run is created
    /// then), so <c>CompletedAt - StartedAt</c> also counts the time the run waited for a free runner, for instance behind the
    /// other nightlies launched at the same minute, and the time between two stages waiting for one. The time it executed is
    /// the time covered by its steps, each from its start on an agent (<see cref="PipelineStepRun.StartedAt"/>, set when the
    /// agent takes the task) to its end (the run's end for a step that recorded none); steps that ran side by side count once.
    /// A run without any started step (older rows, a run of no step) keeps its launch-to-end time.
    /// </summary>
    internal static double ExecutionMinutes(DateTime runStartedAt, DateTime runCompletedAt, IReadOnlyCollection<ExecutedStep> steps)
    {
        if (steps.Count == 0) return (runCompletedAt - runStartedAt).TotalMinutes;

        var intervals = steps
            .Select(step => (Start: step.StartedAt, End: step.CompletedAt ?? runCompletedAt))
            .Select(step => step with { End = step.End > step.Start ? step.End : step.Start })
            .OrderBy(step => step.Start)
            .ToList();
        var covered = TimeSpan.Zero;
        var (spanStart, spanEnd) = intervals[0];
        foreach (var (start, end) in intervals.Skip(1))
        {
            if (start > spanEnd)
            {
                covered += spanEnd - spanStart;
                (spanStart, spanEnd) = (start, end);
            }
            else if (end > spanEnd)
            {
                spanEnd = end;
            }
        }

        return (covered + (spanEnd - spanStart)).TotalMinutes;
    }
}

/// <summary>One started step of a run: when an agent started it and, once over, when it ended.</summary>
internal sealed record ExecutedStep(DateTime StartedAt, DateTime? CompletedAt);
