// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Servers;

/// <summary>A schedule with what its views need of its server, of its last order task and (O-36) whether its system-update
/// order task is still queued, claimed or running.</summary>
internal sealed record ServerRebootScheduleRow(
    ServerRebootSchedule Schedule, string ServerName, int OrganizationId, string? AgentCapabilitiesJson,
    TaskExecutionStatus? LastTaskStatus, DateTime? LastTaskCompletedAtUtc, string? LastTaskFailureReason,
    string? LastTaskFailureCode, bool UpdateTaskOpen);

/// <summary>What the agent last reported of the reboots a server decides by itself (recette R-11), as stored.</summary>
internal sealed record MachineRebootRow(int ServerId, string ServerName, string Json);

/// <summary>O-31: an enabled reboot schedule with the name and the OS of its server, for the reboot-window guard.</summary>
internal sealed record RebootScheduleSource(ServerRebootSchedule Schedule, string ServerName, OsType OsType, string OsDescription);

/// <summary>What the agent last reported of the jobs a server schedules by itself and of its time zone (recette R-27), as stored.</summary>
internal sealed record MachineJobsRow(int ServerId, string ServerName, string Json);

/// <summary>The reboot order task as the agent's confirmation reads it.</summary>
internal sealed record RebootOrderTaskRow(int TaskId, int ServerId, OperationKind Operation, TaskExecutionStatus Status, string EnvironmentVariables);

/// <summary>EF access of the server reboot schedules (recette R-8, option B of 2026-11-07).</summary>
internal interface IServerRebootRepository
{
    /// <summary>The tracked schedule of a server, or null.</summary>
    Task<ServerRebootSchedule?> FindAsync(int serverId, CancellationToken ct);

    Task<ServerRebootScheduleRow?> GetRowAsync(int serverId, CancellationToken ct);

    /// <summary>The schedules of an organization, limited to <paramref name="serverIds"/> (null: no restriction).</summary>
    Task<List<ServerRebootScheduleRow>> GetRowsAsync(int organizationId, IReadOnlyCollection<int>? serverIds, CancellationToken ct);

    /// <summary>The stored readings of the reboots the machines decide by themselves, for the servers of an organization that
    /// have one, limited to <paramref name="serverIds"/> (null: no restriction).</summary>
    Task<List<MachineRebootRow>> GetMachineRebootsAsync(int organizationId, IReadOnlyCollection<int>? serverIds, CancellationToken ct);

    /// <summary>The stored readings of the jobs the machines schedule by themselves (recette R-27), for the servers of an
    /// organization that have one, limited to <paramref name="serverIds"/> (null: no restriction).</summary>
    Task<List<MachineJobsRow>> GetMachineJobsAsync(int organizationId, IReadOnlyCollection<int>? serverIds, CancellationToken ct);

    /// <summary>O-31: the stored machine reading of one server (its <c>RebootRequired</c> answer), null when none.</summary>
    Task<string?> GetMachineRebootJsonAsync(int serverId, CancellationToken ct);

    /// <summary>O-31 (option B): the enabled schedules and the stored machine readings of the given servers, whatever their
    /// organization, for the reboot-window guard of a launch.</summary>
    Task<(List<RebootScheduleSource> Schedules, List<MachineRebootRow> Machines)> GetRebootSourcesAsync(
        IReadOnlyCollection<int> serverIds, CancellationToken ct);

    /// <summary>The tracked enabled schedules, for the scheduler.</summary>
    Task<List<ServerRebootSchedule>> GetEnabledAsync(CancellationToken ct);

    /// <summary>The name of a task queued, assigned or running on the server (a pipeline step or a server action), a reboot
    /// order excepted; null when there is none. The system updates wait for it; the reboot only waits for what runs
    /// (<see cref="FindRunningWorkAsync"/>).</summary>
    Task<string?> FindBusyTaskNameAsync(int serverId, CancellationToken ct);

