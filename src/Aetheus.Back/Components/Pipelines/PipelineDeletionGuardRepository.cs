// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Shared;

namespace Aetheus.Back.Components.Pipelines;

/// <inheritdoc cref="IPipelineDeletionGuardRepository"/>
internal sealed class PipelineDeletionGuardRepository(AppDbContext db) : IPipelineDeletionGuardRepository
{
    public async Task<List<string>> GetPackageVersionsLeftDeployableAsync(
        int pipelineId, int? projectId, CancellationToken ct = default)
    {
        if (projectId is not { } owner) return [];
        var publishers = await ProjectReleaseSelection.PackagePublishersAsync(db, [owner], ct).ConfigureAwait(false);
        if (!publishers.Contains(pipelineId)) return [];
        return await db.Releases.AsNoTracking()
            .Where(release => release.ProjectId == owner
                && release.Artifacts.Any(artifact => artifact.PipelineId != pipelineId)
                && db.PipelineRuns.Any(run =>
                    run.Id == (release.CreatedByPipelineRunId ?? release.PipelineRunId) && run.PipelineId == pipelineId))
            .OrderByDescending(release => release.DetectedAt)
            .Select(release => release.Version)
            .ToListAsync(ct).ConfigureAwait(false);
    }
}
