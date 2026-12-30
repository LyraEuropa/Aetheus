// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using Aetheus.Back.Components.Git;
using Aetheus.Back.Components.Servers;
using Aetheus.Back.Components.Tasks;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Services;
using static Aetheus.Back.Components.Pipelines.PipelineRunHelpers;

namespace Aetheus.Back.Components.Pipelines;

/// <summary>
/// Builds the two stages Aetheus injects around a run rather than reading them from the YAML:
/// System:Prepare (clone the pinned commit into the workspace) and System:Cleanup (purge it).
/// </summary>
public interface IPipelineSystemTaskFactory
{
    /// <summary>Creates the agent tasks for a set of injected system steps.</summary>
    /// <param name="loadedRun">The run with its pipeline when the caller already holds it; read otherwise.</param>
    /// <param name="knownAffinity">The run's affinity runner when the caller already read it; read otherwise.</param>
    /// <returns><c>false</c> when no runner could take them, or when cleanup was queued durably for an
    /// offline affinity runner - in both cases the caller must not treat the stage as dispatched.</returns>
    /// <param name="wait">Filled, with the run left alive, when the chosen runner's Docker is still starting after
    /// its agent restarted (recette R-61); the caller waits and dispatches again later. Without it, that runner is
    /// refused like any runner without Docker.</param>
    Task<bool> CreateSystemTasksAsync(
        int runId, List<PipelineStepRun> systemSteps, Dictionary<string, string> resolvedVars, HashSet<string> secretKeys,
        PipelineYamlDefinition definition, int? organizationId, int? projectId, List<string> completedStages,
        CancellationToken ct, PipelineRun? loadedRun = null, KnownRunAffinity? knownAffinity = null,
        SystemTaskDispatchWait? wait = null);

    /// <summary>Dispatches the pending System:Cleanup stage of a run, if it has one left.</summary>
    /// <returns><c>true</c> when cleanup is now running or durably queued, so the caller must stop.</returns>
    Task<bool> DispatchCleanupIfPendingAsync(int runId, CancellationToken ct);
}

/// <summary>Why <see cref="IPipelineSystemTaskFactory.CreateSystemTasksAsync"/> held the system steps back instead of
/// dispatching or refusing them; null when it did not.</summary>
public sealed class SystemTaskDispatchWait
{
    public string? Reason { get; internal set; }

    /// <summary>PLAN-003: why the runner chosen for a continue_on_error System:Cleanup refused it (deployment target or
    /// run isolation policy). The caller skips the cleanup with this reason instead of failing the run.</summary>
    public string? CleanupRefusal { get; internal set; }
}