    /// <summary>What must end on the server before its reboot, other than <paramref name="exceptTaskId"/>: a task handed to
    /// the agent, or a production deployment under way; null when nothing runs. What is only queued does not count.</summary>
    Task<string?> FindRunningWorkAsync(int serverId, int? exceptTaskId, CancellationToken ct);

    /// <summary>What <see cref="FindRunningWorkAsync"/> finds, sorted by what the scheduled reboot may cut.</summary>
    Task<ServerRebootActiveWork> GetActiveWorkAsync(int serverId, CancellationToken ct);

    /// <summary>How many times in a row the agent refused the orders of the occurrence for the same reason; null when it did not.</summary>
    Task<ServerRebootRefusals?> GetRefusalsAsync(int serverId, DateTime occurrenceUtc, CancellationToken ct);

    /// <summary>D21-28: the enabled schedule of the server with the state of its last order, for the dispatch hold.</summary>
    Task<ServerRebootHoldSource?> GetHoldSourceAsync(int serverId, CancellationToken ct);

    /// <summary>Whether the run is a production deployment already under way on the server.</summary>
    Task<bool> IsProductionDeploymentAsync(int serverId, int runId, CancellationToken ct);

    /// <summary>R15-8: the name of any task queued, assigned or running on the server, a reboot order included; null when
    /// none is open.</summary>
    Task<string?> FindOpenTaskNameAsync(int serverId, CancellationToken ct);

    Task<RebootOrderTaskRow?> GetOrderTaskAsync(int taskId, CancellationToken ct);

    /// <summary>O-36: the capabilities the server's agent last announced (JSON), null when none.</summary>
    Task<string?> GetAgentCapabilitiesJsonAsync(int serverId, CancellationToken ct);

    /// <summary>O-36: why a pipeline run holds THIS server, or null. A run holds it when it is not over and already put a
    /// task on it (its next stage may land there at any moment). A run held for a reboot window (O-31 option B) dispatches
    /// nothing before its window ends, which is after the reboot the updates prepare, so it holds no server here; and a run
    /// that has not used this server yet cannot land a stage on it while the update order is open (the dispatch treats the
    /// server as under maintenance, <c>IPipelineRunnerTargetReader.IsUnderMaintenanceAsync</c>).</summary>
    Task<string?> FindRunHoldingServerAsync(int serverId, CancellationToken ct);

    /// <summary>O-36: whether a task is still queued, assigned or running.</summary>
    Task<bool> IsTaskOpenAsync(int taskId, CancellationToken ct);

    /// <summary>The order that decides the occurrence, for <see cref="RebootOrderEnds"/>: one an agent took and did not refuse,
    /// else <paramref name="lastTaskId"/>; null when there is none.</summary>
    Task<RebootOrderEnd?> FindOrderEndAsync(int serverId, DateTime occurrenceUtc, int? lastTaskId, CancellationToken ct);

    /// <summary>O-36: the server's name, for its alerts; null when it does not exist.</summary>
    Task<string?> GetServerNameAsync(int serverId, CancellationToken ct);

    /// <summary>R15-8: saves an update order given from the server page; it belongs to no schedule.</summary>
    Task AddTaskAsync(ServerTask order, CancellationToken ct);

    /// <summary>O-36: saves the schedule and the new update order together: the schedule points at the order.</summary>
    Task AddUpdateOrderAsync(ServerRebootSchedule schedule, ServerTask order, CancellationToken ct);

    Task<bool> ServerExistsAsync(int serverId, CancellationToken ct);

    /// <summary>O-31b: whether the server runs Windows (its OS type, else its OS description); null when it does not exist.</summary>
    Task<bool?> IsWindowsServerAsync(int serverId, CancellationToken ct);

    void Add(ServerRebootSchedule schedule);
    void Remove(ServerRebootSchedule schedule);

    /// <summary>Saves the schedule and the new order task together: the task gets its id, the schedule points at it.</summary>
    Task AddOrderAsync(ServerRebootSchedule schedule, ServerTask order, CancellationToken ct);

    Task SaveChangesAsync(CancellationToken ct);
}

