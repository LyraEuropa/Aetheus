// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.VulnerabilityWatch;
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Pipelines;

internal sealed class ServerActionScheduleRepository(AppDbContext db) : IServerActionScheduleRepository
{
    // A server belongs to its organization directly (Server.OrganizationId): the same scope the execution capacity uses.
    public Task<List<RkhunterScheduleRow>> GetRkhunterSchedulesAsync(
        int organizationId, IReadOnlyCollection<int>? readableServerIds, CancellationToken ct)
    {
        var states = db.RkhunterStates.AsNoTracking()
            .Where(state => state.Server.OrganizationId == organizationId
                && state.ScanScheduleCron != null && state.ScanScheduleCron != string.Empty);
        if (readableServerIds is not null)
        {
            states = states.Where(state => readableServerIds.Contains(state.ServerId));
        }

        return states
            .OrderBy(state => state.Server.Name)
            .ThenBy(state => state.ServerId)
            .Select(state => new RkhunterScheduleRow(state.ServerId, state.Server.Name, state.ScanScheduleCron!))
            .ToListAsync(ct);
    }

    public async Task<Dictionary<int, int>> GetRkhunterLastSuccessMinutesAsync(IReadOnlyCollection<int> serverIds, CancellationToken ct)
    {
        if (serverIds.Count == 0)
        {
            return [];
        }

        var ids = serverIds.ToList();
        var rows = await db.Servers
            .AsNoTracking()
            .Where(server => ids.Contains(server.Id))
            .Select(server => db.Tasks
                .Where(task => task.ServerId == server.Id && task.Operation == OperationKind.RkhunterScan
                    && task.Status == TaskExecutionStatus.Success && task.StartedAt != null && task.CompletedAt != null)
                .OrderByDescending(task => task.CompletedAt)
                .ThenByDescending(task => task.Id)
                .Select(task => new TimedRow(server.Id, task.StartedAt!.Value, task.CompletedAt!.Value))
                .FirstOrDefault())
            .ToListAsync(ct).ConfigureAwait(false);

        return rows
            .Where(row => row is not null)
            .ToDictionary(row => row!.OwnerId, row => WholeMinutes((row!.CompletedAt - row.StartedAt).TotalMinutes));
    }

    // An AI task belongs to its organization through its project or its server, the two owners the task endpoints know.
    // A null list lifts the restriction on that owner only: a wildcard on the projects does not show a server's tasks.
    public Task<List<AiTaskScheduleRow>> GetAiTaskSchedulesAsync(
        int organizationId, IReadOnlyCollection<int>? readableProjectIds, IReadOnlyCollection<int>? readableServerIds, CancellationToken ct)
    {
        var anyProject = readableProjectIds is null;
        var anyServer = readableServerIds is null;
        var projectIds = readableProjectIds?.ToList() ?? [];
        var serverIds = readableServerIds?.ToList() ?? [];
        return db.AiTaskDefinitions.AsNoTracking()
            .Where(task => task.Enabled && task.Schedule != null && task.Schedule != string.Empty)
            .Where(task => (task.ProjectId != null && task.Project!.OrganizationId == organizationId && (anyProject || projectIds.Contains(task.ProjectId.Value)))
                || (task.ServerId != null && task.Server!.OrganizationId == organizationId && (anyServer || serverIds.Contains(task.ServerId.Value))))
            .OrderBy(task => task.Name)
            .ThenBy(task => task.Id)
            .Select(task => new AiTaskScheduleRow(
                task.Id, task.Name, task.Schedule!, task.ProjectId, task.Project != null ? task.Project.Name : null,
                task.ServerId, task.Server != null ? task.Server.Name : null))
            .ToListAsync(ct);
    }

    public async Task<Dictionary<int, int>> GetAiTaskLastSuccessMinutesAsync(IReadOnlyCollection<int> taskIds, CancellationToken ct)
    {
        if (taskIds.Count == 0)
        {
            return [];
        }

        var ids = taskIds.ToList();
        var rows = await db.AiTaskDefinitions
            .AsNoTracking()
            .Where(task => ids.Contains(task.Id))
            .Select(task => new
            {
                task.Id,
                DurationMs = db.AiRunResults
                    .Where(result => result.AiTaskDefinitionId == task.Id && result.Succeeded && result.DurationMs > 0)
                    .OrderByDescending(result => result.CreatedAt)
                    .ThenByDescending(result => result.Id)
                    .Select(result => (long?)result.DurationMs)
                    .FirstOrDefault()
            })
            .ToListAsync(ct).ConfigureAwait(false);

        return rows
            .Where(row => row.DurationMs is not null)
            .ToDictionary(row => row.Id, row => WholeMinutes(row.DurationMs!.Value / 60000d));
    }

