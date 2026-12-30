// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Pipelines;

/// <summary>
/// Runner and deploy-target selection for a stage: the online server a selector (agent, pool,
/// environment, id) resolves to, the full candidate set the same rules allow, and the agent facts the
/// launch preflight checks them against. The port of the dispatch resolver, the ready-stage server
/// selector and the scanner manifest preflight (audit AUD-07). <see cref="IPipelineRepository"/>
/// composes it and delegates to the same queries.
/// </summary>
public interface IPipelineRunnerTargetReader
{
    // The optional requiredOs filters candidates to a single OS family (pipeline `os:` typing).
    // OsType.Unknown means "no constraint" - the pre-typing behavior.
    Task<Server?> FindOnlineServerByAgentAsync(string agent, OsType requiredOs = OsType.Unknown, CancellationToken ct = default);
    Task<Server?> FindOnlineServerByAgentInOrganizationAsync(string agent, OsType requiredOs, int organizationId, CancellationToken ct = default);

    Task<Server?> FindOnlineServerInPoolAsync(string poolName, OsType requiredOs = OsType.Unknown, CancellationToken ct = default);
    Task<Server?> FindOnlineServerInPoolInOrganizationAsync(string poolName, OsType requiredOs, int organizationId, CancellationToken ct = default);

    /// <summary>Neighbour of BACK-018: the environment is read in <paramref name="projectId"/> (its own,
    /// then a shared one), never another project's homonym; the same for every environment selector below.</summary>
    Task<Server?> FindOnlineServerInEnvironmentAsync(string environmentName, int? projectId, OsType requiredOs = OsType.Unknown, CancellationToken ct = default);
    Task<Server?> FindOnlineServerInEnvironmentInOrganizationAsync(string environmentName, OsType requiredOs, int organizationId, int? projectId, CancellationToken ct = default);

    /// <summary>Any online pipeline-runner, scoped to <paramref name="organizationId"/> when given.
    /// Always-runnable fallback when a stage's specific selector matches nothing.</summary>
    Task<Server?> FindAnyOnlineRunnerAsync(int? organizationId, OsType requiredOs = OsType.Unknown, CancellationToken ct = default);