internal sealed class ServerRebootRepository(AppDbContext db) : IServerRebootRepository
{
    public Task<ServerRebootSchedule?> FindAsync(int serverId, CancellationToken ct) =>
        db.ServerRebootSchedules.FirstOrDefaultAsync(schedule => schedule.ServerId == serverId, ct);

    public async Task<ServerRebootScheduleRow?> GetRowAsync(int serverId, CancellationToken ct)
    {
        var rows = await Rows(db.ServerRebootSchedules.AsNoTracking().Where(schedule => schedule.ServerId == serverId))
            .ToListAsync(ct).ConfigureAwait(false);
        return rows.FirstOrDefault();
    }

    public Task<List<ServerRebootScheduleRow>> GetRowsAsync(
        int organizationId, IReadOnlyCollection<int>? serverIds, CancellationToken ct)
    {
        var schedules = db.ServerRebootSchedules.AsNoTracking()
            .Where(schedule => schedule.Server.OrganizationId == organizationId);
        if (serverIds is not null)
        {
            schedules = schedules.Where(schedule => serverIds.Contains(schedule.ServerId));
        }

        return Rows(schedules).ToListAsync(ct);
    }

    public Task<List<MachineRebootRow>> GetMachineRebootsAsync(int organizationId, IReadOnlyCollection<int>? serverIds, CancellationToken ct)
    {
        var servers = db.Servers.AsNoTracking().Where(server => server.OrganizationId == organizationId && server.MachineRebootJson != null);
        if (serverIds is not null)
        {
            servers = servers.Where(server => serverIds.Contains(server.Id));
        }

        return servers
            .OrderBy(server => server.Name)
            .ThenBy(server => server.Id)
            .Select(server => new MachineRebootRow(server.Id, server.Name, server.MachineRebootJson!))
            .ToListAsync(ct);
    }

    public Task<List<MachineJobsRow>> GetMachineJobsAsync(int organizationId, IReadOnlyCollection<int>? serverIds, CancellationToken ct)
    {
        var servers = db.Servers.AsNoTracking().Where(server => server.OrganizationId == organizationId && server.MachineJobsJson != null);
        if (serverIds is not null)
        {
            servers = servers.Where(server => serverIds.Contains(server.Id));
        }

        return servers
            .OrderBy(server => server.Name)
            .ThenBy(server => server.Id)
            .Select(server => new MachineJobsRow(server.Id, server.Name, server.MachineJobsJson!))
            .ToListAsync(ct);
    }

    public Task<string?> GetMachineRebootJsonAsync(int serverId, CancellationToken ct) =>
        db.Servers.AsNoTracking().Where(server => server.Id == serverId).Select(server => server.MachineRebootJson).FirstOrDefaultAsync(ct);

    public async Task<(List<RebootScheduleSource> Schedules, List<MachineRebootRow> Machines)> GetRebootSourcesAsync(
        IReadOnlyCollection<int> serverIds, CancellationToken ct)
    {
        var schedules = await db.ServerRebootSchedules.AsNoTracking()
            .Where(schedule => schedule.Enabled && serverIds.Contains(schedule.ServerId))
            .Select(schedule => new RebootScheduleSource(schedule, schedule.Server.Name, schedule.Server.OsType, schedule.Server.OsDescription))
            .ToListAsync(ct).ConfigureAwait(false);
        var machines = await db.Servers.AsNoTracking()
            .Where(server => serverIds.Contains(server.Id) && server.MachineRebootJson != null)
            .Select(server => new MachineRebootRow(server.Id, server.Name, server.MachineRebootJson!))
            .ToListAsync(ct).ConfigureAwait(false);
        return (schedules, machines);
    }

    public Task<List<ServerRebootSchedule>> GetEnabledAsync(CancellationToken ct) =>
        db.ServerRebootSchedules.Where(schedule => schedule.Enabled).OrderBy(schedule => schedule.ServerId).ToListAsync(ct);

