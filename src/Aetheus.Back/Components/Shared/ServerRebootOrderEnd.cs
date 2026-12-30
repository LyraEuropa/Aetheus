// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Services;

namespace Aetheus.Back.Components.Shared;

/// <summary>What the state of a reboot order says of its occurrence (user decision of 2026-12-22). Only an order that certainly
/// never reached the reboot command is given again: never taken by an agent, or refused by it before that command.</summary>
internal enum RebootOrderVerdict
{
    /// <summary>Nothing to do: the order is still open, or someone ended it (cancelled, the schedule changed, disabled or
    /// removed).</summary>
    Settled,

    /// <summary>Refused because something ran on the server: given again as soon as it is idle.</summary>
    OrderAgain,

    /// <summary>Refused because packages were being installed, or their state could not be read: given again after a package
    /// check received since.</summary>
    AfterPackageCheck,

    /// <summary>Never taken by an agent, or not confirmed to it: given again after a reading of the agent received since.</summary>
    AfterReading,

    /// <summary>An agent took the order and it ended without a refusal (executed, timed out, its agent went down, its result could
    /// not be reported): the host may have rebooted, so it is never given again. The host's next word settles it.</summary>
    Taken,

    /// <summary>The agent said that the reboot command failed.</summary>
    CommandFailed,

    /// <summary>The agent refused because dpkg was left half-done.</summary>
    PackagesInterrupted,

    /// <summary>Refused because the host already rebooted for this occurrence, as its own record says: this database was restored
    /// from a copy older than that reboot.</summary>
    AlreadyRebooted,

    /// <summary>Refused for a reason that a second order would meet again.</summary>
    GivenUp
}

/// <summary>The order task of a schedule, read in one statement. Every time in it was written by the backend.</summary>
/// <param name="AgentSessionId">The agent process that took the order.</param>
/// <param name="TakerSeenAtUtc">The last heartbeat of the server while that very process is still its agent; null when another
/// one replaced it or nobody took the order.</param>
internal sealed record RebootOrderEnd(
    int TaskId, TaskExecutionStatus Status, string? FailureCode, string? FailureReason, DateTime? AssignedAtUtc, DateTime? StartedAtUtc,
    DateTime? CompletedAtUtc, string? AgentSessionId, DateTime? TakerSeenAtUtc);

/// <summary>Reads what became of a reboot order, for the scheduler (give it again, wait or give up), the confirmation, the hold
/// of the server's work and the heartbeat that reports a restart, so that they never disagree.</summary>
internal static class RebootOrderEnds
{
    /// <summary>The longest work waits for a host that does not come back. A reboot takes under 5 minutes.</summary>
    public static readonly TimeSpan AgentBackBound = TimeSpan.FromMinutes(10);

    public static RebootOrderVerdict Judge(RebootOrderEnd order)
    {
        if (RefusalOf(order) is { } refusal) return OfRefusal(refusal);
        return order switch
        {
            {
                Status: TaskExecutionStatus.Pending or TaskExecutionStatus.Assigned or TaskExecutionStatus.Running
                or TaskExecutionStatus.Cancelled
            } => RebootOrderVerdict.Settled,
            { AssignedAtUtc: null } => RebootOrderVerdict.AfterReading,
            // A refusal whose reason this backend does not know: the command was not run, and why is not known.
            { FailureCode: TaskFailureCodes.RebootRefused } => RebootOrderVerdict.GivenUp,
            { Status: TaskExecutionStatus.Failed, FailureCode: null } => RebootOrderVerdict.CommandFailed,
            _ => RebootOrderVerdict.Taken
        };
    }

    /// <summary>Why the agent did not execute the order; null when it did not refuse it.</summary>
    public static RebootOrderRefusal? RefusalOf(RebootOrderEnd order) =>
        order is { Status: TaskExecutionStatus.Failed, FailureCode: TaskFailureCodes.RebootRefused }
        && Enum.TryParse<RebootOrderRefusal>(order.FailureReason, out var refusal) && Enum.IsDefined(refusal)
            ? refusal
            : null;

