// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using Aetheus.Back.Components.Tasks;
using Aetheus.Back.Data.Entities;
using Aetheus.Shared.Components.Servers;
using Microsoft.Extensions.Options;

namespace Aetheus.Back.Components.Servers;

/// <summary>O-36: where the lead time of the system updates before a reboot is configured.</summary>
public sealed class ServerSystemUpdateOptions
{
    public const string SectionName = "ServerSystemUpdate";

    /// <summary>How many minutes before a scheduled reboot the update is ordered (clamped to
    /// <see cref="ServerSystemUpdateOrder.MinLeadMinutes"/>-<see cref="ServerSystemUpdateOrder.MaxLeadMinutes"/>).</summary>
    public int LeadMinutes { get; set; } = ServerSystemUpdateOrder.DefaultLeadMinutes;
}

/// <summary>
/// O-36 (user decision 2026-12-13): a little before each occurrence of an enabled reboot schedule, orders the server's agent
/// to apply the available system updates, so the reboot that follows (O-31: only when <c>/var/run/reboot-required</c>
/// appears) starts the updated system. Only in the lead window (<see cref="ServerSystemUpdateOptions.LeadMinutes"/> before
/// the occurrence, up to the occurrence itself), only for an agent that announces the <c>host.system-update</c> grant
/// (written only by the installer's explicit <c>--enable-host-system-update</c>, Linux: a Windows agent never announces it,
/// so it is never ordered anything), only while no task other than a reboot order is queued, claimed or running on the
/// server and no unfinished pipeline run has a task on it; otherwise it waits inside the window and is skipped once the
/// occurrence comes. One order per occurrence. An order whose task ends without the agent's report is recorded as
/// <see cref="SystemUpdateOutcome.NoReport"/> (<see cref="RecordNoReport"/>, which <see cref="ServerRebootScheduler"/>
/// applies too when it meets such an order first). This class orders the updates and never the reboot; the reboot is
/// <see cref="ServerRebootScheduler"/>'s, and it reads what happened here: it waits while the update order is open or
/// packages are being installed, skips the night when dpkg was left half-done, after updates that failed, timed out or
/// never reported waits for a package check taken after them (and skips the night without one), and counts the
/// agent's report that the host now asks for a reboot.
/// </summary>
internal sealed class ServerSystemUpdateScheduler(
    IServerRebootRepository repository, ITaskService taskService, IAuditService audit, TimeProvider clock,
    IOptions<ServerSystemUpdateOptions> options, ILogger<ServerSystemUpdateScheduler> logger)
{
    private const int DetailMaxLength = 200;

    private TimeSpan Lead => TimeSpan.FromMinutes(Math.Clamp(
        options.Value.LeadMinutes, ServerSystemUpdateOrder.MinLeadMinutes, ServerSystemUpdateOrder.MaxLeadMinutes));

    public async Task RunOnceAsync(CancellationToken ct)
    {
        var schedules = await repository.GetEnabledAsync(ct).ConfigureAwait(false);
        foreach (var schedule in schedules)
        {
            await HandleAsync(schedule, ct).ConfigureAwait(false);
        }
    }

    private async Task HandleAsync(ServerRebootSchedule schedule, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;

        // An order whose task closed without the agent's report (agent restarted, task timed out or cancelled): whether
        // the updates ran is unknown.
        if (schedule.UpdateOutcome == SystemUpdateOutcome.Ordered
            && (schedule.UpdateTaskId is not { } orderTask || !await repository.IsTaskOpenAsync(orderTask, ct).ConfigureAwait(false)))
        {
            await NoReportAsync(schedule, now, ct).ConfigureAwait(false);
            return;
        }

        // A wait whose occurrence has come is over: the server stayed busy over the whole lead window.
        if (schedule.UpdateOutcome == SystemUpdateOutcome.Waiting && schedule.UpdateOccurrenceUtc is { } waited && waited <= now)
        {
            await SkipAsync(schedule, waited, now, ct).ConfigureAwait(false);
            return;
        }

        if (ServerRebootOccurrences.Next(schedule, now) is not { } occurrence || now < occurrence - Lead)
            return;
        if (schedule.UpdateOccurrenceUtc == occurrence && schedule.UpdateOutcome != SystemUpdateOutcome.Waiting)
            return;

        var capabilities = await repository.GetAgentCapabilitiesJsonAsync(schedule.ServerId, ct).ConfigureAwait(false);
        if (!AgentCapabilities.IsDeclared(capabilities, AgentCapabilities.HostSystemUpdate))
            return;

        var busy = await repository.FindBusyTaskNameAsync(schedule.ServerId, null, ct).ConfigureAwait(false)
            ?? await repository.FindRunHoldingServerAsync(schedule.ServerId, ct).ConfigureAwait(false);
        if (busy is not null)
        {
            await WaitAsync(schedule, occurrence, busy, now, ct).ConfigureAwait(false);
            return;
        }

        await OrderAsync(schedule, occurrence, now, ct).ConfigureAwait(false);
    }

    private async Task WaitAsync(ServerRebootSchedule schedule, DateTime occurrence, string busy, DateTime now, CancellationToken ct)
    {
        var first = schedule.UpdateOutcome != SystemUpdateOutcome.Waiting || schedule.UpdateOccurrenceUtc != occurrence;
        var detail = Truncate(busy);
        if (!first && string.Equals(schedule.UpdateDetail, detail, StringComparison.Ordinal))
            return;

        Reset(schedule, occurrence, SystemUpdateOutcome.Waiting, now);
        schedule.UpdateDetail = detail;
        await repository.SaveChangesAsync(ct).ConfigureAwait(false);
        if (first)
            logger.LogInformation("System updates of server {ServerId} wait: {Busy}", schedule.ServerId, detail);
    }

    private async Task SkipAsync(ServerRebootSchedule schedule, DateTime occurrence, DateTime now, CancellationToken ct)
    {
        var busy = schedule.UpdateDetail;
        Reset(schedule, occurrence, SystemUpdateOutcome.Skipped, now);
        schedule.UpdateDetail = busy;
        await repository.SaveChangesAsync(ct).ConfigureAwait(false);
        logger.LogWarning("System updates of server {ServerId} skipped for {Occurrence:o}: still busy ({Busy})",
            schedule.ServerId, occurrence, busy);
        await audit.LogAsync("ServerSystemUpdateSkipped", ServerRebootScheduleService.AuditEntity, schedule.ServerId,
            Occurrence(occurrence, $"server still busy: {busy}"), ct).ConfigureAwait(false);
    }

    /// <summary>Records that the update order of <paramref name="schedule"/> ended without the agent's result (the caller
    /// saves): whether the updates ran is unknown, so the reboot waits for a package check taken after
    /// <paramref name="now"/>. The task id stays, so a report that arrives late still lands.</summary>
    internal static void RecordNoReport(ServerRebootSchedule schedule, DateTime now)
    {
        schedule.UpdateOutcome = SystemUpdateOutcome.NoReport;
        schedule.UpdateAtUtc = now;
        schedule.UpdateDetail = "the order ended without a result from the agent";
    }

    private async Task NoReportAsync(ServerRebootSchedule schedule, DateTime now, CancellationToken ct)
    {
        RecordNoReport(schedule, now);
        await repository.SaveChangesAsync(ct).ConfigureAwait(false);
        logger.LogWarning("System update order {TaskId} of server {ServerId} ended without a result",
            schedule.UpdateTaskId, schedule.ServerId);
    }

    private async Task OrderAsync(ServerRebootSchedule schedule, DateTime occurrence, DateTime now, CancellationToken ct)
    {
        var when = occurrence.ToString("o", CultureInfo.InvariantCulture);
        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [ServerSystemUpdateOrder.OccurrenceEnvVar] = when,
            [ServerSystemUpdateOrder.NotAfterEnvVar] = when
        };
        var order = ServerTaskFactory.Operation(schedule.ServerId, ServerTaskNames.SystemUpdateBeforeReboot,
            OperationKind.SystemUpdateBeforeReboot, target: "-", env, timeoutSeconds: ServerSystemUpdateOrder.TimeoutSeconds);

        Reset(schedule, occurrence, SystemUpdateOutcome.Ordered, now);
        await repository.AddUpdateOrderAsync(schedule, order, ct).ConfigureAwait(false);
        await taskService.NotifyTaskQueuedAsync(order, ct: ct).ConfigureAwait(false);
        logger.LogInformation("System updates of server {ServerId} ordered as task {TaskId}", schedule.ServerId, order.Id);
        await audit.LogAsync("ServerSystemUpdateOrdered", ServerRebootScheduleService.AuditEntity, schedule.ServerId,
            Occurrence(occurrence, string.Create(CultureInfo.InvariantCulture, $"task {order.Id}")), ct).ConfigureAwait(false);
    }

    private static void Reset(ServerRebootSchedule schedule, DateTime occurrence, SystemUpdateOutcome outcome, DateTime now)
    {
        schedule.UpdateOccurrenceUtc = occurrence;
        schedule.UpdateOutcome = outcome;
        schedule.UpdateAtUtc = now;
        schedule.UpdatePackageCount = null;
        schedule.UpdateExitCode = null;
        schedule.UpdateDetail = null;
        schedule.UpdateRebootRequired = false;
        // An order gets its new task's id once saved; until then, never last night's.
        schedule.UpdateTaskId = null;
    }

    private static string Occurrence(DateTime occurrence, string what) =>
        string.Create(CultureInfo.InvariantCulture, $"reboot occurrence {occurrence:yyyy-MM-dd HH:mm} UTC: {what}");

    private static string Truncate(string value) => value.Length <= DetailMaxLength ? value : value[..DetailMaxLength];
}
