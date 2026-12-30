// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using Aetheus.Back.Components.Servers.Events;
using Aetheus.Back.Components.Tasks;
using Aetheus.Back.Configuration;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Services;
using Aetheus.Back.Services.DomainEvents;
using Aetheus.Shared.Components.Servers;

namespace Aetheus.Back.Components.Servers;

/// <summary>
/// Recette R-8 (option B of 2026-11-07): turns the due occurrence of each enabled reboot schedule into a reboot order for
/// the server's agent, through the typed server-action pipeline. User decisions of 2026-12-21: the reboot happens at every
/// occurrence, whether or not the host asks for one (they replace option A of O-31). User decision of 2026-12-23: its hour is
/// kept. Nothing new starts on the server from 5 minutes before (<see cref="ServerRebootProgress"/>), and the pipeline steps
/// that still run at the hour are cut (<see cref="ServerRebootWorkCutter"/>), so the order leaves in the same pass. A
/// production deployment under way, an update of the agent or of the system and a task of no pipeline end first
/// (<see cref="IServerRebootRepository.FindRunningWorkAsync"/>); what is only queued delays nothing. An occurrence still blocked
/// <see cref="ServerRebootOrder.MaxPostponement"/> after its time is skipped with its reason and a server alert. An
/// occurrence is settled once: ordered or skipped, never twice.
/// O-36: a reboot never follows an interrupted or failed dpkg. While packages are being installed it waits; when dpkg was
/// left half-done the night is skipped (<see cref="RebootSkipReason.PackagesInterrupted"/>) with a server alert; after
/// system updates that failed, timed out or never reported, it waits for a package check taken after them, and skips the
/// night (<see cref="RebootSkipReason.PackagesUnchecked"/>) when none comes within the postponement. A reading in which the
/// agent could not read the package state (<see cref="MachineRebootDataDto.PackageStateUnknown"/>) is never a clean one: it
/// postpones like an installation, and when the postponement runs out the night is skipped
/// (<see cref="RebootSkipReason.PackageStateUnknown"/>) with a server alert. An order the agent refused because packages
/// were being installed, because it could not read their state, or because something had started on the server, is a
/// postponement: it is ordered again within the same limit. Never a blind reboot: without the agent's package check (no
/// reading at all, or <see cref="MachineRebootDataDto.CollectedAtUtc"/> null: an agent older than O-36, which does not check
/// dpkg before rebooting either) it postpones within the same limit, waiting for an updated agent, then skips the night
/// (<see cref="RebootSkipReason.PackageCheckMissing"/>) with a server alert.
/// User decision of 2026-12-22: within one occurrence an order is given again only when it certainly never reached the reboot
/// command (never taken by an agent, or refused by it before). An order an agent took is never given again that night,
/// whatever became of its task: the host's next word settles it (<see cref="RebootOrderEnds"/>), else the night is said unknown
/// (<see cref="RebootSkipReason.RebootUnknown"/>) with one alert. No time of an agent's clock is compared with the
/// backend's.
/// </summary>
internal sealed class ServerRebootScheduler(
    IServerRebootRepository repository, ITaskService taskService, IAuditService audit, TimeProvider clock,
    IDomainEventDispatcher events, IUnexecutableTaskRefuser refuser, ServerRebootWorkCutter cutter, ILogger<ServerRebootScheduler> logger)
{
    /// <summary>How long after its last refusal an order the agent keeps refusing for the same reason is given again.</summary>
    internal static readonly TimeSpan RepeatedRefusalPace = TimeSpan.FromMinutes(30);

    /// <summary>O-36: the postponement detail while the reboot waits for a package check taken after failed updates.</summary>
    internal const string PackageCheckWait = ServerRebootOutcomeDetails.PackageCheck;

    /// <summary>O-36: the start of the postponement detail while the agent cannot read the host's package state; the
    /// agent's reason follows it.</summary>
    internal const string PackageStateUnknownWait = ServerRebootOutcomeDetails.PackageStateUnknown;

    /// <summary>How far back an occurrence is looked for: one day, the period of a daily schedule.</summary>
    private static readonly TimeSpan LookBack = TimeSpan.FromHours(24);

    private const int OrderTimeoutSeconds = 120;
    private const int DetailMaxLength = 200;

    public Task RunOnceAsync(CancellationToken ct) => EnabledRebootSchedulePass.RunAsync(repository, clock, HandleAsync, ct);

    private async Task HandleAsync(ServerRebootSchedule schedule, DateTime now, CancellationToken ct)
    {
        var lastOrder = await FollowLastOrderAsync(schedule, now, ct).ConfigureAwait(false);
        if (lastOrder.Settled)
            return;

        var floor = Max(schedule.UpdatedAtUtc, schedule.LastHandledOccurrenceUtc ?? DateTime.MinValue, now - LookBack);
        var due = ServerRebootOccurrences.Between(schedule, floor, now);
        if (due.Count == 0)
            return;

        var occurrence = due[^1];
        if (now - occurrence > ServerRebootOrder.MaxPostponement)
        {
            await SkipPastPostponementAsync(schedule, occurrence, now, ct).ConfigureAwait(false);
            return;
        }

        var refusals = await repository.GetRefusalsAsync(schedule.ServerId, occurrence, ct).ConfigureAwait(false);
        if (refusals is { Repeated: true }
            && await HoldAfterRefusalsAsync(schedule, occurrence, refusals, lastOrder, now, ct).ConfigureAwait(false))
            return;

        if (await AgentCannotRebootAsync(schedule, ct).ConfigureAwait(false))
        {
            await SkipWithAlertAsync(schedule, occurrence, RebootSkipReason.AgentCannotReboot, NoRebootRight, now, ct).ConfigureAwait(false);
            return;
        }

        var updatedForThis = schedule.UpdateOccurrenceUtc == occurrence;
        var packages = await HoldForPackagesAsync(schedule, occurrence, updatedForThis, lastOrder, now, ct).ConfigureAwait(false);
        if (packages.Held)
            return;

        // Never a blind reboot: the reading must exist and carry the agent's package check. An agent older than O-36 sends
        // none (no CollectedAtUtc, every package field null) and does not check dpkg before rebooting either, so its
        // "nothing installs" means "not looked". Wait, within the same postponement, for an updated agent; then skip with
        // an alert.
        if (packages.Reading?.CollectedAtUtc is null)
        {
            await PostponeAsync(schedule, occurrence, ServerRebootOrder.PackageCheckMissingDetail, now, ct).ConfigureAwait(false);
            return;
        }

        // An order the agent keeps refusing would most likely be refused again: no step is cut for it.
        var refusedAgain = refusals is { Repeated: true };
        if (!refusedAgain)
            await cutter.CutAsync(schedule, occurrence, now, ct).ConfigureAwait(false);
        var busy = await repository.FindRunningWorkAsync(schedule.ServerId, null, ct).ConfigureAwait(false);
        if (busy is not null)
        {
            await PostponeAsync(schedule, occurrence, refusedAgain ? ServerRebootOutcomeDetails.OrderRefused + refusals!.Reason : busy, now, ct).ConfigureAwait(false);
            return;
        }

        await OrderAsync(schedule, occurrence, now, ct).ConfigureAwait(false);
    }

    /// <summary>The agent refused <see cref="ServerRebootRefusals.RepeatedFrom"/> orders in a row for the same reason: an alert
    /// says it at once, with that reason, and the next orders are spaced by <see cref="RepeatedRefusalPace"/>.</summary>
    private async Task<bool> HoldAfterRefusalsAsync(
        ServerRebootSchedule schedule, DateTime occurrence, ServerRebootRefusals refusals, LastOrderOutcome lastOrder, DateTime now, CancellationToken ct)
    {
        // Reopened: this pass is the first one that sees the refusal, the next ones find the occurrence postponed.
        if (lastOrder.Reopened && refusals.Count == ServerRebootRefusals.RepeatedFrom)
        {
            var name = await ServerNameAsync(schedule, ct).ConfigureAwait(false);
            logger.LogWarning("The agent of server {ServerId} refused {Count} reboot orders in a row: {Reason}", schedule.ServerId, refusals.Count, refusals.Reason);
            await events.DispatchAsync(new ScheduledRebootSkippedEvent(schedule.ServerId, name, occurrence, RebootSkipReason.NotRebooted,
                string.Create(CultureInfo.InvariantCulture,
                    $"The scheduled reboot of {name} does not leave: its agent refused {refusals.Count} orders in a row ({RefusalText(refusals.Reason)}). "
                    + $"Tried again every {RepeatedRefusalPace.TotalMinutes:0} minutes until {occurrence + ServerRebootOrder.MaxPostponement:HH:mm} UTC."),
                now), ct).ConfigureAwait(false);
        }

        if (now >= refusals.LastAtUtc + RepeatedRefusalPace)
            return false;
        await PostponeAsync(schedule, occurrence, ServerRebootOutcomeDetails.OrderRefused + refusals.Reason, now, ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>The refusal the postponement detail names; null when it says something else.</summary>
    private static string? RefusedFor(string? detail) =>
        detail?.StartsWith(ServerRebootOutcomeDetails.OrderRefused, StringComparison.Ordinal) == true
            ? detail[ServerRebootOutcomeDetails.OrderRefused.Length..]
            : null;

    private static string RefusalText(string reason) => reason == nameof(RebootOrderRefusal.NotTheCurrentOrder)
        ? reason + ": the order was no longer the current one, or the agent could not get or read its confirmation from Aetheus"
        : reason;

    /// <summary>What the end of the last order means for this pass.</summary>
    /// <param name="Settled">No order may be given this pass: an agent took the last one, or the night was skipped.</param>
    /// <param name="CheckAfter">The occurrence is open again: only a reading of the agent received after this moment may let the
    /// reboot be ordered again.</param>
    /// <param name="LostDetail">What the reboot waits for when the order never reached the agent, or was refused without a word
    /// on the packages; null when packages are the reason.</param>
    /// <param name="Reopened">This pass opened the occurrence again.</param>
    private readonly record struct LastOrderOutcome(bool Settled, DateTime? CheckAfter = null, string? LostDetail = null, bool Reopened = false);

    private const string NoRebootRight =
        "its agent was installed without the right to reboot its host (install it again with that option)";

    /// <summary>What became of the last order (<see cref="RebootOrderEnds"/>). Its occurrence is never lost in silence: it is
    /// opened again, and ordered again within the postponement limit, when the order certainly never reached the reboot
    /// command; an order an agent took waits for the host's word (<see cref="FollowTakenAsync"/>); a failed command and an
    /// interrupted dpkg (O-36) skip the night at once.</summary>
    private async Task<LastOrderOutcome> FollowLastOrderAsync(ServerRebootSchedule schedule, DateTime now, CancellationToken ct)
    {
        if (schedule.LastOutcome is not (RebootScheduleOutcome.Ordered or RebootScheduleOutcome.Postponed)
            || schedule.LastOccurrenceUtc is not { } occurrence || schedule.UpdatedAtUtc >= occurrence || now - occurrence > LookBack)
            return default;

        // Postponed: the occurrence may have been opened again by that order on an earlier pass. It keeps counting on every
        // pass until a new order replaces it, so a reading taken after it is still required (never one taken before it).
        var reopened = schedule.LastOutcome == RebootScheduleOutcome.Postponed;
        if (await repository.FindOrderEndAsync(schedule.ServerId, occurrence, schedule.LastTaskId, ct).ConfigureAwait(false) is not { } order)
        {
            // Ordered without an order: the write that ties them was lost, and the agent's confirmation refuses that order.
            if (!reopened && schedule.LastTaskId is null) Reopen(schedule, occurrence);
            return default;
        }

        // Only this occurrence's own order: an order of an earlier night was taken and ended before this occurrence.
        if (reopened && !(order.CompletedAtUtc >= occurrence || order.AssignedAtUtc >= occurrence))
            return default;

        return order.Status == TaskExecutionStatus.Pending
            ? await FollowPendingAsync(schedule, occurrence, order, now, ct).ConfigureAwait(false)
            : await ApplyAsync(schedule, occurrence, order, reopened, now, ct).ConfigureAwait(false);
    }

    private async Task<bool> AgentCannotRebootAsync(ServerRebootSchedule schedule, CancellationToken ct) =>
        await repository.GetAgentCapabilitiesJsonAsync(schedule.ServerId, ct).ConfigureAwait(false) is { } capabilities
        && !AgentCapabilities.IsDeclared(capabilities, AgentCapabilities.HostReboot);

    /// <summary>An order no agent took yet. It is withdrawn, and the night given up with an alert, when its agent may not reboot its
    /// host or when the postponement ran out; an order the agent takes at that very moment is left to it.</summary>
    private async Task<LastOrderOutcome> FollowPendingAsync(
        ServerRebootSchedule schedule, DateTime occurrence, RebootOrderEnd order, DateTime now, CancellationToken ct)
    {
        var cannot = await AgentCannotRebootAsync(schedule, ct).ConfigureAwait(false);
        if (!cannot && now - occurrence <= ServerRebootOrder.MaxPostponement)
            return new LastOrderOutcome(true);
        var why = cannot ? NoRebootRight : string.Create(CultureInfo.InvariantCulture,
            $"no agent took its reboot order within {ServerRebootOrder.MaxPostponement.TotalHours:0} hours");
        if (await refuser.RefuseAsync(order.TaskId, cannot ? TaskFailureCodes.AgentIncompatible : TaskFailureCodes.InfrastructureMismatch,
                $"Reboot order withdrawn: {why}.", ct).ConfigureAwait(false))
            await SkipWithAlertAsync(schedule, occurrence, cannot ? RebootSkipReason.AgentCannotReboot : RebootSkipReason.NotRebooted,
                why, now, ct).ConfigureAwait(false);
        return new LastOrderOutcome(true);
    }

    /// <summary>An agent took the order and it ended without a refusal: the host may have rebooted, so no other order is given. A
    /// heartbeat that says it did settles the schedule by itself; here, the night is given up once the host is known not to have
    /// rebooted, or said unknown once nothing came within <see cref="ServerRebootOrder.MaxPostponement"/>.</summary>
    private async Task<LastOrderOutcome> FollowTakenAsync(
        ServerRebootSchedule schedule, DateTime occurrence, RebootOrderEnd order, DateTime now, CancellationToken ct)
    {
        if (RebootOrderEnds.IsKnownNotRebooted(schedule, order))
        {
            schedule.OutcomeDetail = ServerRebootOutcomeDetails.HostNotRebooted;
            await SkipWithAlertAsync(schedule, occurrence, RebootSkipReason.NotRebooted,
                "its agent took the reboot order and its host did not reboot", now, ct).ConfigureAwait(false);
        }
        else if (now >= order.AssignedAtUtc + ServerRebootOrder.MaxPostponement)
        {
            await SkipWithAlertAsync(schedule, occurrence, RebootSkipReason.RebootUnknown, string.Create(CultureInfo.InvariantCulture,
                $"its agent took the reboot order and nothing said within {ServerRebootOrder.MaxPostponement.TotalHours:0} hours whether its host rebooted"),
                now, ct).ConfigureAwait(false);
        }

        return new LastOrderOutcome(true);
    }

    private async Task<LastOrderOutcome> ApplyAsync(
        ServerRebootSchedule schedule, DateTime occurrence, RebootOrderEnd order, bool reopened, DateTime now, CancellationToken ct)
    {
        var verdict = RebootOrderEnds.Judge(order);
        switch (verdict)
        {
            case RebootOrderVerdict.Settled:
                return new LastOrderOutcome(reopened);
            case RebootOrderVerdict.Taken:
                return await FollowTakenAsync(schedule, occurrence, order, now, ct).ConfigureAwait(false);
            case RebootOrderVerdict.AlreadyRebooted:
                RebootOrderEnds.RecordRebooted(schedule, occurrence, order.CompletedAtUtc ?? now);
                await repository.SaveChangesAsync(ct).ConfigureAwait(false);
                logger.LogWarning("Server {ServerId} had already rebooted for {Occurrence:o}: its agent refused order {TaskId}, which this database gave again",
                    schedule.ServerId, occurrence, order.TaskId);
                return new LastOrderOutcome(true);
            case RebootOrderVerdict.PackagesInterrupted when reopened:
                return default;
            case RebootOrderVerdict.PackagesInterrupted:
                var detail = MachineRebootRecorder.Read(await repository.GetMachineRebootJsonAsync(schedule.ServerId, ct).ConfigureAwait(false))
                    ?.PackagesInterrupted ?? ServerRebootOutcomeDetails.RefusedInterrupted;
                await SkipInterruptedAsync(schedule, occurrence, detail, now, ct).ConfigureAwait(false);
                return new LastOrderOutcome(true);
            case RebootOrderVerdict.CommandFailed or RebootOrderVerdict.GivenUp:
                var how = verdict == RebootOrderVerdict.CommandFailed ? "its reboot command failed" : "its agent refused the reboot order";
                await SkipWithAlertAsync(schedule, occurrence, RebootSkipReason.NotRebooted,
                    $"{how} ({Truncate(order.FailureReason ?? "no reason given")})", now, ct).ConfigureAwait(false);
                return new LastOrderOutcome(true);
            default:
                if (!reopened) Reopen(schedule, occurrence);
                return new LastOrderOutcome(
                    Settled: false,
                    CheckAfter: verdict == RebootOrderVerdict.OrderAgain ? null : order.CompletedAtUtc ?? now,
                    LostDetail: LostDetailOf(verdict, order),
                    Reopened: !reopened);
        }
    }

    private static string? LostDetailOf(RebootOrderVerdict verdict, RebootOrderEnd order)
    {
        if (verdict != RebootOrderVerdict.AfterReading) return null;
        return RebootOrderEnds.RefusalOf(order) is { } refusal
            ? ServerRebootOutcomeDetails.OrderRefused + refusal
            : ServerRebootOutcomeDetails.OrderLost;
    }

    private static void Reopen(ServerRebootSchedule schedule, DateTime occurrence) =>
        schedule.LastHandledOccurrenceUtc = occurrence.AddTicks(-1);

    /// <summary>Why an occurrence past its postponement is skipped: missed when it never waited, else what it waited for.</summary>
    private static RebootSkipReason PastPostponementReason(ServerRebootSchedule schedule, DateTime occurrence)
    {
        if (schedule.LastOccurrenceUtc != occurrence)
            return RebootSkipReason.Missed;
        // Still "ordered" on an occurrence open again: its order ended without a reboot as the postponement ran out.
        if (schedule.LastOutcome == RebootScheduleOutcome.Ordered || schedule.OutcomeDetail == ServerRebootOutcomeDetails.OrderLost
            || RefusedFor(schedule.OutcomeDetail) is not null)
            return RebootSkipReason.NotRebooted;
        if (schedule.LastOutcome != RebootScheduleOutcome.Postponed)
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
        ServerRebootSchedule schedule, DateTime occurrence, bool updatedForThis, LastOrderOutcome lastOrder, DateTime now, CancellationToken ct)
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
        // were being installed, only a package check received after them may say dpkg is clean. After an order no agent took, that
        // reading says the agent is there. Both times are the backend's.
        if (CheckNeededAfter(schedule, updatedForThis, lastOrder.CheckAfter) is { } after
            && (reading?.ReceivedAtUtc is not { } received || received <= after))
        {
            await PostponeAsync(schedule, occurrence, lastOrder.LostDetail ?? PackageCheckWait, now, ct).ConfigureAwait(false);
            return new PackageGate(true, reading);
        }

        return new PackageGate(false, reading);
    }

    /// <summary>The latest moment a package check must follow: the end of failed updates of this occurrence, or the end of
    /// its last order (refused while packages were being installed, or never taken); null when no check is needed.</summary>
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

    /// <summary>No reboot this night: the agent never sent a package check before the postponement ran out (older than O-36,
    /// or no reading at all). The alert asks to update the agent.</summary>
    private async Task SkipCheckMissingAsync(ServerRebootSchedule schedule, DateTime occurrence, DateTime now, CancellationToken ct)
    {
        await SkipAsync(schedule, occurrence, RebootSkipReason.PackageCheckMissing, now, ct).ConfigureAwait(false);
        var name = await ServerNameAsync(schedule, ct).ConfigureAwait(false);
        await events.DispatchAsync(new HostPackagesInterruptedEvent(schedule.ServerId, name, occurrence,
            $"No scheduled reboot on {name}: its agent sends no package check (older than O-36) "
            + "and would reboot without checking dpkg. Update the agent.", now, StateUnknown: true), ct)
            .ConfigureAwait(false);
    }

    /// <summary>The occurrence is given up: it could not leave within the postponement. Whatever the reason, it is said on
    /// the schedule and in a server alert, since the host was not rebooted that night.</summary>
    private Task SkipPastPostponementAsync(ServerRebootSchedule schedule, DateTime occurrence, DateTime now, CancellationToken ct) =>
        PastPostponementReason(schedule, occurrence) switch
        {
            RebootSkipReason.PackageStateUnknown => SkipUnknownAsync(schedule, occurrence, now, ct),
            RebootSkipReason.PackageCheckMissing => SkipCheckMissingAsync(schedule, occurrence, now, ct),
            RebootSkipReason.ServerBusy => SkipWithAlertAsync(schedule, occurrence, RebootSkipReason.ServerBusy,
                string.Create(CultureInfo.InvariantCulture,
                    $"the server was still busy {ServerRebootOrder.MaxPostponement.TotalHours:0} hours after its time ({schedule.OutcomeDetail})"), now, ct),
            RebootSkipReason.PackagesUnchecked => SkipWithAlertAsync(schedule, occurrence, RebootSkipReason.PackagesUnchecked,
                "the system updates did not end cleanly and no package check taken after them said dpkg is clean", now, ct),
            RebootSkipReason.NotRebooted when RefusedFor(schedule.OutcomeDetail) is { } refusal => SkipWithAlertAsync(
                schedule, occurrence, RebootSkipReason.NotRebooted, string.Create(CultureInfo.InvariantCulture,
                    $"its agent still refused the order {ServerRebootOrder.MaxPostponement.TotalHours:0} hours after its time ({RefusalText(refusal)})"), now, ct),
            RebootSkipReason.NotRebooted => SkipWithAlertAsync(schedule, occurrence, RebootSkipReason.NotRebooted,
                string.Create(CultureInfo.InvariantCulture,
                    $"its reboot order never reached the agent or was refused by it, and could not be given again within {ServerRebootOrder.MaxPostponement.TotalHours:0} hours"), now, ct),
            var reason => SkipWithAlertAsync(schedule, occurrence, reason,
                string.Create(CultureInfo.InvariantCulture,
                    $"Aetheus did not see its time come within {ServerRebootOrder.MaxPostponement.TotalHours:0} hours (stopped or restarting)"), now, ct)
        };

    private async Task SkipWithAlertAsync(
        ServerRebootSchedule schedule, DateTime occurrence, RebootSkipReason reason, string why, DateTime now, CancellationToken ct)
    {
        await SkipAsync(schedule, occurrence, reason, now, ct).ConfigureAwait(false);
        var name = await ServerNameAsync(schedule, ct).ConfigureAwait(false);
        await events.DispatchAsync(new ScheduledRebootSkippedEvent(schedule.ServerId, name, occurrence, reason,
            $"No scheduled reboot on {name}: {why}.", now), ct).ConfigureAwait(false);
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
        if (reason is not (RebootSkipReason.ServerBusy or RebootSkipReason.PackagesInterrupted or RebootSkipReason.PackageStateUnknown)
            && !(reason == RebootSkipReason.NotRebooted && schedule.OutcomeDetail == ServerRebootOutcomeDetails.HostNotRebooted))
            schedule.OutcomeDetail = null;
        await repository.SaveChangesAsync(ct).ConfigureAwait(false);
        logger.LogWarning("Reboot of server {ServerId} skipped for {Occurrence:o}: {Reason}", schedule.ServerId, occurrence, reason);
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
