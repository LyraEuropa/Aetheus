// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Pipelines;

internal sealed class ProjectPipelineUsageRepository(AppDbContext db) : IProjectPipelineUsageRepository
{
    public Task<List<PipelineUsageRow>> GetPipelinesAsync(int projectId, CancellationToken ct = default) =>
        PipelinesOf(projectId)
            .OrderBy(pipeline => pipeline.Name)
            .Select(pipeline => new PipelineUsageRow(
                pipeline.Id, pipeline.Name, pipeline.YamlDefinition,
                pipeline.ProjectId != null && pipeline.ExternalImportCommit == null,
                pipeline.ExternalImportCommit == null, pipeline.SourceRepositoryId,
                pipeline.SourceBranch ?? pipeline.Project!.DefaultBranch))
            .ToListAsync(ct);

    public Task<List<string>> GetNamesBoundToRepositoryAsync(int repositoryId, CancellationToken ct = default) =>
        db.Pipelines.AsNoTracking()
            .Where(pipeline => pipeline.SourceRepositoryId == repositoryId)
            .Select(pipeline => pipeline.Name)
            .ToListAsync(ct);

    public Task<bool> HasUnfinishedRunAsync(int projectId, CancellationToken ct = default) =>
        PipelinesOf(projectId)
            .SelectMany(pipeline => pipeline.Runs)
            .AnyAsync(run => run.Status == PipelineStatus.Pending || run.Status == PipelineStatus.Running
                || run.Status == PipelineStatus.WaitingForApproval || run.Status == PipelineStatus.AwaitingResume, ct);

    private IQueryable<Pipeline> PipelinesOf(int projectId) =>
        db.Pipelines.AsNoTracking().Where(pipeline => pipeline.ProjectId == projectId
            || pipeline.Environment!.ProjectId == projectId || pipeline.ProjectServer!.ProjectId == projectId);
}
