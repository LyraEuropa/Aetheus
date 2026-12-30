// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using System.Text.Json;
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Servers;

/// <summary>Recette R-8 (option B of 2026-11-07): the reboot schedule of a server, and the backend side of the agent's
/// confirmation of a reboot order. The caller's rights are checked by the controller (Read to see, Admin to change).</summary>
public interface IServerRebootScheduleService
{
    Task<ServerRebootScheduleDto?> GetAsync(int serverId, bool canManage, CancellationToken ct);
    Task<ServerRebootScheduleDto> SaveAsync(int serverId, SaveServerRebootScheduleRequest request, string actor, CancellationToken ct);
    Task DeleteAsync(int serverId, CancellationToken ct);

    /// <summary>Whether the agent of <paramref name="agentServerId"/> may execute the reboot order <paramref name="taskId"/>
    /// now. Every answer is audited.</summary>
    Task<RebootOrderConfirmationDto> ConfirmOrderAsync(int agentServerId, int taskId, CancellationToken ct);

    /// <summary>O-36: records the result of the system-update order <paramref name="taskId"/> reported by the agent of
    /// <paramref name="agentServerId"/>. False when it is not that server's current update order (nothing is recorded).
    /// Every accepted report is audited.</summary>
    Task<bool> RecordUpdateResultAsync(int agentServerId, int taskId, SystemUpdateResultDto result, CancellationToken ct);
}

