// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Analysis.Quality;

/// <summary>A stored row read as a level.</summary>
internal static class QualitySettingsLevels
{
    public static AnalysisPolicyScope Scope(this QualitySettings row) => row.ProjectId.HasValue
        ? AnalysisPolicyScope.Project
        : row.OrganizationId.HasValue ? AnalysisPolicyScope.Organization : AnalysisPolicyScope.Global;

    /// <param name="owner">What names the level; null when only its values count.</param>
    public static QualitySettingsLevel ToLevel(this QualitySettings row, QualitySettingsOwner? owner) => new(
        row.Scope(),
        row.Scope() switch
        {
            AnalysisPolicyScope.Project => owner?.ProjectName,
            AnalysisPolicyScope.Organization => owner?.OrganizationName,
            _ => null
        },
        row.Version,
        QualitySettingsDocument.FromJson(row.DocumentJson));
}
