// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Servers;
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Pipelines;

/// <summary>
/// Which runner a ready stage goes to, and what it means when none is available.
///
/// The distinction this class exists to make is the one the run page depends on: a stage with no
/// online runner but a configured one is WAITING, and a stage with no configured target at all is
/// UNMATCHED and fails the run. Confusing the two either kills a run that would have recovered on
/// its own, or leaves one alive forever on a target nobody ever declared.
///
/// Extracted from <see cref="PipelineStageDispatchPlanner"/>, which crossed the file-size budget
/// once it started recording why it was waiting (FileSizeAuditTests).
/// </summary>
/// <param name="Server">The runner to dispatch to, or null when none was selected.</param>
/// <param name="RunnerTemporarilyUnavailable">A target IS configured but none is online: wait.</param>
/// <param name="Reason">Why no runner can ever match this stage as written: fail.</param>
/// <param name="WaitingReason">O-36: why the stage waits when it is not for a runner to come back online (the selected
/// runner is under maintenance); null for the usual wait.</param>
internal sealed record ReadyStageServerResolution(
    Server? Server,
    bool RunnerTemporarilyUnavailable,
    string? Reason,
    string? WaitingReason = null);

internal sealed class PipelineReadyStageServerSelector(
    IPipelineRunnerTargetReader repo,
    IPipelineDispatchServerResolver dispatchServers,
    ILogger logger,
    IPipelineRebootWindowPlacement? rebootPlacement = null,
    IServerRebootProgressReader? rebootProgress = null)
{
    /// <summary>
    /// What one dispatch pass has already asked the database about runners, so the ready stages of the same pass
    /// (parallel stages with the same selector, the usual case) do not ask again. One instance per pass, never shared
    /// between passes: nothing here outlives the locked pass that created it.
    ///
    /// Only answers about CONFIGURATION are kept: whether the run's pipeline is an external import, and which servers
    /// a selector allows. An online server found by id is kept only when it was found (a miss is asked again, so a
    /// runner that has just come back is never hidden by an earlier miss); the entity is a tracked one, so a second
    /// read would hand back the very same instance anyway. Whether a runner is still online is not re-decided for
    /// the later stages of the pass: the tasks of every stage of one pass are inserted in the same save, a few
    /// milliseconds after the first stage's check, which is the window that check always had.
    /// </summary>
    internal sealed class Pass
    {
        internal bool? ExternalImport { get; set; }

        internal Dictionary<(string? Pool, string? Environment, string? Agent, OsType Os, int? OrganizationId, bool Deployment, int? ProjectId, bool PosixShell), List<int>> Candidates { get; } = [];

        internal Dictionary<(int ServerId, OsType Os), Server> OnlineServers { get; } = [];

        /// <summary>O-36: whether a runner applies its system updates before a reboot, read with the runner itself when it
        /// is loaded by id, otherwise once, for this pass only (the same window as the online check above): parallel
        /// stages of the pass bound to one runner never ask twice. A new pass reads it again.</summary>
        internal Dictionary<int, bool> Maintenance { get; } = [];

        /// <summary>O-31b: the run's expected duration (its pipeline included), read at most once per pass and only when a
        /// fresh choice falls on a runner that may be rebooted; without one, the planner's default duration.</summary>
        internal RunExpectedDuration Duration { get; set; } = RunExpectedDuration.Of(null);

        /// <summary>D21-28: why a runner takes no new stage of the pass's run while its scheduled reboot is due or under
        /// way (null: it may), read once per runner for this pass only.</summary>
        internal Dictionary<int, string?> RebootWaits { get; } = [];
    }

    /// <summary>The runner for the stage; O-36: a runner under maintenance (system updates before its reboot) is never
    /// handed a stage, the stage waits until the update order ends.</summary>
    public async Task<ReadyStageServerResolution> ResolveAsync(
        int runId,
        string stageName,
        PipelineStageDefinition stageDef,
        Dictionary<string, string> resolvedVars,
        int? organizationId,
        bool stageHasDeploy,
        int? affinityServerId,
        int? projectId,
        CancellationToken ct,
        Pass? pass = null)
    {
        pass ??= new Pass();
        var resolution = await SelectAsync(
            runId, stageName, stageDef, resolvedVars, organizationId, stageHasDeploy, affinityServerId, projectId, ct, pass)
            .ConfigureAwait(false);
        if (resolution.Server is not { } server) return resolution;
        if (await IsUnderMaintenanceAsync(server.Id, pass, ct).ConfigureAwait(false))
        {
            logger.LogInformation("Run {RunId} stage {StageName} waits: system updates run on {Server} before its reboot",
                runId, stageName, server.Name);
            return new(null, true, null, MaintenanceWait(stageName, server));
        }

        if (await FindRebootWaitAsync(server.Id, runId, pass, ct).ConfigureAwait(false) is not { } rebootWait) return resolution;
        logger.LogInformation("Run {RunId} stage {StageName} waits for the nightly reboot of {Server}: {Reason}",
            runId, stageName, server.Name, rebootWait);
        return new(null, true, null, $"Stage '{stageName}' {rebootWait}");
    }

    /// <summary>D21-28: the runner's reboot wait as this pass knows it, read once otherwise; null without a reader.</summary>
    private async Task<string?> FindRebootWaitAsync(int serverId, int runId, Pass pass, CancellationToken ct)
    {
        if (rebootProgress is null) return null;
        if (pass.RebootWaits.TryGetValue(serverId, out var known)) return known;
        var wait = await rebootProgress.FindRebootWaitAsync(serverId, ct, runId).ConfigureAwait(false);
        pass.RebootWaits[serverId] = wait;
        return wait;
    }

    /// <summary>O-36: the runner's maintenance state as this pass knows it, read once otherwise.</summary>
    private async Task<bool> IsUnderMaintenanceAsync(int serverId, Pass pass, CancellationToken ct)
    {
        if (pass.Maintenance.TryGetValue(serverId, out var known)) return known;
        var underMaintenance = await repo.IsUnderMaintenanceAsync(serverId, ct).ConfigureAwait(false);
        pass.Maintenance[serverId] = underMaintenance;
        return underMaintenance;
    }

    /// <summary>The waiting reason of a stage held back by a runner under maintenance.</summary>
    internal static string MaintenanceWait(string stageName, Server server) =>
        $"Stage '{stageName}' waits: system updates run on '{server.Name}' before its scheduled reboot.";

    private async Task<ReadyStageServerResolution> SelectAsync(
        int runId,
        string stageName,
        PipelineStageDefinition stageDef,
        Dictionary<string, string> resolvedVars,
        int? organizationId,
        bool stageHasDeploy,
        int? affinityServerId,
        int? projectId,
        CancellationToken ct,
        Pass? pass = null)
    {
        pass ??= new Pass();
        pass.ExternalImport ??= await repo.IsExternalImportRunAsync(runId, ct).ConfigureAwait(false);
        if (pass.ExternalImport.Value)
            return await ResolveForImportedPipelineAsync(
                runId, stageName, stageDef, resolvedVars, organizationId, stageHasDeploy, affinityServerId, projectId, pass, ct)
                .ConfigureAwait(false);
        var effectiveStage = dispatchServers.ResolveEffectiveStageTarget(stageDef, resolvedVars);
        Server? server = null;
        List<int>? configuredTargets = null;
        if (!stageHasDeploy && affinityServerId is not null)
        {
            configuredTargets = await CandidatesAsync(
                effectiveStage, organizationId, false, projectId, pass, ct).ConfigureAwait(false);
            if (configuredTargets.Contains(affinityServerId.Value))
            {
                server = await OnlineServerAsync(
                    affinityServerId.Value, OsTypeHelper.Parse(effectiveStage.Os), pass, ct).ConfigureAwait(false);
                if (server is null)
                    return new(null, true, null);
                server = await PreferDockerAsync(effectiveStage, server, configuredTargets, ct).ConfigureAwait(false);
            }
        }
        if (server is null)
        {
            server = await dispatchServers.ResolveServerForTargetAsync(
                stageDef, resolvedVars, organizationId, stageHasDeploy, projectId, ct).ConfigureAwait(false);
            if (server is not null && rebootPlacement is not null)
            {
                configuredTargets = await CandidatesAsync(
                    effectiveStage, organizationId, stageHasDeploy, projectId, pass, ct).ConfigureAwait(false);
                // A scanner stage of a candidate-triggered run was placed on a runner reporting the backend's scanner
                // manifest when one is online; its reboot replacement stays among those runners.
                IReadOnlyCollection<int> rebootTargets = configuredTargets;
                if (PipelineStageDockerNeeds.FirstScannerStep(effectiveStage) is not null
                    && PipelineScannerManifestPlacement.RequiresBackendManifest(resolvedVars))
                    (server, rebootTargets) = await PipelineScannerManifestPlacement.PlaceAsync(
                        repo, server, configuredTargets, RunnerPlacementNeeds.Of(effectiveStage, stageHasDeploy), ct)
                        .ConfigureAwait(false);
                server = await AvoidRebootWindowAsync(server, rebootTargets, effectiveStage, stageHasDeploy, pass, ct)
                    .ConfigureAwait(false);
            }
        }
        if (server is not null)
            return new(server, false, null);

        configuredTargets ??= await CandidatesAsync(
            effectiveStage, organizationId, stageHasDeploy, projectId, pass, ct).ConfigureAwait(false);
        if (configuredTargets.Count > 0)
        {
            logger.LogWarning(
                "Run {RunId} stage {StageName} is waiting for a configured {TargetKind} to come back online",
                runId, stageName, stageHasDeploy ? "deployment target" : "pipeline runner");
            return new(null, true, null);
        }
        var reason = stageHasDeploy
            ? dispatchServers.BuildNoDeployTargetReason(stageName, stageDef)
            : PipelineDisabledRunnerReason.Append(
                dispatchServers.BuildNoServerReason(stageName, stageDef),
                await DisabledRunnersAsync(effectiveStage, organizationId, projectId, ct).ConfigureAwait(false));
        return new(null, false, reason);
    }

    /// <summary>The servers the stage's selector would allow were their pipeline-runner gate on, to name them in the
    /// reason (same OS and POSIX shell needs as <see cref="CandidatesAsync"/>).</summary>
    private async Task<IReadOnlyCollection<DisabledRunnerCandidate>> DisabledRunnersAsync(
        PipelineStageDefinition effectiveStage, int? organizationId, int? projectId, CancellationToken ct)
    {
        var disabled = await repo.FindDisabledRunnerCandidatesAsync(
            effectiveStage.Pool, effectiveStage.Environment, effectiveStage.Agent,
            OsTypeHelper.Parse(effectiveStage.Os), organizationId, projectId, ct).ConfigureAwait(false);
        if (disabled.Length == 0 || !PipelineStagePosixShellNeeds.RequiresHostPosixShell(effectiveStage))
            return disabled;
        var posix = await repo.FilterPosixShellServerIdsAsync(
            [.. disabled.Select(server => server.ServerId)], ct).ConfigureAwait(false);
        return [.. disabled.Where(server => posix.Contains(server.ServerId))];
    }

    /// <summary>
    /// R-11 (decision of 2026-11-10): a pipeline imported from an external repository mirror runs only on the servers
    /// linked to its project. The run's affinity runner is kept only when it is one of them; a stage waits while a
    /// linked candidate is offline and fails when the project has none.
    /// </summary>
    private async Task<ReadyStageServerResolution> ResolveForImportedPipelineAsync(
        int runId, string stageName, PipelineStageDefinition stageDef, Dictionary<string, string> resolvedVars,
        int? organizationId, bool stageHasDeploy, int? affinityServerId, int? projectId, Pass pass, CancellationToken ct)
    {
        if (projectId is not { } importProjectId)
            return new(null, false,
                $"Stage '{stageName}': an imported external pipeline runs only on the servers linked to its project, and this run has no project.");
        var linked = await repo.GetProjectLinkedServerIdsAsync(importProjectId, ct).ConfigureAwait(false);
        var effectiveStage = dispatchServers.ResolveEffectiveStageTarget(stageDef, resolvedVars);
        if (!stageHasDeploy && affinityServerId is { } affinity && linked.Contains(affinity))
        {
            var affinityServer = await OnlineServerAsync(affinity, OsTypeHelper.Parse(effectiveStage.Os), pass, ct)
                .ConfigureAwait(false);
            if (affinityServer is null) return new(null, true, null);
            if (affinityServer.DockerAvailable || !PipelineStageDockerNeeds.RequiresDocker(effectiveStage))
                return new(affinityServer, false, null);
            var allowed = (await CandidatesAsync(effectiveStage, organizationId, false, importProjectId, pass, ct)
                .ConfigureAwait(false)).Where(linked.Contains).ToList();
            return new(await PreferDockerAsync(effectiveStage, affinityServer, allowed, ct).ConfigureAwait(false), false, null);
        }
        var server = await dispatchServers.ResolveProjectServerForTargetAsync(
            stageDef, resolvedVars, organizationId, stageHasDeploy, importProjectId, ct).ConfigureAwait(false);
        if (server is not null && rebootPlacement is not null)
        {
            // R-11: the replacement stays among the project's linked servers, like the first choice.
            var linkedTargets = (await CandidatesAsync(effectiveStage, organizationId, stageHasDeploy, importProjectId, pass, ct)
                .ConfigureAwait(false)).Where(linked.Contains).ToList();
            server = await AvoidRebootWindowAsync(server, linkedTargets, effectiveStage, stageHasDeploy, pass, ct)
                .ConfigureAwait(false);
        }
        if (server is not null)
            return new(server, false, null);

        var configuredTargets = await CandidatesAsync(
            effectiveStage, organizationId, stageHasDeploy, importProjectId, pass, ct).ConfigureAwait(false);
        if (configuredTargets.Any(linked.Contains))
        {
            logger.LogWarning(
                "Run {RunId} stage {StageName} is waiting for a pipeline runner linked to project {ProjectId} to come back online",
                runId, stageName, importProjectId);
            return new(null, true, null);
        }
        return new(null, false,
            $"Stage '{stageName}': an imported external pipeline runs only on the servers linked to its project, "
            + "and no pipeline runner linked to the project matches it. Link a runner server to the project.");
    }

    /// <summary>O-31b: a fresh choice leaves a runner whose reboot window falls within the run for another eligible one.</summary>
    private Task<Server> AvoidRebootWindowAsync(
        Server chosen, IReadOnlyCollection<int> candidates, PipelineStageDefinition effectiveStage, bool stageHasDeploy, Pass pass,
        CancellationToken ct) =>
        rebootPlacement!.AvoidRebootWindowAsync(
            chosen, candidates, RunnerPlacementNeeds.Of(effectiveStage, stageHasDeploy),
            pass.Duration, ct);

    /// <summary>The servers the stage's selector allows, asked once per pass and selector.</summary>
    private async Task<List<int>> CandidatesAsync(
        PipelineStageDefinition effectiveStage, int? organizationId, bool deploymentStage, int? projectId,
        Pass pass, CancellationToken ct)
    {
        var os = OsTypeHelper.Parse(effectiveStage.Os);
        var posixShell = PipelineStagePosixShellNeeds.RequiresHostPosixShell(effectiveStage);
        var key = (effectiveStage.Pool, effectiveStage.Environment, effectiveStage.Agent, os, organizationId, deploymentStage, projectId, posixShell);
        if (pass.Candidates.TryGetValue(key, out var known)) return known;
        var found = await repo.FindCandidateTargetServerIdsAsync(
            effectiveStage.Pool, effectiveStage.Environment, effectiveStage.Agent,
            os, organizationId, deploymentStage, projectId, ct).ConfigureAwait(false);
        // PLAN-003 L51: a stage that demands shell.posix waits only for a runner that can run it (Linux, or Windows
        // with Git's bash), and is unmatched when none is configured, never kept waiting on one that cannot.
        if (posixShell)
            found = await repo.FilterPosixShellServerIdsAsync(found, ct).ConfigureAwait(false);
        pass.Candidates[key] = found;
        return found;
    }

    /// <summary>
    /// PLAN-002 (ADR-065): the run's affinity runner does not keep a stage that needs Docker when it reports none and
    /// another server the stage's selector allows (<paramref name="allowed"/>) does; with no such server the affinity
    /// runner stays, so the placement refuses the stage as before or waits for a freshly restarted agent (R-61).
    /// </summary>
    private async Task<Server> PreferDockerAsync(
        PipelineStageDefinition effectiveStage, Server affinityServer, List<int> allowed, CancellationToken ct)
    {
        if (affinityServer.DockerAvailable || !PipelineStageDockerNeeds.RequiresDocker(effectiveStage) || allowed.Count == 0)
            return affinityServer;
        return await repo.FindOnlineDockerServerAmongAsync(
                   allowed, OsTypeHelper.Parse(effectiveStage.Os), deploymentStage: false, ct).ConfigureAwait(false)
               ?? affinityServer;
    }

    /// <summary>The online runner with this id, kept for the rest of the pass once found (a miss is asked again), with its
    /// O-36 maintenance state read in the same statement.</summary>
    private async Task<Server?> OnlineServerAsync(int serverId, OsType os, Pass pass, CancellationToken ct)
    {
        if (pass.OnlineServers.TryGetValue((serverId, os), out var known)) return known;
        if (await repo.FindOnlineRunnerByIdAsync(serverId, os, ct).ConfigureAwait(false) is not { } found) return null;
        pass.OnlineServers[(serverId, os)] = found.Server;
        pass.Maintenance[serverId] = found.UnderMaintenance;
        return found.Server;
    }
}
