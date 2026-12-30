// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Analysis.Quality;

/// <summary>The quality settings of the platform, an organization or a project (PLAN-004). The rights are checked by the
/// caller.</summary>
public interface IQualitySettingsService
{
    /// <summary>What the level changes, what it inherits and every value in force there with its origin.</summary>
    Task<QualitySettingsDto> GetAsync(QualitySettingsTarget target, CancellationToken ct = default);

    /// <summary>Replaces the level's document, writes a revision and an audit entry. 400 with every error, 409 when the level
    /// changed since the version the request read. A stored key this version cannot use is kept, and the audit entry names
    /// it.</summary>
    Task<QualitySettingsDto> SaveAsync(
        QualitySettingsTarget target, SaveQualitySettingsRequest request, string actor, CancellationToken ct = default);

    /// <summary>The saved versions of the level, the latest first.</summary>
    Task<PaginatedResult<QualitySettingsRevisionDto>> GetRevisionsAsync(
        QualitySettingsTarget target, int page, int pageSize, CancellationToken ct = default);

    /// <summary>The stored levels that apply to a project, the platform first. The caller adds the level of the pipeline and
    /// merges them with <see cref="QualitySettingsMerge.Merge"/>.</summary>
    Task<IReadOnlyList<QualitySettingsLevel>> GetProjectLevelsAsync(int projectId, CancellationToken ct = default);
}