    public Task<string?> FindRunningWorkAsync(int serverId, int? exceptTaskId, CancellationToken ct) =>
        ServerRebootHoldQueries.FindRunningWorkAsync(db, serverId, exceptTaskId, ct);

    public Task<ServerRebootActiveWork> GetActiveWorkAsync(int serverId, CancellationToken ct) =>
        ServerRebootHoldQueries.ReadActiveWorkAsync(db, serverId, ct);

    public Task<ServerRebootRefusals?> GetRefusalsAsync(int serverId, DateTime occurrenceUtc, CancellationToken ct) =>
        ServerRebootHoldQueries.ReadRefusalsAsync(db, serverId, occurrenceUtc, ct);

    public Task<ServerRebootHoldSource?> GetHoldSourceAsync(int serverId, CancellationToken ct) =>
        ServerRebootHoldQueries.ReadHoldSourceAsync(db, serverId, ct);

    public async Task<bool> IsProductionDeploymentAsync(int serverId, int runId, CancellationToken ct) =>
        (await ServerRebootProductionRuns.ReadAsync(db, serverId, ct).ConfigureAwait(false)).Exists(run => run.RunId == runId);

    public Task<string?> FindBusyTaskNameAsync(int serverId, CancellationToken ct) =>
        db.Tasks.AsNoTracking()
            .Where(task => task.ServerId == serverId
                && (task.Status == TaskExecutionStatus.Pending || task.Status == TaskExecutionStatus.Assigned
                    || task.Status == TaskExecutionStatus.Running)
                && task.Operation != OperationKind.ServerReboot)
            .OrderBy(task => task.Id)
            .Select(task => task.Name)
            .FirstOrDefaultAsync(ct);

    public Task<string?> FindOpenTaskNameAsync(int serverId, CancellationToken ct) =>
        db.Tasks.AsNoTracking()
            .Where(task => task.ServerId == serverId
                && (task.Status == TaskExecutionStatus.Pending || task.Status == TaskExecutionStatus.Assigned
                    || task.Status == TaskExecutionStatus.Running))
            .OrderBy(task => task.Id)
            .Select(task => task.Name)
            .FirstOrDefaultAsync(ct);

    public Task AddTaskAsync(ServerTask order, CancellationToken ct) =>
        ServerTaskRepositoryOperations.AddTaskAsync(db, order, ct);

    public Task<RebootOrderTaskRow?> GetOrderTaskAsync(int taskId, CancellationToken ct) =>
        db.Tasks.AsNoTracking()
            .Where(task => task.Id == taskId)
            .Select(task => new RebootOrderTaskRow(task.Id, task.ServerId, task.Operation, task.Status, task.EnvironmentVariables))
            .FirstOrDefaultAsync(ct);

    public Task<bool> ServerExistsAsync(int serverId, CancellationToken ct) =>
        ServerTaskRepositoryOperations.ServerExistsAsync(db, serverId, ct);

    public Task<string?> GetAgentCapabilitiesJsonAsync(int serverId, CancellationToken ct) =>
        db.Servers.AsNoTracking().Where(server => server.Id == serverId).Select(server => server.AgentCapabilitiesJson).FirstOrDefaultAsync(ct);

    public async Task<string?> FindRunHoldingServerAsync(int serverId, CancellationToken ct)
    {
        var holding = await db.Tasks.AsNoTracking()
            .Where(task => task.ServerId == serverId && task.PipelineRunId != null
                && !PipelineStatusFacts.Terminal.Contains(task.PipelineRun!.Status))
            .OrderBy(task => task.PipelineRunId)
            .Select(task => new { RunId = task.PipelineRunId!.Value, task.PipelineRun!.Pipeline.Name })
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        return holding is null ? null : string.Create(CultureInfo.InvariantCulture, $"run {holding.RunId} of {holding.Name}");
    }

    public Task<bool> IsTaskOpenAsync(int taskId, CancellationToken ct) =>
        db.Tasks.AsNoTracking().AnyAsync(task => task.Id == taskId
            && (task.Status == TaskExecutionStatus.Pending || task.Status == TaskExecutionStatus.Assigned
                || task.Status == TaskExecutionStatus.Running), ct);