    /// <summary>Cross-agent deploy targeting (fail-closed): pool > environment > agent precedence over
    /// DeploymentTargetAvailable servers only, with a deploy-capable org fallback. Never a plain runner.</summary>
    Task<Server?> FindOnlineDeployTargetAsync(string? pool, string? environment, string? agent, OsType requiredOs, int? organizationId, int? projectId, CancellationToken ct = default);
    /// <summary>Returns every server that the stage resolver can select, using the same selector,
    /// organization, OS and deploy-capability rules as execution.</summary>
    Task<List<int>> FindCandidateTargetServerIdsAsync(string? pool, string? environment, string? agent, OsType requiredOs, int? organizationId, bool deploymentStage, int? projectId, CancellationToken ct = default);
    /// <summary>The servers <see cref="FindCandidateTargetServerIdsAsync"/> would return for a pipeline (non-deploy) stage
    /// were their pipeline-runner gate on, with who turned it off; sorted by name. Only explains an empty candidate set.</summary>
    Task<DisabledRunnerCandidate[]> FindDisabledRunnerCandidatesAsync(string? pool, string? environment, string? agent, OsType requiredOs, int? organizationId, int? projectId, CancellationToken ct = default);
    Task<Server?> FindOnlineServerByIdAsync(int serverId, OsType requiredOs = OsType.Unknown, CancellationToken ct = default);
    /// <summary>O-36: <see cref="FindOnlineServerByIdAsync"/> with the runner's maintenance state
    /// (<see cref="IsUnderMaintenanceAsync"/>) read in the same statement; null when the runner is not online.</summary>
    Task<OnlineRunner?> FindOnlineRunnerByIdAsync(int serverId, OsType requiredOs = OsType.Unknown, CancellationToken ct = default);
    /// <summary>PLAN-002 (ADR-065): the first of <paramref name="serverIds"/> that is online, of the OS, able to take the
    /// stage (a pipeline runner, or a deployment target for a deploy stage) and reports Docker; null when none does.</summary>
    Task<Server?> FindOnlineDockerServerAmongAsync(IReadOnlyCollection<int> serverIds, OsType requiredOs, bool deploymentStage, CancellationToken ct = default);
    /// <summary>PLAN-003 L51: those of <paramref name="serverIds"/> that run a POSIX shell step under bash
    /// (<see cref="RunnerDemands.SatisfiesPosixShell"/>: Linux, or a reported Git for Windows bash), online or not.</summary>
    Task<List<int>> FilterPosixShellServerIdsAsync(IReadOnlyCollection<int> serverIds, CancellationToken ct = default);
    /// <summary>PLAN-003 L51: the least busy of <paramref name="serverIds"/> that is online, of the OS, able to take the
    /// stage, runs a POSIX shell step under bash, and reports Docker when <paramref name="requireDocker"/>; null when none.</summary>
    Task<Server?> FindOnlinePosixShellServerAmongAsync(IReadOnlyCollection<int> serverIds, OsType requiredOs, bool deploymentStage, bool requireDocker, CancellationToken ct = default);
    /// <summary>O-31b: the least busy of <paramref name="serverIds"/> that can take a stage with these needs now
    /// (<see cref="RunnerLoadOrdering.WhereAvailableFor"/>); null when none can.</summary>
    Task<Server?> FindOnlineRunnerAmongAsync(IReadOnlyCollection<int> serverIds, RunnerPlacementNeeds needs, CancellationToken ct = default);
    /// <summary>O-31b: those of <paramref name="serverIds"/> that can take a stage with these needs now
    /// (<see cref="RunnerLoadOrdering.WhereAvailableFor"/>), for the reboot-window guard.</summary>
    Task<List<int>> FilterAvailableRunnerIdsAsync(IReadOnlyCollection<int> serverIds, RunnerPlacementNeeds needs, CancellationToken ct = default);
    /// <summary>R-11: whether the run belongs to a pipeline imported from an external repository mirror, which runs
    /// only on the servers linked to its project.</summary>
    Task<bool> IsExternalImportRunAsync(int runId, CancellationToken ct = default);
    /// <summary>R-11: the servers linked to the project (its project-server rows that name a server).</summary>
    Task<List<int>> GetProjectLinkedServerIdsAsync(int projectId, CancellationToken ct = default);
    /// <summary>O-36: whether the server is under maintenance: a system update order before its reboot is queued, assigned
    /// or running there. No stage, system stage included, is dispatched to it meanwhile; the run waits.</summary>
    Task<bool> IsUnderMaintenanceAsync(int serverId, CancellationToken ct = default);
    /// <summary>skip_without_agent: whether a runner of <paramref name="os"/> is online, busy or not
    /// (<see cref="RunnerLoadOrdering.WhereOnlinePipelineRunner"/>), in the organization when one is given and among the
    /// servers linked to <paramref name="linkedProjectId"/> when one is given.</summary>
    Task<bool> HasOnlinePipelineRunnerAsync(OsType os, int? organizationId, int? linkedProjectId, CancellationToken ct = default);
    /// <summary>skip_without_agent: the runners that <see cref="HasOnlinePipelineRunnerAsync"/> would count if they were online.</summary>
    Task<List<int>> FindAbsentPipelineRunnerIdsAsync(OsType os, int? organizationId, int? linkedProjectId, CancellationToken ct = default);
    /// <summary>R-11: <see cref="FindAnyOnlineRunnerAsync"/> restricted to the servers linked to the project.</summary>
    Task<Server?> FindAnyOnlineProjectRunnerAsync(int projectId, int? organizationId, OsType requiredOs = OsType.Unknown, CancellationToken ct = default);
    /// <summary>The last reported agent facts of the named servers, for the launch preflight.</summary>
    Task<List<PipelineRunnerFacts>> GetRunnerFactsAsync(IReadOnlyCollection<int> serverIds, CancellationToken ct = default);
}