    // A backup policy belongs to its organization through its project (the scope the policy endpoints use).
    public Task<List<BackupScheduleRow>> GetBackupSchedulesAsync(
        int organizationId, IReadOnlyCollection<int>? readableProjectIds, CancellationToken ct)
    {
        var policies = db.BackupPolicies.AsNoTracking()
            .Where(policy => policy.Enabled && policy.ScheduleCron != string.Empty && policy.Project.OrganizationId == organizationId);
        if (readableProjectIds is not null)
        {
            var projectIds = readableProjectIds.ToList();
            policies = policies.Where(policy => projectIds.Contains(policy.ProjectId));
        }

        return policies
            .OrderBy(policy => policy.Name)
            .ThenBy(policy => policy.Id)
            .Select(policy => new BackupScheduleRow(
                policy.Id, policy.Name, policy.ScheduleCron, policy.ProjectId, policy.Project.Name, policy.ServerId, policy.Server.Name))
            .ToListAsync(ct);
    }

    public async Task<Dictionary<int, int>> GetBackupLastSuccessMinutesAsync(IReadOnlyCollection<int> policyIds, CancellationToken ct)
    {
        if (policyIds.Count == 0)
        {
            return [];
        }

        var ids = policyIds.ToList();
        var rows = await db.BackupPolicies
            .AsNoTracking()
            .Where(policy => ids.Contains(policy.Id))
            .Select(policy => new
            {
                policy.Id,
                Run = db.BackupRuns
                    .Where(run => run.BackupPolicyId == policy.Id && run.Status == BackupRunStatus.Succeeded && run.CompletedAt != null)
                    .OrderByDescending(run => run.CompletedAt)
                    .ThenByDescending(run => run.Id)
                    .Select(run => new TimedRow(policy.Id, run.StartedAt, run.CompletedAt!.Value))
                    .FirstOrDefault(),
                // R-38: a backup run starts when it is triggered, before its task waits for the agent; the agent's task says when
                // the backup really ran. The task carries its policy's id as its target (BackupPolicyService.TriggerBackupAsync).
                Execution = db.Tasks
                    .Where(task => task.ServerId == policy.ServerId && task.Operation == OperationKind.BackupExecute
                        && task.Command == policy.Id.ToString()
                        && task.Status == TaskExecutionStatus.Success && task.StartedAt != null && task.CompletedAt != null)
                    .OrderByDescending(task => task.CompletedAt)
                    .ThenByDescending(task => task.Id)
                    .Select(task => new TimedRow(policy.Id, task.StartedAt!.Value, task.CompletedAt!.Value))
                    .FirstOrDefault()
            })
            .ToListAsync(ct).ConfigureAwait(false);

        // The latest execution on the agent when one is still kept, the latest run's own times otherwise (tasks purged by
        // their retention).
        return rows
            .Where(row => row.Execution is not null || row.Run is not null)
            .ToDictionary(
                row => row.Id,
                row =>
                {
                    var latest = (row.Execution ?? row.Run)!;
                    return WholeMinutes((latest.CompletedAt - latest.StartedAt).TotalMinutes);
                });
    }

    private static int WholeMinutes(double minutes) => Math.Max(1, (int)Math.Ceiling(minutes));

    // One timed execution of an action: whose (a server, a policy) and when it ran.
    private sealed record TimedRow(int OwnerId, DateTime StartedAt, DateTime CompletedAt);

    // A restore-check cadence is a column of the policy: same scope as the backup (its project), only policies that have one.
    public Task<List<RestoreCheckScheduleRow>> GetRestoreCheckSchedulesAsync(
        int organizationId, IReadOnlyCollection<int>? readableProjectIds, CancellationToken ct)
    {
        var policies = db.BackupPolicies.AsNoTracking()
            .Where(policy => policy.Enabled && policy.RestoreCheckCron != null && policy.RestoreCheckCron != string.Empty
                && policy.Project.OrganizationId == organizationId);
        if (readableProjectIds is not null)
        {
            var projectIds = readableProjectIds.ToList();
            policies = policies.Where(policy => projectIds.Contains(policy.ProjectId));
        }

        return policies
            .OrderBy(policy => policy.Name)
            .ThenBy(policy => policy.Id)
            .Select(policy => new RestoreCheckScheduleRow(
                policy.Id, policy.Name, policy.RestoreCheckCron!, policy.ProjectId, policy.Project.Name, policy.ServerId, policy.Server.Name))
            .ToListAsync(ct);
    }

    // The feeds are read one after the other, so a pass lasts what the latest successful pass of each feed lasted. An administrator's
    // offline import (trigger Import) is no pass of the service: its duration, which can be very long for a dump of hundreds of
    // megabytes, is not what the next scheduled pass will take, and the state's own last duration mixes both.
    public async Task<long> GetCveWatchPassDurationMsAsync(CancellationToken ct)
    {
        var passes = await db.VulnerabilityFeedPasses.AsNoTracking()
            .Where(pass => pass.Succeeded && pass.Trigger != VulnerabilityFeedPassTrigger.Import)
            .Select(pass => new { pass.Source, pass.StartedAt, pass.EndedAt })
            .ToListAsync(ct).ConfigureAwait(false);
        return (long)passes
            .GroupBy(pass => pass.Source, StringComparer.Ordinal)
            .Select(group => group.OrderByDescending(pass => pass.StartedAt).First())
            .Sum(pass => (pass.EndedAt - pass.StartedAt).TotalMilliseconds);
    }
}
