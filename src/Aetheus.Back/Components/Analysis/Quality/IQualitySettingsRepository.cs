// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Analysis.Quality;

internal interface IQualitySettingsRepository
{
    /// <summary>The names of the level; null when the organization or the project does not exist.</summary>
    Task<QualitySettingsOwner?> GetOwnerAsync(QualitySettingsTarget target, CancellationToken ct);

    /// <summary>The saved levels that apply: the platform, <paramref name="organizationId"/> and <paramref name="projectId"/>.</summary>
    Task<List<QualitySettings>> GetLevelsAsync(int? organizationId, int? projectId, CancellationToken ct);

    /// <summary>The grade snapshot of the run's first report that kept its settings; null before it.</summary>
    Task<string?> GetFirstGradeOfRunAsync(int runId, CancellationToken ct);

    /// <summary>The level's row, tracked, to be changed; null when it was never saved.</summary>
    Task<QualitySettings?> FindAsync(QualitySettingsTarget target, CancellationToken ct);

    /// <summary>Saves the level's new version and its revision, all or nothing. False when the level was saved by someone else
    /// since it was read: nothing is written and nothing stays tracked.</summary>
    Task<bool> TrySaveAsync(QualitySettings settings, CancellationToken ct);

    Task<PaginatedResult<QualitySettingsRevision>> GetRevisionsAsync(QualitySettingsTarget target, int page, int pageSize, CancellationToken ct);
}
