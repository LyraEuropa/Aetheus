// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Shared;

/// <summary>How a scheduled reboot holds the work of its server (<see cref="ServerRebootProgress"/>).</summary>
internal enum ServerRebootPhase
{
    /// <summary>The reboot is due, or will be within <see cref="ServerRebootProgress.NothingNewBefore"/>: no new step starts there.</summary>
    Due,

    /// <summary>The reboot is ordered or under way: nothing at all starts there until the host is back.</summary>
    Rebooting
}

/// <summary>A server held for its scheduled reboot, with the sentence a waiting run shows.</summary>
internal sealed record ServerRebootHold(ServerRebootPhase Phase, string Reason);

/// <summary>What decides whether a server is held for its scheduled reboot.</summary>
/// <param name="Order">The order that decides the last occurrence, read once one was given.</param>
/// <param name="UntakenSinceUtc">While no agent took that order: when the first of the orders left untaken in a row was given.</param>
internal sealed record ServerRebootHoldSource(
    ServerRebootSchedule Schedule, string ServerName, OsType OsType, string OsDescription, string? AgentCapabilitiesJson,
    RebootOrderEnd? Order, DateTime? UntakenSinceUtc = null);

/// <summary>What a postponed occurrence waits for, when it is not the name of what runs on the server.</summary>
internal static class ServerRebootPostponements
{
    /// <summary>The occurrence waits for an agent that does not do its part (it takes no order, refuses it, or is too old to
    /// check the packages): nothing says that the reboot will ever leave.</summary>
    public static bool WaitsForASilentAgent(string? detail) =>
        detail is ServerRebootOutcomeDetails.OrderLost or ServerRebootOrder.PackageCheckMissingDetail
        || detail?.StartsWith(ServerRebootOutcomeDetails.OrderRefused, StringComparison.Ordinal) == true;
}

/// <summary>
/// D21-28, changed on 2026-12-23: when the scheduled reboot of a server keeps work away from it. Nothing new starts from
/// <see cref="NothingNewBefore"/> before the hour, so that little is left to cut at the hour (<see cref="ServerRebootCut"/>).
/// The rule reads the state of the order itself, not only the time of the occurrence, so a reboot that leaves hours late
/// holds like one on time and an order that ended without a reboot holds nothing.
/// <list type="bullet">
/// <item>5 minutes before the hour, then due and not decided, or postponed because something runs or because of packages:
/// until it leaves, at most <see cref="HoldBound"/> after the hour. Later the steps start again: the reboot still leaves
/// when it can, and cuts them;</item>
/// <item>postponed because the agent takes no order, refuses it or cannot check its packages: at most
/// <see cref="SilentAgentBound"/> after the hour;</item>
/// <item>ordered: until a new agent process says whether its host rebooted, at most
/// <see cref="RebootOrderEnds.AgentBackBound"/> after the last sign of the order, even once its task is closed without a result (timed
/// out, its agent replaced, its result not reported); while no agent takes it, at most that long after the first order left
/// untaken, however many times it is given again (an agent that beats and takes no task); not at all once the order was refused, its command failed or it was
/// cancelled;</item>
/// <item>refused by the agent because something ran on the host or packages were being installed: as a postponement, without
/// waiting for the scheduler to record it (nothing slips in between the refusal and its next pass);</item>
/// <item>skipped, the host is known to have rebooted, or the schedule was disabled, changed or removed: never.</item>
/// </list>
/// Everything is read in the database: the backend may go down with the host it reboots, or run beside another one.
/// </summary>
internal static class ServerRebootProgress
{
    /// <summary>How long before the hour the server takes nothing new.</summary>
    public static readonly TimeSpan NothingNewBefore = TimeSpan.FromMinutes(5);

    /// <summary>The longest work waits, after the hour, for a reboot that has not left.</summary>
    public static readonly TimeSpan HoldBound = TimeSpan.FromHours(1);

    /// <summary>The longest it waits when the agent does not do its part.</summary>
    public static readonly TimeSpan SilentAgentBound = TimeSpan.FromMinutes(10);

    /// <summary>The marker every such wait carries, so a reader of the run's waiting reason recognises it.</summary>
    public const string WaitMarker = "(nightly reboot under way)";

    /// <summary>The waits for a reboot among the reasons of a dispatch pass, as one stored value; null when there is none.</summary>
    public static string? JoinWaits(IEnumerable<string> reasons)
    {
        var waits = string.Join(' ', reasons.Where(reason => reason.Contains(WaitMarker, StringComparison.Ordinal)));
        return waits.Length == 0 ? null : waits;
    }

    public static ServerRebootHold? Evaluate(ServerRebootHoldSource source, DateTime nowUtc)
    {
        var schedule = source.Schedule;
        // O-31b: Aetheus reboots Linux hosts only; and an agent that declares its capabilities without this one never will.
        if (!schedule.Enabled || OsTypeHelper.IsWindows(source.OsType, source.OsDescription)
            || (source.AgentCapabilitiesJson is { } capabilities
                && !AgentCapabilities.IsDeclared(capabilities, AgentCapabilities.HostReboot)))
            return null;

        // The scheduler's own floor: an occurrence already settled, or older than the schedule, is no longer due.
        var floor = Latest(schedule.UpdatedAtUtc, schedule.LastHandledOccurrenceUtc, nowUtc - ServerRebootOrder.MaxPostponement);
        var due = ServerRebootOccurrences.Between(schedule, floor, nowUtc);
        return due.Count > 0
            ? WhileDue(schedule, source.ServerName, due[^1], nowUtc)
            : WhileOrdered(schedule, source, nowUtc) ?? BeforeTheHour(schedule, source.ServerName, nowUtc);
    }

