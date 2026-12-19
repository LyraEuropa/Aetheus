// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Pipelines;

/// <summary>
/// Answers "which server does this stage run on, and may it?" - the selector resolution (P-04 / P-01),
/// the fail-closed deploy policy, and the human-readable reasons a run shows when nothing matches.
/// </summary>
public interface IPipelineDispatchServerResolver
{
    /// <summary>True when the stage contains a native cross-agent <c>type: deploy</c> step.</summary>
    bool StageHasDeployStep(PipelineStageDefinition stageDef);

    /// <summary>
    /// Resolves the server for a stage, honouring a run-scoped local deployment target when one is set.
    /// Returns <c>null</c> when no server satisfies the stage's selectors.
    /// </summary>
    /// <param name="projectId">The run's project: an <c>environment:</c> selector is read in it (own, then
    /// shared), never in another project's homonym (neighbour of BACK-018).</param>
    Task<Server?> ResolveServerForTargetAsync(
        PipelineStageDefinition stageDef,
        IReadOnlyDictionary<string, string> resolvedVars,
        int? organizationId,
        bool deploymentStage,
        int? projectId,
        CancellationToken ct);

    /// <summary>
    /// R-11 (decision of 2026-11-10): <see cref="ResolveServerForTargetAsync"/> for a pipeline imported from an
    /// external repository mirror, which runs only on the servers linked to <paramref name="projectId"/>. A stage
    /// without a selector takes the least busy online runner linked to the project; a server any other selector
    /// resolves to is accepted only when it is linked to the project. Returns <c>null</c> otherwise.
    /// </summary>
    Task<Server?> ResolveProjectServerForTargetAsync(
        PipelineStageDefinition stageDef,
        IReadOnlyDictionary<string, string> resolvedVars,
        int? organizationId,
        bool deploymentStage,
        int projectId,
        CancellationToken ct);

    /// <summary>
    /// The stage as the selectors should actually be read: a run-scoped local deployment target
    /// replaces pool/environment/agent. Callers that query candidate servers themselves need it.
    /// </summary>
    PipelineStageDefinition ResolveEffectiveStageTarget(
        PipelineStageDefinition stageDef,
        IReadOnlyDictionary<string, string> resolvedVars);

    /// <summary>The reason to show when no runner matched.</summary>
    string BuildNoServerReason(string stageName, PipelineStageDefinition stageDef);

    /// <summary>The reason to show when the parameter that names the stage's target is empty, so no
    /// target is chosen: no agent was searched, and none could be missing.</summary>
    string BuildEmptyTargetParameterReason(string stageName, string parameterName);

    /// <summary>The reason a launch is refused when the parameter that names a stage's target is empty:
    /// the stage would otherwise run on whichever runner is online first.</summary>
    string BuildEmptyTargetParameterRefusal(string stageName, string parameterName);

    /// <summary>The reason to show when no deployment-capable agent matched.</summary>
    string BuildNoDeployTargetReason(string stageName, PipelineStageDefinition stageDef);

    /// <summary>The policy violation to show when a deploy stage landed on a non-deployment target,
    /// or <c>null</c> when the pairing is allowed.</summary>
    string? CheckDeploymentPolicy(string stageName, bool stageHasDeploy, Server server);
}

/// <summary>
/// Server resolution for stage dispatch, extracted from <see cref="PipelineRunService"/>. It reads the
/// repository and returns a server or a reason; it never mutates a run, which is why it moved out whole.
/// </summary>
public sealed class PipelineDispatchServerResolver(IPipelineRunnerTargetReader repo) : IPipelineDispatchServerResolver
{
    // Human-readable fail-closed reason. Explicit selectors never broaden to another runner.
    public string BuildNoServerReason(string stageName, PipelineStageDefinition stageDef)
        => NoServerProblem(stageName, stageDef).English;

    /// <summary><see cref="BuildNoServerReason"/> as a launch problem the front can translate.</summary>
    internal static PipelineProblem NoServerProblem(string stageName, PipelineStageDefinition stageDef)
    {
        var target = DescribeTarget(stageDef);
        var osNote = DescribeRequirements(stageDef);
        return PipelineProblem.Of(
            PipelineProblemCodes.NoRunnerForStage,
            $"Stage '{stageName}': no online pipeline runner available in the organization (requested {target}{osNote}).",
            ("stage", stageName), ("selector", DescribeSelector(stageDef)));
    }

    public string BuildEmptyTargetParameterReason(string stageName, string parameterName)
        => $"Stage '{stageName}': parameter '{parameterName}' is empty, so no server is chosen for it.";

