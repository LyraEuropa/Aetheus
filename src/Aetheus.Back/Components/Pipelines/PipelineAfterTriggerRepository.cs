// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Pipelines;

/// <inheritdoc cref="IPipelineAfterTriggerRepository"/>
internal sealed class PipelineAfterTriggerRepository(AppDbContext db) : IPipelineAfterTriggerRepository
{
    public Task<PipelineAfterIdentity?> GetRunPipelineAsync(int runId, CancellationToken ct = default) =>
        db.PipelineRuns.AsNoTracking()
            .Where(run => run.Id == runId && run.Pipeline.Project != null)
            .Select(run => new PipelineAfterIdentity(
                run.PipelineId, run.Pipeline.Name, run.Pipeline.Project!.Id, run.Pipeline.Project.Name, run.Pipeline.Project.OrganizationId))
            .FirstOrDefaultAsync(ct);

    public Task<List<PipelineAfterFollower>> GetFollowersAsync(int organizationId, CancellationToken ct = default) =>
        db.Pipelines.AsNoTracking()
            .InOrganizations([organizationId])
            .Where(pipeline => pipeline.TriggerType == PipelineTriggerType.Downstream && pipeline.ExternalImportCommit == null)
            .OrderBy(pipeline => pipeline.Id)
            .Select(pipeline => new PipelineAfterFollower(
                pipeline.Id,
                pipeline.Name,
                pipeline.Project != null
                    ? pipeline.Project.Name
                    : pipeline.Environment != null && pipeline.Environment.Project != null
                        ? pipeline.Environment.Project.Name
                        : pipeline.ProjectServer != null ? pipeline.ProjectServer.Project.Name : null,
                pipeline.YamlDefinition))
            .ToListAsync(ct);

    public Task<PipelineAfterIdentity?> FindInOrganizationAsync(
        int organizationId, string projectName, string pipelineName, CancellationToken ct = default)
    {
        var project = projectName.Trim();
        var pipelineNameTrimmed = pipelineName.Trim();
        return db.Pipelines.AsNoTracking()
            .Where(pipeline => pipeline.Name == pipelineNameTrimmed
                && pipeline.Project != null
                && pipeline.Project.OrganizationId == organizationId
                && pipeline.Project.Name == project)
            .OrderBy(pipeline => pipeline.Id)
            .Select(pipeline => new PipelineAfterIdentity(
                pipeline.Id, pipeline.Name, pipeline.Project!.Id, pipeline.Project.Name, pipeline.Project.OrganizationId))
            .FirstOrDefaultAsync(ct);
    }

    public Task<PipelineAfterIdentity?> GetInOrganizationAsync(int organizationId, int pipelineId, CancellationToken ct = default) =>
        db.Pipelines.AsNoTracking()
            .Where(pipeline => pipeline.Id == pipelineId
                && pipeline.Project != null
                && pipeline.Project.OrganizationId == organizationId)
            .Select(pipeline => new PipelineAfterIdentity(
                pipeline.Id, pipeline.Name, pipeline.Project!.Id, pipeline.Project.Name, pipeline.Project.OrganizationId))
            .FirstOrDefaultAsync(ct);

    public Task<string?> GetProjectNameAsync(int projectId, CancellationToken ct = default) =>
        db.Projects.AsNoTracking()
            .Where(project => project.Id == projectId)
            .Select(project => project.Name)
            .FirstOrDefaultAsync(ct);
}
