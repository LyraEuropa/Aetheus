// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;

namespace Aetheus.Back.Components.Shared;

/// <summary>The version of the release a project has deployed in production, the way the project status API
/// (<c>ProjectStatusService</c>) and the project list and overview read it. The release picked is the one
/// <c>ProjectStatusRepository.GetDeployedReleasesAsync</c> picks (newest published <see cref="ReleaseStatus.Deployed"/>
/// release); a project with none has no version, never a made-up one.</summary>
internal static class ProjectDeployedVersion
{
    /// <summary>The short application version ("1.5.26") when the release run allocated a number under a series, else the
    /// release's own version; null when neither is known.</summary>
    internal static string? Read(string? series, int? number, string? releaseVersion) =>
        ApplicationVersion(series, number) ?? NullIfBlank(releaseVersion);

    internal static string? ApplicationVersion(string? series, int? number) =>
        number is { } n && !string.IsNullOrWhiteSpace(series)
            ? string.Create(CultureInfo.InvariantCulture, $"{series}.{n}")
            : null;

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    /// <summary>The version each given project shows on the project list, with its date: the release deployed in production
    /// when there is one, else the newest <see cref="ReleaseStatus.Superseded"/> one (deployed once and replaced: the project
    /// was deployed, so its last deployed version is shown, never a candidate), else (never deployed) the newest candidate, a
    /// <see cref="ReleaseStatus.Published"/> release that no deployment has taken yet, flagged
    /// <see cref="ProjectVersionInfo.IsCandidate"/>. <see cref="ReleaseStatus.Archived"/> and
    /// <see cref="ReleaseStatus.RolledBack"/> releases prove no deployment and are left out. One set-based read over the whole
    /// list (never one per project). A project with neither, or whose chosen release names no version, is absent.</summary>
    internal static async Task<Dictionary<int, ProjectVersionInfo>> ReadAsync(
        AppDbContext db, IReadOnlyCollection<int> projectIds, CancellationToken ct)
    {
        if (projectIds.Count == 0) return [];
        var ids = projectIds.ToArray();
        // The live deployed release outranks a superseded one, which outranks any candidate; among releases of the same
        // kind the newest published wins.
        var rows = await db.Releases.AsNoTracking()
            .Where(release => ids.Contains(release.ProjectId)
                && (release.Status == ReleaseStatus.Deployed || release.Status == ReleaseStatus.Superseded
                    || release.Status == ReleaseStatus.Published))
            .GroupBy(release => release.ProjectId)
            .Select(group => group
                .OrderByDescending(release => release.Status == ReleaseStatus.Deployed)
                .ThenByDescending(release => release.Status == ReleaseStatus.Superseded)
                .ThenByDescending(release => release.PublishedAt != null)
                .ThenByDescending(release => release.PublishedAt)
                .ThenByDescending(release => release.Id)
                .Select(release => new
                {
                    release.ProjectId,
                    release.Version,
                    release.Status,
                    release.PublishedAt,
                    release.DetectedAt,
                    RunCompletedAt = release.PipelineRun == null ? null : release.PipelineRun.CompletedAt,
                    Series = release.CreatedByPipelineRun != null
                        ? release.CreatedByPipelineRun.ReleaseSeries
                        : release.PipelineRun == null ? null : release.PipelineRun.ReleaseSeries,
                    Number = release.CreatedByPipelineRun != null
                        ? release.CreatedByPipelineRun.ReleaseNumber
                        : release.PipelineRun == null ? null : release.PipelineRun.ReleaseNumber
                })
                .First())
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var result = new Dictionary<int, ProjectVersionInfo>(rows.Count);
        foreach (var row in rows)
            if (Read(row.Series, row.Number, row.Version) is { } version)
                result[row.ProjectId] = new ProjectVersionInfo(
                    version,
                    row.PublishedAt ?? row.RunCompletedAt ?? row.DetectedAt,
                    row.Status == ReleaseStatus.Published);
        return result;
    }
}

/// <summary>The version a project shows on its list row and its date; <paramref name="IsCandidate"/> is true when the project
/// has never been deployed and the version is the one of its newest candidate.</summary>
public sealed record ProjectVersionInfo(string Version, DateTime? At, bool IsCandidate);

/// <summary>Puts a <see cref="ProjectVersionInfo"/> on a <see cref="ProjectDto"/> the way every project tile reads it: a
/// deployed version fills <see cref="ProjectDto.DeployedVersion"/>, a candidate fills <see cref="ProjectDto.CandidateVersion"/>,
/// never both.</summary>
internal static class ProjectVersionInfoExtensions
{
    internal static ProjectDto WithVersion(this ProjectDto dto, ProjectVersionInfo version)
    {
        ArgumentNullException.ThrowIfNull(dto);
        ArgumentNullException.ThrowIfNull(version);
        return version.IsCandidate
            ? dto with { CandidateVersion = version.Version, CandidateVersionAt = version.At }
            : dto with { DeployedVersion = version.Version, DeployedVersionAt = version.At };
    }
}
