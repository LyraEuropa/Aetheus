// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;

namespace Aetheus.Front.Components.Servers;

/// <summary>Recette R-8: the sentences that say a reboot schedule and what Aetheus last did with it (planned, done,
/// postponed, skipped, refused), for the planner and the server page. Every time is written in the schedule's own zone,
/// named, like its daily time; in UTC, said as such, when this browser does not know the zone.</summary>
internal static class ServerRebootStatusText
{
    public static string When(IStringLocalizer<AppStrings> l, ServerRebootScheduleDto schedule) =>
        string.Format(CultureInfo.CurrentCulture, l["ServerRebootDaily"].Value,
            string.Create(CultureInfo.InvariantCulture, $"{schedule.Hour:00}:{schedule.Minute:00}"), schedule.TimeZoneId);

    public static string Outcome(IStringLocalizer<AppStrings> l, ServerRebootScheduleDto schedule)
    {
        var at = At(schedule, schedule.LastOutcomeAtUtc);
        return schedule.LastOutcome switch
        {
            RebootScheduleOutcome.Postponed when schedule.OutcomeDetail == ServerRebootOrder.PackageCheckMissingDetail =>
                Format(l, "ServerRebootPostponedPackageCheckMissing", at),
            RebootScheduleOutcome.Postponed => Format(l, "ServerRebootPostponed", at, ServerRebootDetailText.Say(l, schedule.OutcomeDetail)),
            RebootScheduleOutcome.Skipped => Skipped(l, schedule, at),
            RebootScheduleOutcome.Ordered => Ordered(l, schedule, at),
            RebootScheduleOutcome.Rebooted => Format(l, "ServerRebootDone", at),
            _ => schedule.Enabled ? Planned(l, schedule) : l["ServerRebootDisabled"].Value
        };
    }

    /// <summary>O-36: the line that says what happened to the system updates before the last reboot (time, outcome,
    /// packages); null when none was ever tried, so the card shows nothing.</summary>
    public static string? Update(IStringLocalizer<AppStrings> l, ServerRebootScheduleDto schedule)
    {
        var at = At(schedule, schedule.UpdateAtUtc);
        return schedule.UpdateOutcome switch
        {
            SystemUpdateOutcome.Waiting => Format(l, "ServerSystemUpdateWaiting", at, schedule.UpdateDetail ?? string.Empty),
            SystemUpdateOutcome.Ordered => Format(l, "ServerSystemUpdateOrdered", at),
            SystemUpdateOutcome.Succeeded when schedule.UpdatePackageCount is { } count =>
                Format(l, "ServerSystemUpdateSucceeded", at, count),
            SystemUpdateOutcome.Succeeded => Format(l, "ServerSystemUpdateSucceededUnknownCount", at),
            SystemUpdateOutcome.Failed => Format(l, "ServerSystemUpdateFailed", at,
                schedule.UpdateExitCode?.ToString(CultureInfo.InvariantCulture) ?? "?"),
            SystemUpdateOutcome.TimedOut => Format(l, "ServerSystemUpdateTimedOut", at),
            SystemUpdateOutcome.Skipped => Format(l, "ServerSystemUpdateSkipped", at, schedule.UpdateDetail ?? string.Empty),
            SystemUpdateOutcome.NoReport => Format(l, "ServerSystemUpdateNoReport", at),
            _ => null
        };
    }

    public static string Planned(IStringLocalizer<AppStrings> l, ServerRebootScheduleDto schedule) =>
        schedule.NextRunUtc is { } next ? Format(l, "ServerRebootPlanned", At(schedule, next)) : l["ServerRebootDisabled"].Value;

    /// <summary>The sentence of each skip reason and whether it carries the outcome detail; a reason with no entry (missed,
    /// none) is the "missed" sentence.</summary>
    private static readonly Dictionary<RebootSkipReason, (string Key, bool WithDetail)> SkippedSentences = new()
    {
        [RebootSkipReason.ServerBusy] = ("ServerRebootSkippedBusy", true),
        [RebootSkipReason.NotRequired] = ("ServerRebootSkippedNotRequired", false),
        [RebootSkipReason.NeedUnknown] = ("ServerRebootSkippedNeedUnknown", false),
        [RebootSkipReason.PackagesInterrupted] = ("ServerRebootSkippedPackagesInterrupted", true),
        [RebootSkipReason.PackagesUnchecked] = ("ServerRebootSkippedPackagesUnchecked", false),
        [RebootSkipReason.PackageStateUnknown] = ("ServerRebootSkippedPackageStateUnknown", true),
        [RebootSkipReason.PackageCheckMissing] = ("ServerRebootSkippedPackageCheckMissing", false),
        [RebootSkipReason.AgentCannotReboot] = ("ServerRebootSkippedAgentCannotReboot", false),
        [RebootSkipReason.RebootUnknown] = ("ServerRebootSkippedRebootUnknown", false)
    };