/// <summary>
/// The System:Prepare / System:Cleanup factory, extracted from <see cref="PipelineRunService"/>. It is
/// a leaf: it picks a runner (honouring run affinity so cleanup lands where prepare ran), enforces the
/// deployment-target and container-isolation contracts fail-closed, and writes tasks. It never advances
/// a stage and never decides the fate of a run - it reports whether it dispatched, and the engine
/// decides (ADR-041).
/// </summary>
public sealed class PipelineSystemTaskFactory(
    IPipelineRepository repo,
    IPipelineDispatchServerResolver dispatchServers,
    IPipelineRunFinalizer finalizer,
    IPipelineRunDefinitionParser definitions,
    IPipelineVariableResolver variableResolver,
    ISecretMaskingService secretMasking,
    IAuditService audit,
    IEncryptionService encryption,
    IConfiguration configuration,
    TimeProvider timeProvider,
    ILogger<PipelineSystemTaskFactory> logger,
    AgentRestartRegistry? restartRegistry = null,
    IPipelineRebootWindowPlacement? rebootPlacement = null,
    IServerRebootProgressReader? rebootProgress = null) : IPipelineSystemTaskFactory
{
    public async Task<bool> CreateSystemTasksAsync(
        int runId, List<PipelineStepRun> systemSteps, Dictionary<string, string> resolvedVars, HashSet<string> secretKeys,
        PipelineYamlDefinition definition, int? organizationId, int? projectId, List<string> completedStages,
        CancellationToken ct, PipelineRun? loadedRun = null, KnownRunAffinity? knownAffinity = null,
        SystemTaskDispatchWait? wait = null)
    {
        var run = loadedRun ?? await repo.GetPipelineRunWithPipelineAsync(runId, ct).ConfigureAwait(false);
        if (run?.Pipeline is null) return false;
        var affinityServerId = knownAffinity is { } known
            ? known.ServerId
            : await repo.GetRunAffinityServerIdAsync(runId, ct).ConfigureAwait(false);

        // The canonical clone URL is snapshotted on the run together with the immutable commit.
        // Project.RepositoryUrl is a legacy fallback and can legitimately be empty for repositories
        // hosted by GitLight, even though this run has a valid source workspace.
        var hasRepo = !string.IsNullOrWhiteSpace(run.RepositoryUrl);

        var (server, deferredCleanup, affinityRunner) = await ResolveSystemServerAsync(
            runId, systemSteps, resolvedVars, definition, organizationId, projectId, affinityServerId, ct).ConfigureAwait(false);
        if (server is null) return false;
        server = await ConstrainServerForRunAsync(
            server, run, deferredCleanup, affinityServerId, definition, resolvedVars, organizationId, projectId, ct)
            .ConfigureAwait(false);
        if (server is null) return false;

        // Phase 2: the whole run executes in containers when isolation is set at the run level.
        // Container execution is Linux-only - the system scripts use the Linux variants and the
        // workspace is the in-container mount point (/w); the agent bind-mounts the run's host dir.
        var runIsolation = definition.Isolation;
        // A cleanup queued durably for an offline runner never waits: the queue already holds it for that runner.
        if (await RejectsServerAsync(
                runId, systemSteps, resolvedVars, server, runIsolation, wait, mayWait: !deferredCleanup, affinityRunner, ct)
                .ConfigureAwait(false))
            return false;

        var isWindows = OsTypeHelper.IsWindows(server.OsType, server.OsDescription);
        var isContainer = runIsolation?.IsContainer == true;
        var useWindows = isWindows && !isContainer;

        var opensDeployment = PipelineDeploymentStages.OpensWithDeployment(definition);
        foreach (var step in systemSteps)
        {
            step.IsDeployment = opensDeployment && step.StageName == PipelineRunHelpers.SystemPrepareStage;
            step.ChangesHost = step.IsDeployment == true ? false : null;
            CreateSystemTask(
                runId, run, server, step, resolvedVars, secretKeys, runIsolation, hasRepo,
                isWindows, isContainer, useWindows, deferredCleanup);
        }

        await repo.SaveChangesAsync(ct).ConfigureAwait(false);
        if (deferredCleanup)
        {
            await audit.LogAsync(
                "QueuedDeferredPipelineCleanup",
                "PipelineRun",
                runId,
                $"Runner {server.Id}",
                ct).ConfigureAwait(false);
        }
        return !deferredCleanup;
    }

    // Null means the run cannot be dispatched (import pipeline with no eligible linked server).
    private async Task<Server?> ConstrainServerForRunAsync(
        Server server, PipelineRun run, bool deferredCleanup, int? affinityServerId, PipelineYamlDefinition definition,
        Dictionary<string, string> resolvedVars, int? organizationId, int? projectId, CancellationToken ct)
    {
        // R-11 (decision of 2026-11-10): an imported external pipeline runs only on servers linked to its project,
        // its checkout and cleanup included. Fail closed on any other server, the run's affinity runner too.
        if (run.Pipeline!.IsExternalImport)
        {
            var importServer = await ResolveImportServerAsync(
                server, deferredCleanup, affinityServerId, definition, resolvedVars, organizationId, projectId, ct).ConfigureAwait(false);
            if (importServer is null) return null;
            server = importServer;
        }
        // O-31b: the workspace's first runner is a fresh choice; it leaves a runner whose reboot window falls within
        // the run for another eligible one, so the whole run (which follows its workspace) runs clear of the reboot.
        // The scanners that follow the workspace of a candidate-triggered run need a runner reporting the backend's
        // scanner manifest: the workspace goes to one when one is online, and the reboot replacement stays among them.
        var scannersNeedManifest = PipelineWorkspaceRunnerStage.FollowersRunScanners(definition)
            && PipelineScannerManifestPlacement.RequiresBackendManifest(resolvedVars);
        if (affinityServerId is null && !deferredCleanup && (rebootPlacement is not null || scannersNeedManifest))
            server = await PlaceWorkspaceAsync(
                    server, run, definition, resolvedVars, organizationId, projectId, scannersNeedManifest, ct)
                .ConfigureAwait(false);
        return server;
    }

    private async Task<Server> PlaceWorkspaceAsync(
        Server server, PipelineRun run, PipelineYamlDefinition definition, Dictionary<string, string> resolvedVars,
        int? organizationId, int? projectId, bool scannersNeedManifest, CancellationToken ct)
    {
        var workspace = dispatchServers.ResolveEffectiveStageTarget(
            PipelineWorkspaceRunnerStage.For(definition, resolvedVars) ?? new PipelineStageDefinition(), resolvedVars);
        var candidates = await repo.FindCandidateTargetServerIdsAsync(
            workspace.Pool, workspace.Environment, workspace.Agent, OsTypeHelper.Parse(workspace.Os),
            organizationId, false, projectId, ct).ConfigureAwait(false);
        // R-11: an imported pipeline's replacement stays among its project's linked servers, like its first choice.
        if (run.Pipeline!.IsExternalImport && projectId is { } importProjectId)
        {
            var linked = await repo.GetProjectLinkedServerIdsAsync(importProjectId, ct).ConfigureAwait(false);
            candidates = [.. candidates.Where(linked.Contains)];
        }
        // The system steps run under the run-level isolation (CheckRunIsolationPolicy): a container run needs Docker, and
        // only a container run goes to a runner with a containers-only policy.
        var containerRun = definition.Isolation?.IsContainer == true;
        var needs = RunnerPlacementNeeds.Of(workspace, deploymentStage: false) with
        {
            ContainerIsolated = containerRun,
            RequireDocker = containerRun || PipelineStageDockerNeeds.RequiresDocker(workspace)
        };
        IReadOnlyCollection<int> eligible = candidates;
        if (scannersNeedManifest)
            (server, eligible) = await PipelineScannerManifestPlacement.PlaceAsync(repo, server, candidates, needs, ct)
                .ConfigureAwait(false);
        if (rebootPlacement is null) return server;
        return await rebootPlacement.AvoidRebootWindowAsync(
            server, eligible, needs, RunExpectedDuration.Of(run.PipelineId), ct).ConfigureAwait(false);
    }

    // Null means the run cannot be dispatched (no linked project, or no linked server to fall back on).
    private async Task<Server?> ResolveImportServerAsync(
        Server server, bool deferredCleanup, int? affinityServerId, PipelineYamlDefinition definition,
        Dictionary<string, string> resolvedVars, int? organizationId, int? projectId, CancellationToken ct)
    {
        if (projectId is not { } importProjectId) return null;
        if ((await repo.GetProjectLinkedServerIdsAsync(importProjectId, ct).ConfigureAwait(false)).Contains(server.Id))
            return server;
        if (deferredCleanup || affinityServerId is not null)
            return null;
        return await dispatchServers.ResolveProjectServerForTargetAsync(
            PipelineWorkspaceRunnerStage.For(definition, resolvedVars) ?? new PipelineStageDefinition(),
            resolvedVars, organizationId, false, importProjectId, ct).ConfigureAwait(false);
    }

    // Use run affinity if available - cleanup should run on the same server as prepare. A cleanup whose
    // affinity runner is offline is queued durably for it (DeferredCleanup); without affinity the
    // first stage's target, or any online runner, takes the system steps. The affinity runner comes with its O-36
    // maintenance state, read in the same statement.
    private async Task<(Server? Server, bool DeferredCleanup, OnlineRunner? AffinityRunner)> ResolveSystemServerAsync(
        int runId, List<PipelineStepRun> systemSteps, Dictionary<string, string> resolvedVars,
        PipelineYamlDefinition definition, int? organizationId, int? projectId, int? affinityServerId, CancellationToken ct)
    {
        var isCleanup = systemSteps.All(step => step.StageName == PipelineRunHelpers.SystemCleanupStage);
        var affinityRunner = affinityServerId is not null
            ? await repo.FindOnlineRunnerByIdAsync(affinityServerId.Value, ct: ct).ConfigureAwait(false)
            : null;
        var server = affinityRunner?.Server;
        if (isCleanup && affinityServerId is not null && server is null)
        {
            server = await repo.FindServerByIdAsync(affinityServerId.Value, ct).ConfigureAwait(false);
            if (server is null)
                return (null, false, null);
            logger.LogWarning(
                "Run {RunId} cleanup is queued durably for its offline affinity runner {ServerId}.",
                runId, affinityServerId.Value);
            return (server, true, null);
        }
        if (server is not null)
            return (server, false, affinityRunner);

        // PLAN-003: the first stage widened to what the stages that follow the workspace and may run need.
        var firstStageDef = PipelineWorkspaceRunnerStage.For(definition, resolvedVars);
        server = firstStageDef is not null
            ? await dispatchServers.ResolveServerForTargetAsync(firstStageDef, resolvedVars, organizationId, false, projectId, ct).ConfigureAwait(false)
            : await repo.FindAnyOnlineRunnerAsync(organizationId, ct: ct).ConfigureAwait(false);
        return (server, false, null);
    }

    // Fail-closed: never dispatch a system task to a runner the deployment target refuses, nor a
    // container-isolated system task (prepare/clone/cleanup) to a runner that can't honor the run-level
    // isolation contract. Without this the run would hard-fail late at the agent instead of being
    // blocked cleanly here with a readable reason.
    private async Task<bool> RejectsServerAsync(
        int runId, List<PipelineStepRun> systemSteps, Dictionary<string, string> resolvedVars, Server server,
        PipelineIsolationDefinition? runIsolation, SystemTaskDispatchWait? wait, bool mayWait, OnlineRunner? affinityRunner,
        CancellationToken ct)
    {
        var violation = PipelineDeploymentTargetGuard.ValidateServer(resolvedVars, server);
        if (mayWait && wait is not null
            && await FindDispatchWaitAsync(
                    runId, systemSteps.FirstOrDefault()?.StageName ?? PipelineRunHelpers.SystemPrepareStage, server, runIsolation,
                    affinityRunner, targetRefused: violation is not null, ct)
                .ConfigureAwait(false) is { } reason)
        {
            wait.Reason = reason;
            return true;
        }
        violation ??= CheckRunIsolationPolicy(server, runIsolation);
        if (violation is null)
            return false;
        // PLAN-003: a continue_on_error cleanup refused here is housekeeping that cannot run, not a failed run; the
        // planner skips it with this reason. The scheduler's cleanup of a failed run (no wait) still fails as before.
        if (wait is not null && systemSteps.All(step => step.StageName == PipelineRunHelpers.SystemCleanupStage && step.ContinueOnError))
        {
            logger.LogWarning("Run {RunId} cleanup refused by runner {ServerId}: {Reason}", runId, server.Id, violation);
            wait.CleanupRefusal = violation;
            return true;
        }
        await finalizer.FailRunWithUnmatchedStagesAsync(runId, [violation], systemSteps, ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>Why the system steps wait for this runner instead of being dispatched to it now; null when they need not.</summary>
    private async Task<string?> FindDispatchWaitAsync(
        int runId, string stageName, Server server, PipelineIsolationDefinition? runIsolation, OnlineRunner? affinityRunner,
        bool targetRefused, CancellationToken ct)
    {
        // O-36: the system steps of a run wait while the runner applies its system updates before a reboot, as its stages do.
        if (await IsUnderMaintenanceAsync(server, affinityRunner, ct).ConfigureAwait(false))
            return PipelineReadyStageServerSelector.MaintenanceWait(stageName, server);
        // D21-28: nor while the runner's scheduled reboot is due or under way, bounded; the run of a production deployment
        // already under way there goes on.
        if (rebootProgress is not null
            && await rebootProgress.FindRebootWaitAsync(server.Id, ct, runId).ConfigureAwait(false) is { } rebootWait)
            return $"Stage '{stageName}' {rebootWait}";
        // R-61: a runner whose agent just restarted reports Docker late; the system steps wait for it within
        // RunnerDockerStartupWait.Window instead of failing the run. Not on a runner the deployment target refuses anyway.
        return targetRefused
            ? null
            : RunnerDockerStartupWait.DescribeForRun(
                stageName, runIsolation, server, restartRegistry?.Find(server.Id), timeProvider.GetUtcNow().UtcDateTime);
    }

    /// <summary>O-36: the state read with the affinity runner when the system steps go to that runner, otherwise one read.</summary>
    private Task<bool> IsUnderMaintenanceAsync(Server server, OnlineRunner? affinityRunner, CancellationToken ct) =>
        affinityRunner is not null && affinityRunner.Server.Id == server.Id
            ? Task.FromResult(affinityRunner.UnderMaintenance)
            : repo.IsUnderMaintenanceAsync(server.Id, ct);

    private void CreateSystemTask(
        int runId,
        PipelineRun run,
        Server server,
        PipelineStepRun step,
        Dictionary<string, string> resolvedVars,
        HashSet<string> secretKeys,
        PipelineIsolationDefinition? runIsolation,
        bool hasRepo,
        bool isWindows,
        bool isContainer,
        bool useWindows,
        bool deferredCleanup)
    {
        var isPrepare = step.StageName == PipelineRunHelpers.SystemPrepareStage;
        step.ServerId = server.Id;
        var workspace = ResolveSystemWorkspace(runId, resolvedVars, isWindows, isContainer);
        resolvedVars["WORKSPACE"] = workspace;
        var command = BuildSystemCommand(workspace, isPrepare, hasRepo, useWindows);

        // The clone reads the repository, the commit, the history depth and the clone credentials the control plane
        // mints; the cleanup reads the workspace. Neither reads a Vault secret, so none is handed over.
        var taskVars = PipelineTypedStepSecrets.WithoutSecrets(resolvedVars, secretKeys);
        if (isPrepare && hasRepo)
        {
            if (MirrorCloneUrl.IsCurrentInternalClone(configuration, run.RepositoryUrl))
                taskVars = AddCloneCredentials(runId, run, taskVars);
            else
            {
                taskVars.Remove("GIT_USERNAME");
                taskVars.Remove("GIT_PASSWORD");
            }
        }

        var task = new ServerTask
        {
            ServerId = server.Id,
            Name = step.StepName,
            Command = command,
            PipelineRunId = runId,
            PipelineStepRunId = deferredCleanup ? null : step.Id,
            IsDeferredCleanup = deferredCleanup,
            EnvironmentVariables = TaskEnvProtection.Protect(
                encryption, deferredCleanup ? "{}" : JsonSerializer.Serialize(taskVars)),
            TimeoutSeconds = isPrepare
                ? PipelineCommandBuilder.PrepareTimeoutSeconds
                : PipelineCommandBuilder.CleanupTimeoutSeconds
        };
        foreach (var warning in ApplyContainerIsolation(task, runIsolation))
            logger.LogWarning("Run {RunId} step '{Step}': {Warning}", runId, step.StepName, warning);
        repo.TrackTask(task);
        if (deferredCleanup)
            finalizer.MarkStepsAs([step], TaskExecutionStatus.Failed);
        else
            MarkStepDispatched(step, task);
    }

    private static string ResolveSystemWorkspace(
        int runId, IReadOnlyDictionary<string, string> variables, bool isWindows, bool isContainer)
    {
        if (isContainer) return ContainerWorkspace;
        var workspace = variables.GetValueOrDefault("WORKSPACE", "");
        return isWindows || string.IsNullOrEmpty(workspace)
            ? PipelineCommandBuilder.GetDefaultWorkspace(runId, isWindows)
            : workspace;
    }

    private static string BuildSystemCommand(
        string workspace, bool isPrepare, bool hasRepo, bool useWindows)
    {
        if (!isPrepare)
            return useWindows
                ? PipelineCommandBuilder.BuildWindowsCleanupCommand(workspace)
                : PipelineCommandBuilder.BuildLinuxCleanupCommand(workspace);
        if (hasRepo)
            return useWindows
                ? PipelineCommandBuilder.BuildWindowsCloneCommand(workspace)
                : PipelineCommandBuilder.BuildLinuxCloneCommand(workspace);
        return useWindows
            ? PipelineCommandBuilder.BuildWindowsPrepareCommand(workspace)
            : PipelineCommandBuilder.BuildLinuxPrepareCommand(workspace);
    }

    private Dictionary<string, string> AddCloneCredentials(
        int runId,
        PipelineRun run,
        Dictionary<string, string> resolvedVars)
    {
        if (run.Pipeline?.ProjectId is not { } projectId)
            throw new InvalidOperationException(
                $"Pipeline run {runId} has a repository snapshot but no owning project.");
        var (gitUser, gitPass) = GitRunCloneToken.Mint(
            configuration, runId, projectId,
            timeProvider.GetUtcNow().UtcDateTime, GitRunCloneToken.DefaultTtl);
        secretMasking.RegisterRuntimeSecret(runId, gitPass);
        return new Dictionary<string, string>(resolvedVars, StringComparer.OrdinalIgnoreCase)
        {
            ["GIT_USERNAME"] = gitUser,
            ["GIT_PASSWORD"] = gitPass
        };
    }

    // In-container mount point for the run workspace. The agent bind-mounts the run's host directory
    // here, so every container-isolated step sees the cloned source at the same path regardless of
    // where the agent stores it on the host.
    /// <summary>The in-container mount point the agent bind-mounts the run's host directory onto.</summary>
    public const string ContainerWorkspace = "/w";

    public async Task<bool> DispatchCleanupIfPendingAsync(int runId, CancellationToken ct)
    {
        var pendingCleanup = await repo.GetPendingStepRunsAsync(runId, ct).ConfigureAwait(false);
        var cleanupSteps = pendingCleanup.Where(s => s.StageName == PipelineRunHelpers.SystemCleanupStage).ToList();
        if (cleanupSteps.Count == 0) return false;

        // A failure can complete in parallel with an already-dispatched always()/failed() handler.
        // That handler is no longer Pending, so TryContinueWithFailureHandlersAsync cannot see it.
        // Never purge its workspace underneath it: its completion will re-enter this scheduler.
        if (await repo.HasAnyRunningStepInRunAsync(runId, ct).ConfigureAwait(false))
            return true;

        var run = await repo.GetPipelineRunWithPipelineAsync(runId, ct).ConfigureAwait(false);
        if (run?.Pipeline is null) return false;

        var definition = definitions.Parse(run);
        if (definition is null) return false;

        var (resolvedVars, secretKeys) = await variableResolver
            .ResolveFullVariablesWithSecretsForRunAsync(run, definition, ct).ConfigureAwait(false);
        if (await CreateSystemTasksAsync(
                runId, cleanupSteps, resolvedVars, secretKeys, definition, null, null, [], ct, run).ConfigureAwait(false))
            return true;

        if (!await finalizer.IsRunActiveAsync(runId, ct).ConfigureAwait(false)) return false;
        finalizer.MarkStepsAs(cleanupSteps, TaskExecutionStatus.Failed);
        await repo.SaveChangesAsync(ct).ConfigureAwait(false);
        await repo.AppendRunWarningsAsync(runId,
            [PipelineProblem.Of(
                PipelineProblemCodes.SystemCleanupAwaitsRunner,
                "System cleanup is queued for the original affinity runner; its workspace requires reconciliation when that runner returns online.")
                .ToStored()],
            ct).ConfigureAwait(false);
        return false;
    }
}
