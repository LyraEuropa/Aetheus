// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Analysis.Quality;

namespace Aetheus.Back.Components.Analysis;

internal sealed class RunQualitySettingsReader(
    IQualitySettingsRepository repository, IQualitySettingsService settings) : IRunQualitySettingsReader
{
    public async Task<RunQualitySettings> ReadAsync(AnalysisRunContext context, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var graded = await repository.GetFirstGradeOfRunAsync(context.PipelineRunId, ct).ConfigureAwait(false);
        if (AnalysisGradeEngine.SettingsOf(graded) is { } frozen) return RunQualitySettings.Frozen(frozen, context.PipelineYaml);
        var levels = await settings.GetProjectLevelsAsync(context.ProjectId, ct).ConfigureAwait(false);
        return RunQualitySettings.Of(levels, context.PipelineYaml);
    }

    public async Task<EffectiveQualitySettings> ReadInForceAsync(int? organizationId, int? projectId, CancellationToken ct = default) =>
        QualitySettingsMerge.Merge((await repository.GetLevelsAsync(organizationId, projectId, ct).ConfigureAwait(false))
            .Select(row => row.ToLevel(null)));
}