    public string BuildEmptyTargetParameterRefusal(string stageName, string parameterName)
        => EmptyTargetParameterProblem(stageName, parameterName).English;

    /// <summary><see cref="BuildEmptyTargetParameterRefusal"/> as a launch problem the front can translate.</summary>
    internal static PipelineProblem EmptyTargetParameterProblem(string stageName, string parameterName)
        => PipelineProblem.Of(
            PipelineProblemCodes.EmptyTargetParameter,
            $"Stage '{stageName}': parameter '{parameterName}' is empty, so no server is chosen for it. "
            + $"The launch is refused instead of running the stage on any available runner: choose a value for '{parameterName}'.",
            ("stage", stageName), ("parameter", parameterName));

    // Only the native cross-agent `type: deploy` operation requires the deployment module.
    // `execution_role: deploy` is a workload classification used by deployment-only runners; shell,
    // artifact and other ordinary pipeline steps still require a pipeline runner, not the unrelated
    // cross-agent deploy helper installed by `--module deployment`.
    public bool StageHasDeployStep(PipelineStageDefinition stageDef) => HasDeployStep(stageDef);

    /// <summary>The static form of <see cref="StageHasDeployStep"/>.</summary>
    internal static bool HasDeployStep(PipelineStageDefinition stageDef)
        => stageDef.Steps.Any(s => string.Equals(s.Type, "deploy", StringComparison.OrdinalIgnoreCase));

    public string BuildNoDeployTargetReason(string stageName, PipelineStageDefinition stageDef)
        => NoDeployTargetProblem(stageName, stageDef).English;

    /// <summary><see cref="BuildNoDeployTargetReason"/> as a launch problem the front can translate.</summary>
    internal static PipelineProblem NoDeployTargetProblem(string stageName, PipelineStageDefinition stageDef)
    {
        var target = DescribeTarget(stageDef);
        var osNote = DescribeRequirements(stageDef);
        return PipelineProblem.Of(
            PipelineProblemCodes.NoDeployTargetForStage,
            $"Deploy stage '{stageName}': no online deployment-capable agent available (requested {target}{osNote}). "
            + "Install an agent with --module deployment, or target a host that has the deployment capability.",
            ("stage", stageName), ("selector", DescribeSelector(stageDef)));
    }

    // Fail-closed deploy policy (mirrors CheckIsolationPolicy): a deploy stage may only run on a
    // server whose deployment capability is present. Returns a concrete reason on violation, else null.
    public string? CheckDeploymentPolicy(string stageName, bool stageHasDeploy, Server server)
        => stageHasDeploy && !server.DeploymentTargetAvailable
            ? $"Deploy stage '{stageName}': server '{server.Name}' is not a deployment target (missing the deployment capability)."
            : null;

    public async Task<Server?> ResolveServerForTargetAsync(
        PipelineStageDefinition stageDef, IReadOnlyDictionary<string, string> resolvedVars,
        int? organizationId, bool deploymentStage, int? projectId, CancellationToken ct)
    {
        var effectiveStage = ResolveEffectiveStageTarget(stageDef, resolvedVars);
        var server = deploymentStage
            ? await repo.FindOnlineDeployTargetAsync(
                effectiveStage.Pool, effectiveStage.Environment, effectiveStage.Agent,
                OsTypeHelper.Parse(effectiveStage.Os), organizationId, projectId, ct).ConfigureAwait(false)
            : await ResolveServerAsync(effectiveStage, organizationId, projectId, ct).ConfigureAwait(false);
        server = await PreferDockerAsync(
            effectiveStage, server, organizationId, deploymentStage, projectId, allowedServerIds: null, ct).ConfigureAwait(false);
        server = await PreferPosixShellAsync(
            effectiveStage, server, organizationId, deploymentStage, projectId, allowedServerIds: null, ct).ConfigureAwait(false);
        return await PreferScannerManifestAsync(
            effectiveStage, server, resolvedVars, organizationId, deploymentStage, projectId, allowedServerIds: null, ct).ConfigureAwait(false);
    }