    private static ServerRebootHold? BeforeTheHour(ServerRebootSchedule schedule, string serverName, DateTime nowUtc) =>
        ServerRebootOccurrences.Next(schedule, nowUtc) is { } next && next - nowUtc <= NothingNewBefore
            ? Hold(ServerRebootPhase.Due,
                $"the reboot of '{serverName}' is due at {next:HH:mm} UTC; nothing new starts there in the {NothingNewBefore.TotalMinutes:0} minutes before.")
            : null;

    private static ServerRebootHold? WhileDue(ServerRebootSchedule schedule, string serverName, DateTime occurrence, DateTime nowUtc)
    {
        var postponed = schedule.LastOutcome == RebootScheduleOutcome.Postponed && schedule.LastOccurrenceUtc == occurrence;
        var until = occurrence + (postponed && ServerRebootPostponements.WaitsForASilentAgent(schedule.OutcomeDetail)
            ? SilentAgentBound
            : HoldBound);
        if (nowUtc >= until) return null;
        return postponed
            ? Hold(ServerRebootPhase.Due,
                $"the reboot of '{serverName}' due at {occurrence:HH:mm} UTC is postponed ({schedule.OutcomeDetail}); at most until {until:HH:mm} UTC.")
            : Hold(ServerRebootPhase.Due,
                $"the reboot of '{serverName}' is due at {occurrence:HH:mm} UTC and not decided yet; at most until {until:HH:mm} UTC.");
    }

    private static ServerRebootHold? WhileOrdered(ServerRebootSchedule schedule, ServerRebootHoldSource source, DateTime nowUtc)
    {
        if (schedule.LastOutcome != RebootScheduleOutcome.Ordered || schedule.LastOutcomeAtUtc is not { } ordered
            || schedule.UpdatedAtUtc > ordered || schedule.OutcomeDetail == ServerRebootOutcomeDetails.HostNotRebooted)
            return null;
        if (RefusedWhileBusy(source.Order))
            return WhileRefused(schedule, source.Order!, source.ServerName, nowUtc);
        if (EndedWithoutReboot(source.Order))
            return null;
        var until = Latest(ordered, source.Order?.AssignedAtUtc, source.Order?.StartedAtUtc, source.Order?.CompletedAtUtc);
        if (source.UntakenSinceUtc < until) until = source.UntakenSinceUtc.Value;
        until += RebootOrderEnds.AgentBackBound;
        return nowUtc >= until ? null : Hold(ServerRebootPhase.Rebooting,
            $"the reboot of '{source.ServerName}' was ordered at {ordered:HH:mm} UTC; waiting for its agent to come back (at most until {until:HH:mm} UTC).");
    }

    private static bool RefusedWhileBusy(RebootOrderEnd? order) =>
        order is not null && RebootOrderEnds.RefusalOf(order) is RebootOrderRefusal.ServerBusy or RebootOrderRefusal.PackagesInstalling;

    /// <summary>The agent refused the order because its host was busy: the occurrence is postponed, although the scheduler has
    /// not recorded it yet.</summary>
    private static ServerRebootHold? WhileRefused(ServerRebootSchedule schedule, RebootOrderEnd order, string serverName, DateTime nowUtc)
    {
        if (schedule.LastOccurrenceUtc is not { } occurrence) return null;
        // A refusal later than the bound still holds until the next pass of the scheduler, a minute later.
        var until = Latest(occurrence + HoldBound, order.CompletedAtUtc + SilentAgentBound);
        return nowUtc >= until ? null : Hold(ServerRebootPhase.Due,
            $"the reboot of '{serverName}' due at {occurrence:HH:mm} UTC was refused by its busy agent and is ordered again once it is idle; at most until {until:HH:mm} UTC.");
    }

    /// <summary>The order was refused, never taken, its command failed or it was cancelled. An order that was taken and ended
    /// otherwise is what a reboot looks like from here: that one still counts.</summary>
    private static bool EndedWithoutReboot(RebootOrderEnd? order) =>
        order is not null
        && (order.Status == TaskExecutionStatus.Cancelled || RebootOrderEnds.RefusalOf(order) is not null
            || RebootOrderEnds.Judge(order) is not (RebootOrderVerdict.Settled or RebootOrderVerdict.Taken));

    private static DateTime Latest(DateTime first, params ReadOnlySpan<DateTime?> others)
    {
        var latest = first;
        foreach (var other in others)
        {
            if (other > latest) latest = other.Value;
        }

        return latest;
    }

    private static ServerRebootHold Hold(ServerRebootPhase phase, FormattableString what) =>
        new(phase, "waits: " + what.ToString(CultureInfo.InvariantCulture) + " " + WaitMarker);
}