    public Task<RebootOrderEnd?> FindOrderEndAsync(int serverId, DateTime occurrenceUtc, int? lastTaskId, CancellationToken ct) =>
        ServerRebootHoldQueries.ReadOrderEndAsync(db, serverId, occurrenceUtc, lastTaskId, ct);

    public Task<string?> GetServerNameAsync(int serverId, CancellationToken ct) =>
        db.Servers.AsNoTracking().Where(server => server.Id == serverId).Select(server => server.Name).FirstOrDefaultAsync(ct);

    public async Task AddUpdateOrderAsync(ServerRebootSchedule schedule, ServerTask order, CancellationToken ct)
    {
        // Two saves, as for a reboot order: the task needs its id first. The first save stores the task AND the schedule's
        // Ordered state for the occurrence (the schedule is tracked), so the occurrence is settled there and never ordered
        // twice. Should the second save (the task id) fail, the schedule points at no task (the caller cleared it): the
        // agent's result for that order is refused as not the current one, the reboot does not wait on the task, and the
        // next pass records the order as NoReport; the agent's own guard and the heartbeat's package activity still keep
        // the reboot from starting during the installation.
        await ServerTaskRepositoryOperations.AddTaskAsync(db, order, ct).ConfigureAwait(false);
        schedule.UpdateTaskId = order.Id;
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    public async Task<bool?> IsWindowsServerAsync(int serverId, CancellationToken ct)
    {
        var os = await db.Servers.AsNoTracking()
            .Where(server => server.Id == serverId)
            .Select(server => new { server.OsType, server.OsDescription })
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        return os is null ? null : OsTypeHelper.IsWindows(os.OsType, os.OsDescription);
    }

    public void Add(ServerRebootSchedule schedule) => db.ServerRebootSchedules.Add(schedule);

    public void Remove(ServerRebootSchedule schedule) => db.ServerRebootSchedules.Remove(schedule);

    public async Task AddOrderAsync(ServerRebootSchedule schedule, ServerTask order, CancellationToken ct)
    {
        // Two saves: the task needs its id first. Should the second fail, the schedule points at no order (not at the one of an
        // earlier night, whose end would be read for this one): the agent's confirmation refuses that task (not the current
        // order), so a lost write never reboots a host, and the next pass gives the order again.
        schedule.LastTaskId = null;
        await ServerTaskRepositoryOperations.AddTaskAsync(db, order, ct).ConfigureAwait(false);
        schedule.LastTaskId = order.Id;
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    public Task SaveChangesAsync(CancellationToken ct) => db.SaveChangesAsync(ct);

    // The last order task is read by its id (a left join): a schedule that never ordered has no task.
    private IQueryable<ServerRebootScheduleRow> Rows(IQueryable<ServerRebootSchedule> schedules) =>
        schedules
            .OrderBy(schedule => schedule.Server.Name)
            .ThenBy(schedule => schedule.ServerId)
            .Select(schedule => new ServerRebootScheduleRow(
                schedule,
                schedule.Server.Name,
                schedule.Server.OrganizationId,
                schedule.Server.AgentCapabilitiesJson,
                db.Tasks.Where(task => task.Id == schedule.LastTaskId).Select(task => (TaskExecutionStatus?)task.Status).FirstOrDefault(),
                db.Tasks.Where(task => task.Id == schedule.LastTaskId).Select(task => task.CompletedAt).FirstOrDefault(),
                db.Tasks.Where(task => task.Id == schedule.LastTaskId).Select(task => task.FailureReason).FirstOrDefault(),
                db.Tasks.Where(task => task.Id == schedule.LastTaskId).Select(task => task.FailureCode).FirstOrDefault(),
                db.Tasks.Any(task => task.Id == schedule.UpdateTaskId
                    && (task.Status == TaskExecutionStatus.Pending || task.Status == TaskExecutionStatus.Assigned
                        || task.Status == TaskExecutionStatus.Running))));
}
