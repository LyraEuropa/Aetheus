// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using Aetheus.Back.Components.Servers.Events;
using Aetheus.Back.Components.Tasks;
using Aetheus.Back.Configuration;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Services.DomainEvents;
using Aetheus.Shared.Components.Servers;

namespace Aetheus.Back.Components.Servers;

/// <summary>
/// Recette R-8 (option B of 2026-11-07): turns the due occurrence of each enabled reboot schedule into a reboot order for
/// the server's agent, through the typed server-action pipeline. An occurrence waits while a pipeline step or a server
/// action runs on the server (postponed, with the name of what runs), at most <see cref="ServerRebootOrder.MaxPostponement"/>;
/// past that it is skipped with its reason. An occurrence is settled once: ordered or skipped, never twice. O-31 (option A
/// of 2026-12-13): an occurrence whose host does not ask for a reboot (its agent's last reading) is skipped at once as
/// <see cref="RebootSkipReason.NotRequired"/>, or <see cref="RebootSkipReason.NeedUnknown"/> when the agent never said.
/// O-36: a reboot never follows an interrupted or failed dpkg. While packages are being installed it waits; when dpkg was
/// left half-done the night is skipped (<see cref="RebootSkipReason.PackagesInterrupted"/>) with a server alert; after
/// system updates that failed, timed out or never reported, it waits for a package check taken after them, and skips the
/// night (<see cref="RebootSkipReason.PackagesUnchecked"/>) when none comes within the postponement. A reading in which the
/// agent could not read the package state (<see cref="MachineRebootDataDto.PackageStateUnknown"/>) is never a clean one: it
/// postpones like an installation, and when the postponement runs out the night is skipped
/// (<see cref="RebootSkipReason.PackageStateUnknown"/>) with a server alert. An order the agent refused because packages
/// were being installed, or because it could not read their state, is a postponement: it is ordered again within the same
/// limit. Never a blind reboot: a reading that asks for a reboot without the agent's package check
/// (<see cref="MachineRebootDataDto.CollectedAtUtc"/> null, an agent older than O-36, which does not check dpkg before
/// rebooting either) postpones within the same limit, waiting for an updated agent, then skips the night
/// (<see cref="RebootSkipReason.PackageCheckMissing"/>) with a server alert.
/// </summary>
internal sealed class ServerRebootScheduler(
    IServerRebootRepository repository, ITaskService taskService, IAuditService audit, TimeProvider clock,
    IDomainEventDispatcher events, ILogger<ServerRebootScheduler> logger)
{
    /// <summary>O-36: the postponement detail while the reboot waits for a package check taken after failed updates.</summary>
    internal const string PackageCheckWait = "a package check taken after the system updates (they did not end cleanly)";

    /// <summary>O-36: the start of the postponement detail while the agent cannot read the host's package state; the
    /// agent's reason follows it.</summary>
    internal const string PackageStateUnknownWait = "a package state the agent can read; its last reading failed: ";

    /// <summary>How far back an occurrence is looked for: one day, the period of a daily schedule.</summary>
    private static readonly TimeSpan LookBack = TimeSpan.FromHours(24);

    private const int OrderTimeoutSeconds = 120;
    private const int DetailMaxLength = 200;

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
        var refusal = await ReadRefusalAsync(schedule, now, ct).ConfigureAwait(false);
        if (refusal.Settled)
            return;

        var floor = Max(schedule.UpdatedAtUtc, schedule.LastHandledOccurrenceUtc ?? DateTime.MinValue, now - LookBack);
        var due = ServerRebootOccurrences.Between(schedule, floor, now);
        if (due.Count == 0)
            return;

        var occurrence = due[^1];
        if (now - occurrence > ServerRebootOrder.MaxPostponement)
        {
            var reason = PastPostponementReason(schedule, occurrence);
            if (reason == RebootSkipReason.PackageStateUnknown)
                await SkipUnknownAsync(schedule, occurrence, now, ct).ConfigureAwait(false);
            else if (reason == RebootSkipReason.PackageCheckMissing)
                await SkipCheckMissingAsync(schedule, occurrence, now, ct).ConfigureAwait(false);
            else
                await SkipAsync(schedule, occurrence, reason, now, ct).ConfigureAwait(false);
            return;
        }

        var updatedForThis = schedule.UpdateOccurrenceUtc == occurrence;
        var packages = await HoldForPackagesAsync(schedule, occurrence, updatedForThis, refusal.CheckAfter, now, ct).ConfigureAwait(false);
        if (packages.Held)
            return;

        // O-31 (option A of 2026-12-13): a reboot only when the host asks for one. Read before the busy check, so a host
        // that needs nothing is settled at once and never waits for its runs to end. O-36: the agent's report of the
        // updates of this occurrence counts too, before its next heartbeat carries the same answer.
        var required = updatedForThis && schedule.UpdateRebootRequired ? true : packages.Reading?.RebootRequired;
        if (required is not true)
        {
            await SkipAsync(schedule, occurrence, required is null ? RebootSkipReason.NeedUnknown : RebootSkipReason.NotRequired, now, ct)
                .ConfigureAwait(false);
            return;
        }

        // Never a blind reboot: the reading must carry the agent's package check. An agent older than O-36 sends none (no
        // CollectedAtUtc, every package field null) and does not check dpkg before rebooting either, so its "nothing
        // installs" means "not looked". Wait, within the same postponement, for an updated agent; then skip with an alert.
        if (packages.Reading?.CollectedAtUtc is null)
        {
            await PostponeAsync(schedule, occurrence, ServerRebootOrder.PackageCheckMissingDetail, now, ct).ConfigureAwait(false);
            return;
        }

        var busy = await repository.FindBusyTaskNameAsync(schedule.ServerId, null, ct).ConfigureAwait(false);
        if (busy is not null)
        {
            await PostponeAsync(schedule, occurrence, busy, now, ct).ConfigureAwait(false);
            return;
        }

        await OrderAsync(schedule, occurrence, now, ct).ConfigureAwait(false);
    }

    /// <summary>What the agent's refusal of the last order means for this pass.</summary>
    /// <param name="Settled">The night was skipped (dpkg left half-done): nothing more this pass.</param>
    /// <param name="CheckAfter">A refusal while packages were being installed reopened the occurrence: only a package
    /// check taken after it may let the reboot be ordered again.</param>
    private readonly record struct RefusalOutcome(bool Settled, DateTime? CheckAfter);

    /// <summary>O-36: the agent's refusal of the last order, for a package reason. Interrupted dpkg: the night is skipped
    /// with an alert. Packages being installed, or a package state the agent could not read: a postponement, not the end
    /// of the occurrence; it is reopened and ordered again within the postponement limit, once a package check taken after
    /// the refusal says nothing installs and could read everything.</summary>
    private async Task<RefusalOutcome> ReadRefusalAsync(ServerRebootSchedule schedule, DateTime now, CancellationToken ct)
    {
        // Postponed: the occurrence may have been reopened by that refusal on an earlier pass. It keeps counting on every
        // pass until a new order replaces it, so a package check taken after it is still required (never a reading taken
        // before it), each time the agent refuses again.
        var reopened = schedule.LastOutcome == RebootScheduleOutcome.Postponed;
        if ((schedule.LastOutcome != RebootScheduleOutcome.Ordered && !reopened) || schedule.LastTaskId is not { } lastOrder
            || schedule.LastOccurrenceUtc is not { } ordered
            || await repository.FindRefusalAsync(lastOrder, ct).ConfigureAwait(false) is not { } refused)
            return default;

        // Only the refusal of this occurrence's own order: an order of an earlier night ended before this occurrence.
        if (reopened)
            return ReopenedRefusal(refused, ordered, now);

        if (refused.Refusal == RebootOrderRefusal.PackagesInterrupted)
        {
            var detail = MachineRebootRecorder.Read(await repository.GetMachineRebootJsonAsync(schedule.ServerId, ct).ConfigureAwait(false))
                ?.PackagesInterrupted ?? "the agent refused the reboot: dpkg was left half-done";
            await SkipInterruptedAsync(schedule, ordered, detail, now, ct).ConfigureAwait(false);
            return new RefusalOutcome(true, null);
        }

        if (!Postpones(refused.Refusal) || now - ordered > ServerRebootOrder.MaxPostponement)
            return default;
        schedule.LastHandledOccurrenceUtc = ordered.AddTicks(-1);
        return new RefusalOutcome(false, refused.CompletedAtUtc ?? now);
    }

    /// <summary>The refusal of this occurrence's own order, seen on a pass after it reopened the occurrence: it still
    /// counts while it postpones and the postponement limit is not over.</summary>
    private static RefusalOutcome ReopenedRefusal(RefusedRebootOrder refused, DateTime ordered, DateTime now)
    {
        if (!Postpones(refused.Refusal) || refused.CompletedAtUtc is not { } refusedAt
            || refusedAt < ordered || now - ordered > ServerRebootOrder.MaxPostponement)
            return default;
        return new RefusalOutcome(false, refusedAt);
    }

    /// <summary>The agent's refusals that only postpone the reboot: it may still go once a later reading is clean.</summary>
    private static bool Postpones(RebootOrderRefusal refusal) =>
        refusal is RebootOrderRefusal.PackagesInstalling or RebootOrderRefusal.PackageStateUnknown;

    /// <summary>Why an occurrence past its postponement is skipped: missed when it never waited, else what it waited for.</summary>
    private static RebootSkipReason PastPostponementReason(ServerRebootSchedule schedule, DateTime occurrence)
    {
        if (schedule.LastOutcome != RebootScheduleOutcome.Postponed || schedule.LastOccurrenceUtc != occurrence)
            return RebootSkipReason.Missed;
        if (schedule.OutcomeDetail?.StartsWith(PackageStateUnknownWait, StringComparison.Ordinal) == true)
            return RebootSkipReason.PackageStateUnknown;
        if (schedule.OutcomeDetail == ServerRebootOrder.PackageCheckMissingDetail)
            return RebootSkipReason.PackageCheckMissing;
        return schedule.OutcomeDetail == PackageCheckWait ? RebootSkipReason.PackagesUnchecked : RebootSkipReason.ServerBusy;
    }

    /// <summary>The package gate and the reading it took: <paramref name="Held"/> when the occurrence waits or was skipped.</summary>
    private readonly record struct PackageGate(bool Held, MachineRebootDataDto? Reading);

    /// <summary>O-36: never a reboot while packages are installed, nor after dpkg was left half-done or failed updates
    /// without a clean package check taken after them.</summary>
    private async Task<PackageGate> HoldForPackagesAsync(
        ServerRebootSchedule schedule, DateTime occurrence, bool updatedForThis, DateTime? checkAfter, DateTime now, CancellationToken ct)
    {
        // The system updates ordered for this occurrence may still install what asks for the reboot. While their order is
        // queued or runs, the reboot waits (within the same postponement limit), never decided on a reading taken before
        // the updates ended.
        if (updatedForThis && schedule.UpdateTaskId is { } updateTask
            && await repository.IsTaskOpenAsync(updateTask, ct).ConfigureAwait(false))
        {
            await PostponeAsync(schedule, occurrence, ServerTaskNames.SystemUpdateBeforeReboot, now, ct).ConfigureAwait(false);
            return new PackageGate(true, null);
        }

        // An update order of this occurrence still "ordered" while its task is closed (the update pass failed, or the
        // task closed after it ran): it ended without the agent's report, whatever this pass met first. Recorded as such,
        // so the package check below is required after it.
        if (updatedForThis && schedule.UpdateOutcome == SystemUpdateOutcome.Ordered)
        {
            ServerSystemUpdateScheduler.RecordNoReport(schedule, now);
            await repository.SaveChangesAsync(ct).ConfigureAwait(false);
            logger.LogWarning("System update order {TaskId} of server {ServerId} ended without a result",
                schedule.UpdateTaskId, schedule.ServerId);
        }

        // Packages still being installed on the host (the update unit outlived its task, or apt, dpkg or
        // unattended-upgrades holds the dpkg lock), as the agent's last reading says: never a reboot in the middle of
        // dpkg, and what they install may still ask for the reboot. Same postponement limit.
        var reading = MachineRebootRecorder.Read(
            await repository.GetMachineRebootJsonAsync(schedule.ServerId, ct).ConfigureAwait(false));
        if (reading?.PackageActivity is { Length: > 0 } activity)
        {
            await PostponeAsync(schedule, occurrence, activity, now, ct).ConfigureAwait(false);
            return new PackageGate(true, reading);
        }

        // The agent could not read the package state (a reading failed): unknown is never clean, whenever it was read. Same
        // postponement as an installation; when it runs out, the night is skipped with an alert.
        if (reading?.PackageStateUnknown is { Length: > 0 } unknown)
        {
            await PostponeAsync(schedule, occurrence, PackageStateUnknownWait + unknown, now, ct).ConfigureAwait(false);
            return new PackageGate(true, reading);
        }

        // dpkg left half-done (an interrupted run, packages dpkg --audit reports): never a reboot on top of it.
        if (reading?.PackagesInterrupted is { Length: > 0 } interrupted)
        {
            await SkipInterruptedAsync(schedule, occurrence, interrupted, now, ct).ConfigureAwait(false);
            return new PackageGate(true, reading);
        }

        // After updates of this occurrence that failed, timed out or never reported, and after a refusal while packages
        // were being installed, only a package check taken after them may say dpkg is clean.
        if (CheckNeededAfter(schedule, updatedForThis, checkAfter) is { } after
            && (reading?.CollectedAtUtc is not { } collected || collected <= after))
        {
            await PostponeAsync(schedule, occurrence, PackageCheckWait, now, ct).ConfigureAwait(false);
            return new PackageGate(true, reading);
        }

        return new PackageGate(false, reading);
    }

    /// <summary>The latest moment a package check must follow: the end of failed updates of this occurrence, or the
    /// agent's refusal while packages were being installed; null when no check is needed.</summary>
    private static DateTime? CheckNeededAfter(ServerRebootSchedule schedule, bool updatedForThis, DateTime? checkAfter)
    {
        var updatesFailed = updatedForThis
            && schedule.UpdateOutcome is SystemUpdateOutcome.Failed or SystemUpdateOutcome.TimedOut or SystemUpdateOutcome.NoReport;
        if (!updatesFailed || schedule.UpdateAtUtc is not { } updateEnded)
            return checkAfter;
        return checkAfter is { } refused && refused >= updateEnded ? refused : updateEnded;
    }

    private async Task PostponeAsync(ServerRebootSchedule schedule, DateTime occurrence, string busy, DateTime now, CancellationToken ct)
    {
        var first = schedule.LastOutcome != RebootScheduleOutcome.Postponed || schedule.LastOccurrenceUtc != occurrence;
        schedule.LastOutcome = RebootScheduleOutcome.Postponed;
        schedule.LastOccurrenceUtc = occurrence;
        schedule.SkipReason = RebootSkipReason.None;
        schedule.OutcomeDetail = Truncate(busy);
        if (first)
            schedule.LastOutcomeAtUtc = now;
        await repository.SaveChangesAsync(ct).ConfigureAwait(false);
        if (first)
        {
            logger.LogInformation("Reboot of server {ServerId} postponed: {Task} is running", schedule.ServerId, busy);
            await audit.LogAsync("ServerRebootPostponed", ServerRebootScheduleService.AuditEntity, schedule.ServerId,
                Occurrence(occurrence, $"waiting for {schedule.OutcomeDetail}"), ct).ConfigureAwait(false);
        }
    }

    /// <summary>O-36: no reboot this night, dpkg was left half-done; the detail says why, and an alert asks for
    /// <c>dpkg --configure -a</c>.</summary>
    private async Task SkipInterruptedAsync(ServerRebootSchedule schedule, DateTime occurrence, string detail, DateTime now, CancellationToken ct)
    {
        schedule.OutcomeDetail = Truncate(detail);
        await SkipAsync(schedule, occurrence, RebootSkipReason.PackagesInterrupted, now, ct).ConfigureAwait(false);
        var name = await ServerNameAsync(schedule, ct).ConfigureAwait(false);
        await events.DispatchAsync(new HostPackagesInterruptedEvent(schedule.ServerId, name, occurrence,
            $"No scheduled reboot on {name}: {schedule.OutcomeDetail}. Run 'dpkg --configure -a' on the host.", now), ct)
            .ConfigureAwait(false);
    }

    /// <summary>O-36: no reboot this night, the agent could not read the package state until the postponement ran out;
    /// the detail keeps the agent's last reason, and an alert says it.</summary>
    private async Task SkipUnknownAsync(ServerRebootSchedule schedule, DateTime occurrence, DateTime now, CancellationToken ct)
    {
        schedule.OutcomeDetail = Truncate(schedule.OutcomeDetail![PackageStateUnknownWait.Length..]);
        await SkipAsync(schedule, occurrence, RebootSkipReason.PackageStateUnknown, now, ct).ConfigureAwait(false);
        var name = await ServerNameAsync(schedule, ct).ConfigureAwait(false);
        await events.DispatchAsync(new HostPackagesInterruptedEvent(schedule.ServerId, name, occurrence,
            $"No scheduled reboot on {name}: the agent could not read the package state ({schedule.OutcomeDetail}). "
            + "A reboot never follows an unknown state: check that reading on the host.", now, StateUnknown: true), ct)
            .ConfigureAwait(false);
    }

    /// <summary>No reboot this night: the host asked for one, but its agent never sent a package check before the
    /// postponement ran out (older than O-36). The alert asks to update the agent.</summary>
    private async Task SkipCheckMissingAsync(ServerRebootSchedule schedule, DateTime occurrence, DateTime now, CancellationToken ct)
    {
        await SkipAsync(schedule, occurrence, RebootSkipReason.PackageCheckMissing, now, ct).ConfigureAwait(false);
        var name = await ServerNameAsync(schedule, ct).ConfigureAwait(false);
        await events.DispatchAsync(new HostPackagesInterruptedEvent(schedule.ServerId, name, occurrence,
            $"No scheduled reboot on {name}: the host asks for one, but its agent sends no package check (older than O-36) "
            + "and would reboot without checking dpkg. Update the agent.", now, StateUnknown: true), ct)
            .ConfigureAwait(false);
    }

    private async Task<string> ServerNameAsync(ServerRebootSchedule schedule, CancellationToken ct) =>
        await repository.GetServerNameAsync(schedule.ServerId, ct).ConfigureAwait(false)
        ?? schedule.ServerId.ToString(CultureInfo.InvariantCulture);

    private async Task SkipAsync(ServerRebootSchedule schedule, DateTime occurrence, RebootSkipReason reason, DateTime now, CancellationToken ct)
    {
        schedule.LastHandledOccurrenceUtc = occurrence;
        schedule.LastOutcome = RebootScheduleOutcome.Skipped;
        schedule.LastOccurrenceUtc = occurrence;
        schedule.LastOutcomeAtUtc = now;
        schedule.SkipReason = reason;
        if (reason is not (RebootSkipReason.ServerBusy or RebootSkipReason.PackagesInterrupted or RebootSkipReason.PackageStateUnknown))
            schedule.OutcomeDetail = null;
        await repository.SaveChangesAsync(ct).ConfigureAwait(false);
        // NotRequired is the normal nightly outcome of a host with nothing to apply: information, not a warning. The other
        // reasons (need unknown, missed, server busy past the postponement) are real anomalies.
        logger.Log(reason == RebootSkipReason.NotRequired ? LogLevel.Information : LogLevel.Warning,
            "Reboot of server {ServerId} skipped for {Occurrence:o}: {Reason}", schedule.ServerId, occurrence, reason);
        await audit.LogAsync("ServerRebootSkipped", ServerRebootScheduleService.AuditEntity, schedule.ServerId,
            Occurrence(occurrence, reason.ToString()), ct).ConfigureAwait(false);
    }

    private async Task OrderAsync(ServerRebootSchedule schedule, DateTime occurrence, DateTime now, CancellationToken ct)
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [ServerRebootOrder.ScheduleVersionEnvVar] = schedule.Version.ToString(CultureInfo.InvariantCulture),
            [ServerRebootOrder.OccurrenceEnvVar] = occurrence.ToString("o", CultureInfo.InvariantCulture),
            [ServerRebootOrder.NotAfterEnvVar] = (occurrence + ServerRebootOrder.MaxPostponement).ToString("o", CultureInfo.InvariantCulture)
        };
        var order = ServerTaskFactory.Operation(schedule.ServerId, ServerTaskNames.ScheduledReboot, OperationKind.ServerReboot,
            target: "-", env, timeoutSeconds: OrderTimeoutSeconds);

        schedule.LastHandledOccurrenceUtc = occurrence;
        schedule.LastOutcome = RebootScheduleOutcome.Ordered;
        schedule.LastOccurrenceUtc = occurrence;
        schedule.LastOutcomeAtUtc = now;
        schedule.SkipReason = RebootSkipReason.None;
        schedule.OutcomeDetail = null;
        await repository.AddOrderAsync(schedule, order, ct).ConfigureAwait(false);
        await taskService.NotifyTaskQueuedAsync(order, ct: ct).ConfigureAwait(false);
        logger.LogInformation("Reboot of server {ServerId} ordered as task {TaskId}", schedule.ServerId, order.Id);
        await audit.LogAsync("ServerRebootOrdered", ServerRebootScheduleService.AuditEntity, schedule.ServerId,
            Occurrence(occurrence, string.Create(CultureInfo.InvariantCulture, $"task {order.Id}, schedule version {schedule.Version}")), ct)
            .ConfigureAwait(false);
    }

    private static string Occurrence(DateTime occurrence, string what) =>
        string.Create(CultureInfo.InvariantCulture, $"occurrence {occurrence:yyyy-MM-dd HH:mm} UTC: {what}");

    private static string Truncate(string value) => value.Length <= DetailMaxLength ? value : value[..DetailMaxLength];

    private static DateTime Max(DateTime a, DateTime b, DateTime c) =>
        new DateTime(Math.Max(Math.Max(a.Ticks, b.Ticks), c.Ticks), DateTimeKind.Utc);
}

/// <summary>Runs <see cref="ServerRebootScheduler"/> on the live colour only, every scheduler interval.</summary>
internal sealed class ServerRebootSchedulerService(
    IServiceScopeFactory scopeFactory, ILogger<ServerRebootSchedulerService> logger, TimeProvider timeProvider,
    IPostgresLeaderLease leaderLease) : LeaderBackgroundService(leaderLease, "aetheus:server-reboot-scheduler")
{
    protected override async Task RunLeaderLoopAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(BackendRuntimeDefaults.SchedulerCheckInterval, timeProvider);
        do
        {
            await RunPassAsync(stoppingToken).ConfigureAwait(false);
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }

    /// <summary>One pass, in its own scope. A failed pass is logged and retried at the next tick: a background
    /// service that throws would stop for good. O-36: the system updates before the reboots run first, in a scope and a
    /// failure handling of their own, so a failure there never keeps the reboot decisions from being taken.</summary>
    internal async Task RunPassAsync(CancellationToken stoppingToken)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<ServerSystemUpdateScheduler>().RunOnceAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "System update scheduler pass failed");
        }

        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<ServerRebootScheduler>().RunOnceAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Server reboot scheduler pass failed");
        }
    }
}
