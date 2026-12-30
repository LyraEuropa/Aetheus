// SPDX-License-Identifier: EUPL-1.2
using System.Linq.Expressions;
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Pipelines;

/// <summary>
/// The one place that says which runners can take work now, and in which order they get it: every load-ordered runner
/// choice of the resolver goes through <see cref="WhereAvailableRunner"/> before <see cref="OrderByRunnerLoad"/>, and the
/// O-31b replacement and reboot-window guard through <see cref="WhereAvailableFor"/>, which builds on it. A new reason for
/// a runner to be unavailable (O-36: a system update in progress) is added to <see cref="WhereAvailableRunner"/> once and
/// applies to all of them.
/// </summary>
internal static class RunnerLoadOrdering
{
    /// <summary>
    /// The servers that can take a stage now: online, enabled for the role (pipeline runner, or deployment target for a
    /// deploy stage), with an agent inside the protocol window that declares the capability and is not reserved for its
    /// own update (<see cref="AgentAssignmentQueryExtensions.WhereAgentCan"/>), and not busy with the system updates
    /// before its reboot (O-36, <see cref="UpdatingSystem"/>): a free choice goes to another runner. A stage bound to that
    /// server (workspace affinity, deployment target, named server) does not come through here and waits instead
    /// (<c>PipelineReadyStageServerSelector.ResolveAsync</c>).
    /// </summary>
    public static IQueryable<Server> WhereAvailableRunner(this IQueryable<Server> servers, bool deploymentStage) =>
        servers
            .Where(server => server.Status == ServerStatus.Online
                             && (deploymentStage ? server.DeploymentTargetAvailable : server.PipelineRunnerEnabled))
            .WhereAgentCan(deploymentStage ? AgentCapabilities.Deployment : AgentCapabilities.PipelineBuild)
            .Where(NotUpdatingSystem);

    /// <summary>
    /// The pipeline runners that are there, whether or not they can take a stage now: online and enabled, with an agent that
    /// can build, even one reserved for its own update or busy with its system updates. Tells an absent agent from a busy one
    /// (skip_without_agent), never chooses where a stage goes.
    /// </summary>
    public static IQueryable<Server> WhereOnlinePipelineRunner(this IQueryable<Server> servers) =>
        servers.WherePipelineRunner().Where(server => server.Status == ServerStatus.Online);

    /// <summary>The servers that may run pipelines, online or not: enabled as a runner, their agent able to build.</summary>
    public static IQueryable<Server> WherePipelineRunner(this IQueryable<Server> servers) =>
        servers
            .Where(server => server.PipelineRunnerEnabled)
            .WhereAgentSupports(AgentCapabilities.PipelineBuild);

    /// <summary>
    /// O-31b: <see cref="WhereAvailableRunner"/> narrowed to what a stage needs: its OS, Docker, a POSIX shell, and the
    /// containers-only policy of a runner (<see cref="Server.RequireContainerIsolation"/>), which takes only a
    /// container-isolated stage. The same checks the placement applies to its first choice
    /// (<see cref="PipelineRunHelpers.CheckIsolationPolicy"/>), so a replacement is never one the placement refuses.
    /// </summary>
    public static IQueryable<Server> WhereAvailableFor(this IQueryable<Server> servers, RunnerPlacementNeeds needs)
    {
        var query = servers.WhereAvailableRunner(needs.DeploymentStage)
            .Where(server => needs.Os == OsType.Unknown || server.OsType == needs.Os)
            .Where(server => !needs.RequireDocker || server.DockerAvailable)
            .Where(server => needs.ContainerIsolated || !server.RequireContainerIsolation);
        return needs.RequirePosixShell ? query.WherePosixShell() : query;
    }

    /// <summary>
    /// O-34 (user order of 2026-12-13): when several online runners can take a stage, the choice is fair. The runner with the
    /// least work in hand comes first: its tasks that are waiting to be claimed, claimed or running, not only the running
    /// ones. Counting only running tasks let every child run a candidate launches in the same pass land on one machine:
    /// the first child's tasks are still pending when the second child is placed, so both runners looked idle and the
    /// lowest id won each time. Between runners with as much work, the one given work least recently comes first (its
    /// newest task has the lowest id; a runner never given any comes before all), then the lowest id, so equal runners take
    /// turns instead of one of them taking everything. Indexed: <c>(ServerId, Status)</c> and the primary key.
    /// </summary>
    public static IOrderedQueryable<Server> OrderByRunnerLoad(this IQueryable<Server> servers, AppDbContext db) =>
        servers
            .OrderBy(server => db.Tasks.Count(task => task.ServerId == server.Id
                                                     && (task.Status == TaskExecutionStatus.Pending
                                                         || task.Status == TaskExecutionStatus.Assigned
                                                         || task.Status == TaskExecutionStatus.Running)))
            .ThenBy(server => db.Tasks.Where(task => task.ServerId == server.Id)
                                  .Max(task => (int?)task.Id) ?? 0)
            .ThenBy(server => server.Id);

    /// <summary>O-36 (findings G1 and G1-after-restart of 2026-12-13): the one rule of the system updates before a scheduled
    /// reboot. A server takes no stage while its <see cref="OperationKind.SystemUpdateBeforeReboot"/> task is queued,
    /// claimed or running, or while its agent's last reading says the update unit still runs
    /// (<see cref="Server.SystemUpdateRunning"/>: the order may have closed without a report, after an agent restart, while
    /// apt goes on): apt holds the dpkg lock and the reboot follows. Keep this the only place that says it.</summary>
    public static readonly Expression<Func<Server, bool>> UpdatingSystem = server =>
        server.SystemUpdateRunning
        || server.Tasks.Any(task => task.Operation == OperationKind.SystemUpdateBeforeReboot
                                    && (task.Status == TaskExecutionStatus.Pending
                                        || task.Status == TaskExecutionStatus.Assigned
                                        || task.Status == TaskExecutionStatus.Running));

    /// <summary>The negation of <see cref="UpdatingSystem"/>, built from it (one rule, not two).</summary>
    private static readonly Expression<Func<Server, bool>> NotUpdatingSystem =
        Expression.Lambda<Func<Server, bool>>(Expression.Not(UpdatingSystem.Body), UpdatingSystem.Parameters);

    /// <summary>O-36: the server with its <see cref="UpdatingSystem"/> state, both in the same statement (no second read
    /// for a runner loaded by id). Built from <see cref="UpdatingSystem"/> (one rule, not two).</summary>
    public static readonly Expression<Func<Server, OnlineRunner>> WithMaintenanceState =
        Expression.Lambda<Func<Server, OnlineRunner>>(
            Expression.New(
                typeof(OnlineRunner).GetConstructor([typeof(Server), typeof(bool)])!,
                UpdatingSystem.Parameters[0],
                UpdatingSystem.Body),
            UpdatingSystem.Parameters);

    /// <summary>O-36: whether the server is busy with its system updates (<see cref="UpdatingSystem"/>).</summary>
    public static Task<bool> IsUpdatingSystemAsync(this AppDbContext db, int serverId, CancellationToken ct) =>
        db.Servers.AsNoTracking().Where(server => server.Id == serverId).Where(UpdatingSystem).AnyAsync(ct);
}
