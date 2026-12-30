// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Shared;

public static class ProjectDtoMapper
{
    public static ProjectDto ToDto(Project project, bool includePipelineSummary = false)
    {
        var lastRun = includePipelineSummary
            ? project.Pipelines.SelectMany(pipeline => pipeline.Runs)
                .OrderByDescending(run => run.StartedAt)
                .FirstOrDefault()
            : null;
        return new ProjectDto
        {
            Id = project.Id,
            Name = project.Name,
            Description = project.Description,
            RepositoryUrl = project.RepositoryUrl,
            DefaultBranch = project.DefaultBranch,
            Status = project.Status,
            DeletionRequestedAt = project.DeletionRequestedAt,
            DeletionStartedAt = project.DeletionStartedAt,
            DeletionFailure = project.DeletionFailure,
            Tags = TagsHelper.DeserializeTags(project.Tags),
            PipelineCount = includePipelineSummary ? project.Pipelines.Count : 0,
            NuGetPackage = NuGetPackage(project),
            OrganizationId = project.OrganizationId,
            CreatedAt = project.CreatedAt,
            UpdatedAt = project.UpdatedAt,
            LastRunStatus = lastRun?.Status,
            LastRunAt = lastRun?.StartedAt
        };
    }

    /// <summary>The published package of a library project as every project view reads it, from what is stored: no view
    /// ever asks nuget.org.</summary>
    internal static ProjectNuGetPackageDto? NuGetPackage(Project project) => project.NuGetPackageId is not { } packageId
        ? null
        : new ProjectNuGetPackageDto
        {
            PackageId = packageId,
            Version = project.NuGetVersion,
            CheckedAt = project.NuGetVersionCheckedAt,
            State = project.NuGetVersionState
        };
}