    public async Task<Server?> ResolveProjectServerForTargetAsync(
        PipelineStageDefinition stageDef, IReadOnlyDictionary<string, string> resolvedVars,
        int? organizationId, bool deploymentStage, int projectId, CancellationToken ct)
    {
        var effectiveStage = ResolveEffectiveStageTarget(stageDef, resolvedVars);
        Server? server;
        if (!deploymentStage && !HasExplicitSelector(effectiveStage))
            server = await repo.FindAnyOnlineProjectRunnerAsync(
                projectId, organizationId, OsTypeHelper.Parse(effectiveStage.Os), ct).ConfigureAwait(false);
        else
        {
            server = deploymentStage
                ? await repo.FindOnlineDeployTargetAsync(
                    effectiveStage.Pool, effectiveStage.Environment, effectiveStage.Agent,
                    OsTypeHelper.Parse(effectiveStage.Os), organizationId, projectId, ct).ConfigureAwait(false)
                : await ResolveServerAsync(effectiveStage, organizationId, projectId, ct).ConfigureAwait(false);
            if (server is not null
                && !(await repo.GetProjectLinkedServerIdsAsync(projectId, ct).ConfigureAwait(false)).Contains(server.Id))
                server = null;
        }
        if (server is null) return null;
        var needsManifest = NeedsBackendScannerManifest(effectiveStage, resolvedVars);
        if (!NeedsAnotherRunner(effectiveStage, server) && !needsManifest)
            return server;
        var linked = await repo.GetProjectLinkedServerIdsAsync(projectId, ct).ConfigureAwait(false);
        server = await PreferDockerAsync(
            effectiveStage, server, organizationId, deploymentStage, projectId, linked, ct).ConfigureAwait(false);
        server = await PreferPosixShellAsync(
            effectiveStage, server, organizationId, deploymentStage, projectId, linked, ct).ConfigureAwait(false);
        return await PreferScannerManifestAsync(
            effectiveStage, server, resolvedVars, organizationId, deploymentStage, projectId, linked, ct).ConfigureAwait(false);
    }

    // A scanner stage of a candidate-triggered run (PipelineScannerManifestPlacement).
    private static bool NeedsBackendScannerManifest(
        PipelineStageDefinition effectiveStage, IReadOnlyDictionary<string, string> resolvedVars) =>
        PipelineStageDockerNeeds.FirstScannerStep(effectiveStage) is not null
        && PipelineScannerManifestPlacement.RequiresBackendManifest(resolvedVars);

    /// <summary>
    /// A scanner stage of a candidate-triggered run goes to a runner reporting the scanner manifest this backend embeds
    /// when one of the servers its selector allows is online (<see cref="PipelineScannerManifestPlacement"/>): the
    /// launch preflight admitted the run on that runner, and the scanner task factory refuses any other. The first
    /// choice stays when it reports the manifest, when the stage runs no scanner or the run needs no candidate manifest,
    /// and when no allowed runner reporting it is online (the factory then refuses the step as before).
    /// </summary>
    private async Task<Server?> PreferScannerManifestAsync(
        PipelineStageDefinition effectiveStage, Server? chosen, IReadOnlyDictionary<string, string> resolvedVars,
        int? organizationId, bool deploymentStage, int? projectId, IReadOnlyCollection<int>? allowedServerIds,
        CancellationToken ct)
    {
        if (chosen is null || !NeedsBackendScannerManifest(effectiveStage, resolvedVars)
            || PipelineScannerManifestPlacement.ReportsBackendManifest(chosen.ScannerCapabilitiesJson))
            return chosen;
        var candidates = await repo.FindCandidateTargetServerIdsAsync(
            effectiveStage.Pool, effectiveStage.Environment, effectiveStage.Agent, OsTypeHelper.Parse(effectiveStage.Os),
            organizationId, deploymentStage, projectId, ct).ConfigureAwait(false);
        if (allowedServerIds is not null) candidates = candidates.Where(allowedServerIds.Contains).ToList();
        var (server, _) = await PipelineScannerManifestPlacement.PlaceAsync(
            repo, chosen, candidates, RunnerPlacementNeeds.Of(effectiveStage, deploymentStage), ct).ConfigureAwait(false);
        return server;
    }

    // The first choice misses Docker or the POSIX shell the stage needs (PLAN-002, PLAN-003 L51).
    private static bool NeedsAnotherRunner(PipelineStageDefinition effectiveStage, Server server) =>
        !server.DockerAvailable && PipelineStageDockerNeeds.RequiresDocker(effectiveStage)
        || !PipelineStagePosixShellNeeds.IsMetBy(effectiveStage, server);

