// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Analysis;

/// <summary>Reads the settings an analysis is judged with, once per published report.</summary>
public interface IRunQualitySettingsReader
{
    /// <summary>The values the first graded report of the run froze; before it, those of the levels in force now.</summary>
    Task<RunQualitySettings> ReadAsync(AnalysisRunContext context, CancellationToken ct = default);

    /// <summary>The settings in force now for a page: a project, an organization, or the platform when both are null. No
    /// pipeline, and no warning on a stored key this version cannot read (the page of the settings shows it).</summary>
    Task<EffectiveQualitySettings> ReadInForceAsync(int? organizationId, int? projectId, CancellationToken ct = default);
}