internal sealed class ServerRebootScheduleService(
    IServerRebootRepository repository, IAuditService audit, TimeProvider clock) : IServerRebootScheduleService
{
    internal const string AuditEntity = "ServerReboot";

    public async Task<ServerRebootScheduleDto?> GetAsync(int serverId, bool canManage, CancellationToken ct)
    {
        var row = await repository.GetRowAsync(serverId, ct).ConfigureAwait(false);
        return row is null ? null : ToDto(row, canManage, clock.GetUtcNow().UtcDateTime);
    }

    public async Task<ServerRebootScheduleDto> SaveAsync(
        int serverId, SaveServerRebootScheduleRequest request, string actor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (ServerRebootOccurrences.FindZone(request.TimeZoneId) is null)
            throw new BadRequestException($"Unknown time zone: {request.TimeZoneId}.");
        var windows = await repository.IsWindowsServerAsync(serverId, ct).ConfigureAwait(false)
            ?? throw new NotFoundException($"Server {serverId} not found.");
        // O-31b (decision of 2026-12-13): only Linux agents reboot their host through Aetheus; a schedule on a
        // Windows server would only hold runs for a reboot that never comes.
        if (windows)
            throw new BadRequestException(
                $"Server {serverId} runs Windows: Aetheus schedules host reboots for Linux servers only.",
                code: ServerRebootErrorCodes.WindowsServer);

        var now = clock.GetUtcNow().UtcDateTime;
        var schedule = await repository.FindAsync(serverId, ct).ConfigureAwait(false);
        if (schedule is null)
        {
            schedule = new ServerRebootSchedule { ServerId = serverId };
            repository.Add(schedule);
        }

        schedule.Enabled = request.Enabled;
        schedule.Hour = request.Hour;
        schedule.Minute = request.Minute;
        schedule.TimeZoneId = request.TimeZoneId;
        schedule.Version++;
        schedule.UpdatedAtUtc = now;
        schedule.UpdatedBy = actor;
        // A postponed occurrence belongs to the old schedule: it is dropped with it, never fired for the new one.
        if (schedule.LastOutcome == RebootScheduleOutcome.Postponed)
        {
            schedule.LastOutcome = RebootScheduleOutcome.None;
            schedule.OutcomeDetail = null;
        }

        await repository.SaveChangesAsync(ct).ConfigureAwait(false);
        await audit.LogAsync("ServerRebootScheduleSaved", AuditEntity, serverId, Describe(schedule), ct).ConfigureAwait(false);
        var row = await repository.GetRowAsync(serverId, ct).ConfigureAwait(false);
        return ToDto(row!, canManage: true, now);
    }

    public async Task DeleteAsync(int serverId, CancellationToken ct)
    {
        var schedule = await repository.FindAsync(serverId, ct).ConfigureAwait(false)
            ?? throw new NotFoundException($"Server {serverId} has no reboot schedule.");
        var description = Describe(schedule);
        repository.Remove(schedule);
        await repository.SaveChangesAsync(ct).ConfigureAwait(false);
        await audit.LogAsync("ServerRebootScheduleDeleted", AuditEntity, serverId, description, ct).ConfigureAwait(false);
    }

    public async Task<RebootOrderConfirmationDto> ConfirmOrderAsync(int agentServerId, int taskId, CancellationToken ct)
    {
        var refusal = await CheckOrderAsync(agentServerId, taskId, ct).ConfigureAwait(false);
        var details = string.Create(CultureInfo.InvariantCulture, $"task {taskId}: {(refusal == RebootOrderRefusal.None ? "confirmed" : refusal.ToString())}");
        await audit.LogAsync(
            refusal == RebootOrderRefusal.None ? "ServerRebootConfirmed" : "ServerRebootRefused",
            AuditEntity, agentServerId, details, ct).ConfigureAwait(false);
        return new RebootOrderConfirmationDto { Allowed = refusal == RebootOrderRefusal.None, Refusal = refusal };
    }

    public async Task<bool> RecordUpdateResultAsync(int agentServerId, int taskId, SystemUpdateResultDto result, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (result.Outcome is not (SystemUpdateOutcome.Succeeded or SystemUpdateOutcome.Failed or SystemUpdateOutcome.TimedOut
            or SystemUpdateOutcome.Skipped))
        {
            throw new BadRequestException($"A system update result cannot be {result.Outcome}.");
        }

        // Another server's task, another operation, or an order that is no longer the schedule's current one reads like no
        // order at all: an agent learns nothing about the rest of the fleet and cannot overwrite a newer result.
        var task = await repository.GetOrderTaskAsync(taskId, ct).ConfigureAwait(false);
        if (task is null || task.ServerId != agentServerId || task.Operation != OperationKind.SystemUpdateBeforeReboot)
            return false;
        // R15-8: an order a user gave from the server page belongs to no schedule; its result is journaled only.
        if (IsOnDemand(task.EnvironmentVariables))
        {
            await audit.LogAsync("ServerSystemUpdateReported", AuditEntity, agentServerId,
                $"on demand, {ResultText(taskId, result)}", ct).ConfigureAwait(false);
            return true;
        }
        var schedule = await repository.FindAsync(agentServerId, ct).ConfigureAwait(false);
        if (schedule is null || schedule.UpdateTaskId != taskId)
            return false;

        schedule.UpdateOutcome = result.Outcome;
        schedule.UpdateAtUtc = clock.GetUtcNow().UtcDateTime;
        schedule.UpdatePackageCount = result.UpgradedPackages;
        schedule.UpdateExitCode = result.ExitCode;
        schedule.UpdateDetail = result.Detail is { Length: > ServerSystemUpdateOrder.OutputTailMaxLength } detail
            ? detail[^ServerSystemUpdateOrder.OutputTailMaxLength..]
            : result.Detail;
        schedule.UpdateRebootRequired = result.RebootRequired;
        await repository.SaveChangesAsync(ct).ConfigureAwait(false);
        await audit.LogAsync("ServerSystemUpdateReported", AuditEntity, agentServerId,
            ResultText(taskId, result), ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>Whether a task's environment (JSON) carries the on-demand marker written for an order given from the server page.</summary>
    internal static bool IsOnDemand(string? environmentJson)
    {
        if (string.IsNullOrEmpty(environmentJson)) return false;
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, string>>(environmentJson) is { } env
                && env.TryGetValue(ServerSystemUpdateOrder.OnDemandEnvVar, out var flag) && flag == "1";
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string ResultText(int taskId, SystemUpdateResultDto result) => string.Create(CultureInfo.InvariantCulture,
        $"task {taskId}: {result.Outcome}, {result.UpgradedPackages?.ToString(CultureInfo.InvariantCulture) ?? "unknown"} package(s), exit {result.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "none"}, reboot required: {result.RebootRequired}");

    private async Task<RebootOrderRefusal> CheckOrderAsync(int agentServerId, int taskId, CancellationToken ct)
    {
        var task = await repository.GetOrderTaskAsync(taskId, ct).ConfigureAwait(false);
        // Another server's task reads exactly like no task: an agent learns nothing about the rest of the fleet.
        if (task is null || task.ServerId != agentServerId || task.Operation != OperationKind.ServerReboot)
            return RebootOrderRefusal.NotARebootOrder;

        var schedule = await repository.FindAsync(agentServerId, ct).ConfigureAwait(false);
        if (schedule is null)
            return RebootOrderRefusal.ScheduleRemoved;
        if (!schedule.Enabled)
            return RebootOrderRefusal.ScheduleDisabled;

        var order = ReadOrder(task.EnvironmentVariables);
        if (order.Version != schedule.Version)
            return RebootOrderRefusal.ScheduleChanged;
        if (schedule.LastTaskId != taskId || !await IsTheOnlyOrderAsync(schedule, task, ct).ConfigureAwait(false))
            return RebootOrderRefusal.NotTheCurrentOrder;
        if (order.NotAfterUtc is not { } notAfter || clock.GetUtcNow().UtcDateTime > notAfter)
            return RebootOrderRefusal.Expired;

        var busy = await repository.FindRunningWorkAsync(agentServerId, taskId, ct).ConfigureAwait(false);
        return busy is null ? RebootOrderRefusal.None : RebootOrderRefusal.ServerBusy;
    }

    /// <summary>Never two reboots for one occurrence, even when two backends each gave an order: the order is still open, and no
    /// other one of its occurrence was taken by an agent without being refused.</summary>
    private async Task<bool> IsTheOnlyOrderAsync(ServerRebootSchedule schedule, RebootOrderTaskRow task, CancellationToken ct) =>
        task.Status is TaskExecutionStatus.Pending or TaskExecutionStatus.Assigned or TaskExecutionStatus.Running
        && schedule.LastOccurrenceUtc is { } occurrence
        && await repository.FindOrderEndAsync(schedule.ServerId, occurrence, task.TaskId, ct).ConfigureAwait(false) is { } deciding
        && deciding.TaskId == task.TaskId;

    private static (int? Version, DateTime? NotAfterUtc) ReadOrder(string environmentJson)
    {
        var env = JsonSerializer.Deserialize<Dictionary<string, string>>(environmentJson) ?? [];
        int? version = env.TryGetValue(ServerRebootOrder.ScheduleVersionEnvVar, out var v)
            && int.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
        DateTime? notAfter = env.TryGetValue(ServerRebootOrder.NotAfterEnvVar, out var n)
            && DateTime.TryParse(n, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at)
            ? at : null;
        return (version, notAfter);
    }

    internal static string Describe(ServerRebootSchedule schedule) => string.Create(CultureInfo.InvariantCulture,
        $"daily {schedule.Hour:00}:{schedule.Minute:00} {schedule.TimeZoneId}, {(schedule.Enabled ? "enabled" : "disabled")}, version {schedule.Version}");

    internal static ServerRebootScheduleDto ToDto(ServerRebootScheduleRow row, bool canManage, DateTime nowUtc)
    {
        var schedule = row.Schedule;
        return new ServerRebootScheduleDto
        {
            ServerId = schedule.ServerId,
            ServerName = row.ServerName,
            Enabled = schedule.Enabled,
            Hour = schedule.Hour,
            Minute = schedule.Minute,
            TimeZoneId = schedule.TimeZoneId,
            Version = schedule.Version,
            UpdatedAtUtc = schedule.UpdatedAtUtc,
            UpdatedBy = schedule.UpdatedBy,
            NextRunUtc = schedule.Enabled ? ServerRebootOccurrences.Next(schedule, nowUtc) : null,
            LastOutcome = schedule.LastOutcome,
            LastOutcomeAtUtc = schedule.LastOutcomeAtUtc,
            LastOccurrenceUtc = schedule.LastOccurrenceUtc,
            SkipReason = schedule.SkipReason,
            OutcomeDetail = schedule.OutcomeDetail,
            LastTaskId = schedule.LastTaskId,
            LastTaskStatus = row.LastTaskStatus,
            LastTaskCompletedAtUtc = row.LastTaskCompletedAtUtc,
            LastTaskFailureReason = row.LastTaskFailureReason,
            LastTaskFailureCode = row.LastTaskFailureCode,
            CanManage = canManage,
            AgentCanReboot = AgentCapabilities.IsDeclared(row.AgentCapabilitiesJson, AgentCapabilities.HostReboot),
            AgentCanUpdate = AgentCapabilities.IsDeclared(row.AgentCapabilitiesJson, AgentCapabilities.HostSystemUpdate),
            // O-36: an order whose task closed without the agent's report is no longer running, even before a scheduler pass
            // records it as such.
            UpdateOutcome = schedule.UpdateOutcome == SystemUpdateOutcome.Ordered && !row.UpdateTaskOpen
                ? SystemUpdateOutcome.NoReport
                : schedule.UpdateOutcome,
            UpdateAtUtc = schedule.UpdateAtUtc,
            UpdatePackageCount = schedule.UpdatePackageCount,
            UpdateExitCode = schedule.UpdateExitCode,
            UpdateDetail = schedule.UpdateDetail
        };
    }
}
