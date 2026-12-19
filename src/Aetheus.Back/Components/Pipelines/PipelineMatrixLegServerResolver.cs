// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Pipelines;

/// <summary>
/// S-FEAT-21: picks the runner for a matrix leg. An <c>os</c> matrix axis targets an OS-appropriate agent so a
/// single definition fans out across platforms (cross-OS build matrix). Every other case reuses the stage's already
/// isolation-checked server, so behavior is unchanged without an os axis. The leg's os stays within the stage's
/// selector + organization, so it never widens the F-EXEC-1 candidate set the pre-run Server.Admin gate authorized.
/// Extracted from <see cref="PipelineStepTaskDispatcher"/> so the leg placement is unit-tested on the real resolver.
/// </summary>
internal static class PipelineMatrixLegServerResolver
{
    public static async Task<Server?> ResolveAsync(
        IPipelineRunnerTargetReader targets, IPipelineDispatchServerResolver dispatchServers, int runId,
        PipelineStageDefinition stageDef, Dictionary<string, string> legVars, Server stageServer,
        bool stageIsContainer, int? organizationId, int? projectId, CancellationToken ct)
    {
        legVars.TryGetValue("os", out var legOs);
        var requested = string.IsNullOrWhiteSpace(legOs) ? OsType.Unknown : OsTypeHelper.Parse(legOs);
        // Container stages run every leg on the stage's runner; so does a leg without a known os axis or whose OS
        // already matches that runner (no extra lookup).
        var stageIsWindows = OsTypeHelper.IsWindows(stageServer.OsType, stageServer.OsDescription);
        if (stageIsContainer || requested == OsType.Unknown || stageIsWindows == (requested == OsType.Windows))
            return await PreferDockerAsync(
                targets, dispatchServers, runId, stageDef, legVars, stageServer, organizationId, projectId, ct)
                .ConfigureAwait(false);

        // A cross-OS leg is placed like a stage, Docker preference included (PipelineDispatchServerResolver).
        return await dispatchServers.ResolveServerForTargetAsync(
            stageDef with { Os = legOs }, legVars, organizationId, false, projectId, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// PLAN-002 (ADR-065): a leg that needs Docker (<see cref="PipelineStageDockerNeeds.RequiresDocker"/>) does not
    /// stay on the stage's runner when it reports no Docker and another server the stage's selector, organization, OS
    /// and capability rules allow does; for a pipeline imported from an external mirror that server must also be linked
    /// to its project (R-11). With no such server the stage's runner stays, so the isolation check refuses the leg as
    /// before (or the R-61 startup wait applies). A leg that needs no Docker is never re-placed.
    /// </summary>
    private static async Task<Server> PreferDockerAsync(
        IPipelineRunnerTargetReader targets, IPipelineDispatchServerResolver dispatchServers, int runId,
        PipelineStageDefinition stageDef, Dictionary<string, string> legVars, Server stageServer,
        int? organizationId, int? projectId, CancellationToken ct)
    {
        // The Docker need comes from the steps and the isolation, which the effective target leaves unchanged.
        if (stageServer.DockerAvailable || !PipelineStageDockerNeeds.RequiresDocker(stageDef))
            return stageServer;
        var effectiveStage = dispatchServers.ResolveEffectiveStageTarget(stageDef, legVars);
        var os = OsTypeHelper.Parse(effectiveStage.Os);
        var candidates = await targets.FindCandidateTargetServerIdsAsync(
            effectiveStage.Pool, effectiveStage.Environment, effectiveStage.Agent, os, organizationId,
            false, projectId, ct).ConfigureAwait(false);
        if (await targets.IsExternalImportRunAsync(runId, ct).ConfigureAwait(false))
        {
            if (projectId is not { } importProjectId) return stageServer;
            var linked = await targets.GetProjectLinkedServerIdsAsync(importProjectId, ct).ConfigureAwait(false);
            candidates = candidates.Where(linked.Contains).ToList();
        }
        if (candidates.Count == 0) return stageServer;
        return await targets.FindOnlineDockerServerAmongAsync(candidates, os, false, ct).ConfigureAwait(false)
               ?? stageServer;
    }
}
