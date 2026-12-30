// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Pipelines;

/// <summary>Acquires all declared environment locks after approval to avoid partial-lock deadlocks
/// and blocking other runs during human review (ADR-049). Locks remain effective only while their
/// run is active. A deployment that names no environment is the project's production one (DEPLOY-29).</summary>
internal sealed class PipelineEnvironmentLockGate(IPipelineEnvironmentReader repo, IPipelineResourceLockRepository locks)
{
    /// <summary>The fragment every lock wait carries; the stuck-run sweep spares runs that show it.</summary>
    internal const string WaitMarker = "waits for environment '";

    /// <summary>What the wait calls a production that has no environment of its own in the project.</summary>
    private const string UnnamedProduction = "production";

    internal static string Key(int environmentId) => $"{PipelineResourceLock.EnvironmentKeyPrefix}{environmentId}";

    /// <summary>The production of a project that has no production environment.</summary>
    internal static string ProductionKey(int projectId) => $"{PipelineResourceLock.ProductionKeyPrefix}{projectId}";

    /// <returns>Null when the stage may go on, otherwise the sentence the run shows while it waits.</returns>
    public async Task<string?> TryHoldAsync(
        int runId, int? projectId, PipelineStageDefinition stage, IReadOnlyList<PipelineStageDefinition> runStages,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(stage.Environment) && !PipelineDeploymentStages.Deploys(stage)) return null;

        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in runStages.Select(s => s.Environment)
                     .Where(n => !string.IsNullOrWhiteSpace(n))
                     .Select(n => n!.Trim())
                     .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            // BACK-018: the run's project's environment, the one its approvals were asked for.
            var environment = await repo.FindEnvironmentByNameAsync(name, projectId, ct).ConfigureAwait(false);
            if (environment is not null) names[Key(environment.Id)] = environment.Name;
        }
        if (names.Count == 0)
        {
            // Such a run asks its approval after it restored and checked the candidate, and may wait a day for it: it takes
            // the production once it changes the host. A run that names its environment takes it from its first stage, so
            // what it checks there on the live version stays true until it deploys.
            if (projectId is not { } project || !PipelineDeploymentStages.ChangesHost(stage)) return null;
            await AddProductionAsync(names, project, ct).ConfigureAwait(false);
        }
        else if (string.IsNullOrWhiteSpace(stage.Environment) && !PipelineStageApprovalGate.IsDeploymentStage(stage))
        {
            return null;
        }

        var holder = await locks.TryAcquireAsync(runId, names.Keys.ToList(), ct).ConfigureAwait(false);
        if (holder is null) return null;
        var environmentName = names.GetValueOrDefault(holder.Key, holder.Key);
        return holder.RunId == 0
            ? $"Stage '{stage.Name}' {WaitMarker}{environmentName}', just taken by another run."
            : $"Stage '{stage.Name}' {WaitMarker}{environmentName}', held by {holder.PipelineName} #{holder.BuildNumber}.";
    }

    /// <summary>The deployment templates leave the environment empty by default and then deploy the project's production:
    /// the lock is that environment's, shared with the pipelines that name it, or the project's own key without one.</summary>
    private async Task AddProductionAsync(Dictionary<string, string> names, int projectId, CancellationToken ct)
    {
        foreach (var environment in await repo.FindProductionEnvironmentsAsync(projectId, ct).ConfigureAwait(false))
            names[Key(environment.Id)] = environment.Name;
        if (names.Count == 0) names[ProductionKey(projectId)] = UnnamedProduction;
    }
}
