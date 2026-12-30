// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Analysis.Quality;

/// <summary>Says which stored rules decide in the place of a setting.</summary>
public interface IQualityDecidingRuleSource
{
    /// <summary>The settings in force with the stored rule that decides instead of each, for a project, an organization, or the
    /// platform when both are null.</summary>
    Task<IReadOnlyList<EffectiveQualitySetting>> WithStoredRulesAsync(
        int? organizationId, int? projectId, EffectiveQualitySettings settings, CancellationToken ct = default);
}
