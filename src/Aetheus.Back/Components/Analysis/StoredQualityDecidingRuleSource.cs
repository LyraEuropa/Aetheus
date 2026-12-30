// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Analysis.Quality;

namespace Aetheus.Back.Components.Analysis;

internal sealed class StoredQualityDecidingRuleSource(IAnalysisRepository repository) : IQualityDecidingRuleSource
{
    public async Task<IReadOnlyList<EffectiveQualitySetting>> WithStoredRulesAsync(
        int? organizationId, int? projectId, EffectiveQualitySettings settings, CancellationToken ct = default)
    {
        var stored = projectId is { } id
            ? await repository.GetPoliciesAsync(id, ct).ConfigureAwait(false)
            : await repository.GetPoliciesAsyncForConfigurationAsync(organizationId, ct).ConfigureAwait(false);
        var policies = AnalysisPolicyResolver.Resolve(organizationId, projectId, stored, settings);
        return new RunQualitySettings(settings, []).Snapshot(QualityDecidingRules.OfPolicies(policies, settings));
    }
}
