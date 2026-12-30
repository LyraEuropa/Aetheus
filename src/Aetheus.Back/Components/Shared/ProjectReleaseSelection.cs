// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data.Entities;
using Aetheus.Shared.Components.Pipelines;

namespace Aetheus.Back.Components.Shared;

/// <summary>A29-7: what a selector that chooses a release by itself (latest, previous, rollback) may choose from. When a project
/// has a candidate umbrella, what its validation umbrella published are packages, never put online: those releases are left out.
/// With a validation alone nothing is left out. A version or an id a run asks for is not such a choice and never goes through
/// here, nor does the release that is deployed now.</summary>
internal static class ProjectReleaseSelection
{
    /// <summary>The releases without the packages of these projects. The publisher is the run that first published a release:
    /// a deployment overwrites <see cref="Release.PipelineRunId"/>. A release whose publisher is no longer known stays, so a
    /// deleted pipeline never takes a rollback target away. Deleting a validation erases the publisher of its packages while
    /// their payload stays on the CI run that built it: <c>PipelineService</c> refuses that deletion as long as one remains.</summary>
    internal static async Task<IQueryable<Release>> WithoutPackagesAsync(
        this IQueryable<Release> releases, AppDbContext db, IReadOnlyCollection<int> projectIds, CancellationToken ct)
    {
        var publishers = await PackagePublishersAsync(db, projectIds, ct).ConfigureAwait(false);
        return publishers.Count == 0
            ? releases
            : releases.Where(release => !db.PipelineRuns.Any(run =>
                run.Id == (release.CreatedByPipelineRunId ?? release.PipelineRunId) && publishers.Contains(run.PipelineId)));
    }

    /// <summary>The validation umbrellas of these projects whose releases are left out: those of a project that also has a
    /// candidate.</summary>
    internal static async Task<List<int>> PackagePublishersAsync(
        AppDbContext db, IReadOnlyCollection<int> projectIds, CancellationToken ct)
    {
        var pipelines = await db.Pipelines.AsNoTracking()
            .Where(pipeline => pipeline.ProjectId != null && projectIds.Contains(pipeline.ProjectId.Value))
            .Select(pipeline => new { ProjectId = pipeline.ProjectId!.Value, pipeline.Id, pipeline.Name, pipeline.TemplateReferenceName })
            .ToListAsync(ct).ConfigureAwait(false);
        return pipelines.GroupBy(pipeline => pipeline.ProjectId).SelectMany(project =>
        {
            var umbrellas = UmbrellaPipelines.Among(project, p => p.Id, p => p.Name, p => p.TemplateReferenceName);
            var validations = umbrellas.Where(p => UmbrellaPipelines.IsValidation(p.Name)).Select(p => p.Id).ToList();
            return validations.Count == umbrellas.Count ? [] : validations;
        }).ToList();
    }
}
