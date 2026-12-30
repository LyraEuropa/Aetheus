// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Analysis;

internal static class AnalysisPolicyResolver
{
    /// <param name="settings">The quality settings in force, which give the system rules of the coverage, the duplication and
    /// the complexity their threshold and behavior. A stored rule wins over them, whatever the level of each (PLAN-004).</param>
    public static List<ResolvedAnalysisPolicy> Resolve(
        int? organizationId,
        int? projectId,
        IEnumerable<AnalysisPolicy> persistedPolicies,
        EffectiveQualitySettings settings)
    {
        var targetScope = projectId.HasValue
            ? AnalysisPolicyScope.Project
            : organizationId.HasValue
                ? AnalysisPolicyScope.Organization
                : AnalysisPolicyScope.Global;
        var candidates = AnalysisDefaultPolicyCatalog.Policies
            .Select(policy => QualitySettingsPolicies.Apply(policy, settings))
            .Select(applied => new Candidate(applied.Policy, applied.Scope, Stored: false))
            .Concat(persistedPolicies
                .Select(policy => ToCandidate(policy, organizationId, projectId))
                .Where(candidate => candidate is not null)
                .Select(candidate => candidate!)
                // An override of a retired system rule stays stored but applies nothing.
                .Where(candidate => !AnalysisDefaultPolicyCatalog.IsRetired(AnalysisPolicyKey.ForExisting(candidate.Policy))));

        return candidates
            .GroupBy(candidate => AnalysisPolicyKey.ForExisting(candidate.Policy), StringComparer.OrdinalIgnoreCase)
            .Select(group =>
            {
                var ordered = group
                    .OrderByDescending(candidate => candidate.Stored)
                    .ThenByDescending(candidate => candidate.Scope)
                    .ThenByDescending(candidate => candidate.Policy.Version)
                    .ThenByDescending(candidate => candidate.Policy.Id)
                    .ToList();
                var selected = ordered[0];
                var overridden = ordered.Skip(1).FirstOrDefault();
                return new ResolvedAnalysisPolicy(
                    selected.Policy,
                    selected.Scope,
                    selected.Scope < targetScope,
                    overridden is not null,
                    // The rule left out is Aetheus's own, whichever level its threshold came from.
                    overridden is { Stored: false } ? AnalysisPolicyScope.System : overridden?.Scope);
            })
            .OrderByDescending(item => item.Policy.Priority)
            .ThenBy(item => AnalysisPolicyKey.ForExisting(item.Policy), StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static Candidate? ToCandidate(AnalysisPolicy policy, int? organizationId, int? projectId)
    {
        if (policy.ProjectId.HasValue)
            return policy.ProjectId == projectId
                ? new Candidate(policy, AnalysisPolicyScope.Project, Stored: true)
                : null;
        if (policy.OrganizationId.HasValue)
            return policy.OrganizationId == organizationId
                ? new Candidate(policy, AnalysisPolicyScope.Organization, Stored: true)
                : null;
        return new Candidate(policy, AnalysisPolicyScope.Global, Stored: true);
    }

    private sealed record Candidate(AnalysisPolicy Policy, AnalysisPolicyScope Scope, bool Stored);
}