    /// <summary>
    /// PLAN-003 L51: a stage that demands <c>shell.posix</c> goes only to a runner that runs its shell steps under bash
    /// (a Linux agent, or a Windows agent that reports Git for Windows' bash). The first choice is kept when it does;
    /// otherwise the least busy online one among the servers its selector allows (Docker kept when the stage needs it).
    /// With none online the result is null, so the stage waits while such a runner is configured and fails as unmatched
    /// when none is (<see cref="PipelineReadyStageServerSelector"/> narrows its candidates the same way): a POSIX script
    /// is never handed to PowerShell.
    /// </summary>
    private async Task<Server?> PreferPosixShellAsync(
        PipelineStageDefinition effectiveStage, Server? chosen, int? organizationId, bool deploymentStage,
        int? projectId, IReadOnlyCollection<int>? allowedServerIds, CancellationToken ct)
    {
        if (chosen is null || PipelineStagePosixShellNeeds.IsMetBy(effectiveStage, chosen))
            return chosen;
        var os = OsTypeHelper.Parse(effectiveStage.Os);
        var candidates = await repo.FindCandidateTargetServerIdsAsync(
            effectiveStage.Pool, effectiveStage.Environment, effectiveStage.Agent, os, organizationId,
            deploymentStage, projectId, ct).ConfigureAwait(false);
        if (allowedServerIds is not null) candidates = candidates.Where(allowedServerIds.Contains).ToList();
        if (candidates.Count == 0) return null;
        return await repo.FindOnlinePosixShellServerAmongAsync(
            candidates, os, deploymentStage, PipelineStageDockerNeeds.RequiresDocker(effectiveStage), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// PLAN-002 (ADR-065): a stage that needs Docker (<see cref="PipelineStageDockerNeeds.RequiresDocker"/>: a scanner
    /// step or <c>isolation: container</c>) goes only to an agent that reports Docker when one of the servers its
    /// selector allows does. The first choice is kept when it already reports Docker, when the stage needs no Docker,
    /// or when no allowed server reports Docker: the placement then refuses it as before, or waits for a runner whose
    /// agent has just restarted (<see cref="RunnerDockerStartupWait"/>, R-61). The alternative stays inside the same
    /// selector, organization, OS and capability rules (<see cref="IPipelineRunnerTargetReader.FindCandidateTargetServerIdsAsync"/>),
    /// and inside <paramref name="allowedServerIds"/> when given (R-11 imported pipelines).
    /// </summary>
    private async Task<Server?> PreferDockerAsync(
        PipelineStageDefinition effectiveStage, Server? chosen, int? organizationId, bool deploymentStage,
        int? projectId, IReadOnlyCollection<int>? allowedServerIds, CancellationToken ct)
    {
        if (chosen is null || chosen.DockerAvailable || !PipelineStageDockerNeeds.RequiresDocker(effectiveStage))
            return chosen;
        var os = OsTypeHelper.Parse(effectiveStage.Os);
        var candidates = await repo.FindCandidateTargetServerIdsAsync(
            effectiveStage.Pool, effectiveStage.Environment, effectiveStage.Agent, os, organizationId,
            deploymentStage, projectId, ct).ConfigureAwait(false);
        if (allowedServerIds is not null) candidates = candidates.Where(allowedServerIds.Contains).ToList();
        if (candidates.Count == 0) return chosen;
        return await repo.FindOnlineDockerServerAmongAsync(candidates, os, deploymentStage, ct).ConfigureAwait(false)
               ?? chosen;
    }

    internal static bool HasExplicitSelector(PipelineStageDefinition stageDef)
        => !string.IsNullOrEmpty(stageDef.Pool)
           || !string.IsNullOrEmpty(stageDef.Environment)
           || !string.IsNullOrEmpty(stageDef.Agent) && !stageDef.Agent.Equals("default", StringComparison.OrdinalIgnoreCase);

    // The two reason builders describe the same selector precedence; saying it once keeps them honest.
    private static string DescribeTarget(PipelineStageDefinition stageDef)
        => !string.IsNullOrEmpty(stageDef.Pool) ? $"pool '{stageDef.Pool}'"
            : !string.IsNullOrEmpty(stageDef.Environment) ? $"environment '{stageDef.Environment}'"
            : !string.IsNullOrEmpty(stageDef.Agent) ? $"agent '{stageDef.Agent}'"
            : "default";

    // The same selector for a translated sentence: the YAML keys themselves (pool:, environment:, agent:,
    // os:), which read the same in every language.
    private static string DescribeSelector(PipelineStageDefinition stageDef)
    {
        var selector = !string.IsNullOrEmpty(stageDef.Pool) ? $"pool: {stageDef.Pool}"
            : !string.IsNullOrEmpty(stageDef.Environment) ? $"environment: {stageDef.Environment}"
            : !string.IsNullOrEmpty(stageDef.Agent) ? $"agent: {stageDef.Agent}"
            : "agent: default";
        if (!string.IsNullOrEmpty(stageDef.Os)) selector = $"{selector}, os: {stageDef.Os}";
        return stageDef.Demands.Count > 0 ? $"{selector}, demands: {string.Join(", ", stageDef.Demands)}" : selector;
    }

    // The OS and the demands a stage asked for, as the English reasons say them (PLAN-003).
    private static string DescribeRequirements(PipelineStageDefinition stageDef)
    {
        var note = !string.IsNullOrEmpty(stageDef.Os) ? $", os '{stageDef.Os}'" : string.Empty;
        return stageDef.Demands.Count > 0 ? $"{note}, demands '{string.Join(", ", stageDef.Demands)}'" : note;
    }

    // P-04 / P-01: Server resolution - pool > environment > agent name. Explicit selectors are
    // fail-closed; only stages with no selector may use an organization-scoped runner fallback.
    private async Task<Server?> ResolveServerAsync(
        PipelineStageDefinition stageDef, int? organizationId, int? projectId, CancellationToken ct)
    {
        var requiredOs = OsTypeHelper.Parse(stageDef.Os);
        Server? server = null;

        if (!string.IsNullOrEmpty(stageDef.Pool))
            server = organizationId is { } poolOrg
                ? await repo.FindOnlineServerInPoolInOrganizationAsync(stageDef.Pool, requiredOs, poolOrg, ct).ConfigureAwait(false)
                : await repo.FindOnlineServerInPoolAsync(stageDef.Pool, requiredOs, ct).ConfigureAwait(false);
        else if (!string.IsNullOrEmpty(stageDef.Environment))
            server = organizationId is { } environmentOrg
                ? await repo.FindOnlineServerInEnvironmentInOrganizationAsync(stageDef.Environment, requiredOs, environmentOrg, projectId, ct).ConfigureAwait(false)
                : await repo.FindOnlineServerInEnvironmentAsync(stageDef.Environment, projectId, requiredOs, ct).ConfigureAwait(false);
        else if (!string.IsNullOrEmpty(stageDef.Agent) && !stageDef.Agent.Equals("default", StringComparison.OrdinalIgnoreCase))
            server = organizationId is { } agentOrg
                ? await repo.FindOnlineServerByAgentInOrganizationAsync(stageDef.Agent, requiredOs, agentOrg, ct).ConfigureAwait(false)
                : await repo.FindOnlineServerByAgentAsync(stageDef.Agent, requiredOs, ct).ConfigureAwait(false);

        // A globally named pool/environment/agent must never cross the pipeline's organization boundary.
        if (server is not null && organizationId is { } orgId && server.OrganizationId != orgId)
            server = null;

        var hasExplicitSelector = !string.IsNullOrEmpty(stageDef.Pool)
            || !string.IsNullOrEmpty(stageDef.Environment)
            || !string.IsNullOrEmpty(stageDef.Agent) && !stageDef.Agent.Equals("default", StringComparison.OrdinalIgnoreCase);
        if (hasExplicitSelector) return server;

        return await repo.FindAnyOnlineRunnerAsync(organizationId, requiredOs, ct).ConfigureAwait(false);
    }

    public PipelineStageDefinition ResolveEffectiveStageTarget(
        PipelineStageDefinition stageDef,
        IReadOnlyDictionary<string, string> resolvedVars)
    {
        if (resolvedVars.TryGetValue(PipelineDeploymentTargetGuard.TargetVariable, out var target)
            && target.Equals(PipelineDeploymentTargetGuard.Local, StringComparison.OrdinalIgnoreCase)
            && resolvedVars.TryGetValue(PipelineDeploymentTargetGuard.LocalAgentVariable, out var localAgent)
            && !string.IsNullOrWhiteSpace(localAgent))
        {
            return WithDemandedOs(stageDef with { Pool = null, Environment = null, Agent = localAgent.Trim() });
        }

        return WithDemandedOs(stageDef);
    }

    /// <summary>
    /// PLAN-003: the stage with the OS its demands pin written as its <c>os</c> (<see cref="RunnerDemands.EffectiveOs"/>),
    /// so every selector, candidate set and wait reads one OS requirement; <c>os: any</c> becomes no requirement.
    /// The same instance when nothing changes.
    /// </summary>
    internal static PipelineStageDefinition WithDemandedOs(PipelineStageDefinition stageDef)
    {
        var os = RunnerDemands.EffectiveOs(stageDef.Os, stageDef.Demands);
        return string.Equals(os, stageDef.Os, StringComparison.Ordinal) ? stageDef : stageDef with { Os = os };
    }
}