    /// <summary>The host did not reboot after an order its agent took: another process of it came back on the same boot (written on
    /// the schedule by its heartbeat), or the very process that took the order still beats
    /// <see cref="AgentBackBound"/> after its end.</summary>
    public static bool IsKnownNotRebooted(ServerRebootSchedule schedule, RebootOrderEnd order) =>
        schedule.OutcomeDetail == ServerRebootOutcomeDetails.HostNotRebooted
        || order.TakerSeenAtUtc >= (order.CompletedAtUtc ?? order.AssignedAtUtc) + AgentBackBound;

    /// <summary>Records on the schedule what a new agent process says of its host, when an order of the last occurrence was taken
    /// by an earlier process, at most <see cref="ServerRebootOrder.MaxPostponement"/> before. Kept in the database: the reboot may
    /// take the backend down with its host, and the order's task ends as replaced or timed out, whatever the host did. A
    /// reboot corrects a night already given up because nothing had said it.</summary>
    /// <param name="agentSessionId">The process that reports: the one that took the order speaks of an earlier restart.</param>
    public static bool TryRecordRestart(
        ServerRebootSchedule schedule, RebootOrderEnd order, HostRebootVerdict hostRebooted, string? agentSessionId, DateTime reportedAtUtc)
    {
        if (schedule.LastOccurrenceUtc is not { } occurrence || schedule.UpdatedAtUtc >= occurrence
            || order.Status == TaskExecutionStatus.Cancelled || order.AssignedAtUtc is not { } taken
            || taken < occurrence || reportedAtUtc < taken || reportedAtUtc > taken + ServerRebootOrder.MaxPostponement
            || (order.AgentSessionId is not null && order.AgentSessionId == agentSessionId))
            return false;
        if (hostRebooted == HostRebootVerdict.Yes && AwaitsItsHost(schedule))
        {
            RecordRebooted(schedule, occurrence, reportedAtUtc);
            return true;
        }

        if (hostRebooted != HostRebootVerdict.No || schedule.LastOutcome != RebootScheduleOutcome.Ordered || RefusalOf(order) is not null)
            return false;
        schedule.OutcomeDetail = ServerRebootOutcomeDetails.HostNotRebooted;
        return true;
    }

    /// <summary>The occurrence is closed: its host said that it rebooted.</summary>
    public static void RecordRebooted(ServerRebootSchedule schedule, DateTime occurrence, DateTime reportedAtUtc)
    {
        schedule.LastHandledOccurrenceUtc = occurrence;
        schedule.LastOutcome = RebootScheduleOutcome.Rebooted;
        schedule.LastOutcomeAtUtc = reportedAtUtc;
        schedule.SkipReason = RebootSkipReason.None;
        schedule.OutcomeDetail = null;
    }

    private static bool AwaitsItsHost(ServerRebootSchedule schedule) =>
        schedule.LastOutcome is RebootScheduleOutcome.Ordered or RebootScheduleOutcome.Postponed
        || schedule is { LastOutcome: RebootScheduleOutcome.Skipped, SkipReason: RebootSkipReason.NotRebooted or RebootSkipReason.RebootUnknown };

    private static RebootOrderVerdict OfRefusal(RebootOrderRefusal refusal) => refusal switch
    {
        RebootOrderRefusal.ServerBusy => RebootOrderVerdict.OrderAgain,
        RebootOrderRefusal.PackagesInstalling or RebootOrderRefusal.PackageStateUnknown => RebootOrderVerdict.AfterPackageCheck,
        // The backend's own answer, or the agent's when it could not ask (a failed confirmation): the reading paces the retries.
        RebootOrderRefusal.NotTheCurrentOrder => RebootOrderVerdict.AfterReading,
        RebootOrderRefusal.PackagesInterrupted => RebootOrderVerdict.PackagesInterrupted,
        RebootOrderRefusal.AlreadyRebooted => RebootOrderVerdict.AlreadyRebooted,
        RebootOrderRefusal.Expired or RebootOrderRefusal.NotARebootOrder or RebootOrderRefusal.RebootAlreadyRun
            or RebootOrderRefusal.RebootRecordUnavailable => RebootOrderVerdict.GivenUp,
        _ => RebootOrderVerdict.Settled
    };
}