    private static string Skipped(IStringLocalizer<AppStrings> l, ServerRebootScheduleDto schedule, string at)
    {
        if (schedule.SkipReason == RebootSkipReason.NotRebooted)
            return Format(l, "ServerRebootSkippedNotRebooted", at, NotRebooted(l, schedule));
        if (!SkippedSentences.TryGetValue(schedule.SkipReason, out var sentence))
            return Format(l, "ServerRebootSkippedMissed", at);
        return sentence.WithDetail ? Format(l, sentence.Key, at, ServerRebootDetailText.Say(l, schedule.OutcomeDetail)) : Format(l, sentence.Key, at);
    }

    /// <summary>How the last order of a skipped night ended without the host rebooting.</summary>
    private static string NotRebooted(IStringLocalizer<AppStrings> l, ServerRebootScheduleDto schedule) =>
        schedule.OutcomeDetail == ServerRebootOutcomeDetails.HostNotRebooted ? l["ServerRebootOrderWithoutReboot"].Value
        : Refusal(schedule) is { } refusal ? Format(l, "ServerRebootOrderRefused", l["ServerRebootRefusal" + refusal].Value)
        : CommandFailed(schedule) ? l["ServerRebootOrderFailed"].Value
        : l["ServerRebootOrderLost"].Value;

    private static RebootOrderRefusal? Refusal(ServerRebootScheduleDto schedule) =>
        schedule.LastTaskStatus == TaskExecutionStatus.Failed
        && Enum.TryParse<RebootOrderRefusal>(schedule.LastTaskFailureReason, out var refusal)
        && Enum.IsDefined(refusal) && refusal != RebootOrderRefusal.None
            ? refusal
            : null;

    /// <summary>The agent said that the command failed. A failure with a code of its own (the agent went down with its host, its
    /// result could not be reported) is what a reboot looks like from here, not a failed command.</summary>
    private static bool CommandFailed(ServerRebootScheduleDto schedule) =>
        schedule is { LastTaskStatus: TaskExecutionStatus.Failed, LastTaskFailureCode: null };

    private static string Ordered(IStringLocalizer<AppStrings> l, ServerRebootScheduleDto schedule, string at) => schedule.LastTaskStatus switch
    {
        // The command left; only the host, once it is back, says that it rebooted (Rebooted).
        TaskExecutionStatus.Success => Format(l, "ServerRebootCommandSent", At(schedule, schedule.LastTaskCompletedAtUtc ?? schedule.LastOutcomeAtUtc)),
        TaskExecutionStatus.Failed when Refusal(schedule) is { } refusal =>
            Format(l, "ServerRebootRefused", at, l["ServerRebootRefusal" + refusal].Value),
        TaskExecutionStatus.Failed when CommandFailed(schedule) => Format(l, "ServerRebootFailed", at),
        TaskExecutionStatus.Failed or TaskExecutionStatus.Timeout => Format(l, "ServerRebootUnknown", at),
        TaskExecutionStatus.Cancelled => Format(l, "ServerRebootCancelled", at),
        _ => Format(l, "ServerRebootOrdered", at)
    };

    private static string Format(IStringLocalizer<AppStrings> l, string key, params object[] values) =>
        string.Format(CultureInfo.CurrentCulture, l[key].Value, values);

    /// <summary>The times of the API reach the page in the browser's local time (<see cref="UtcToLocalDateTimeConverter"/>):
    /// they are brought back to UTC before being written in the schedule's zone.</summary>
    private static string At(ServerRebootScheduleDto schedule, DateTime? value)
    {
        if (value is not { } at) return string.Empty;
        var utc = at.Kind == DateTimeKind.Local ? at.ToUniversalTime() : DateTime.SpecifyKind(at, DateTimeKind.Utc);
        return TimeZoneInfo.TryFindSystemTimeZoneById(schedule.TimeZoneId, out var zone)
            ? string.Create(CultureInfo.InvariantCulture, $"{TimeZoneInfo.ConvertTimeFromUtc(utc, zone):dd/MM/yyyy HH:mm} ({schedule.TimeZoneId})")
            : string.Create(CultureInfo.InvariantCulture, $"{utc:dd/MM/yyyy HH:mm} UTC");
    }
}
