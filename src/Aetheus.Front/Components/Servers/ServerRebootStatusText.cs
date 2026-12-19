// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;

namespace Aetheus.Front.Components.Servers;

/// <summary>Recette R-8: the sentences that say a reboot schedule and what Aetheus last did with it (planned, done,
/// postponed, skipped, refused), for the planner and the server page. Times are written in UTC, said as such; the daily
/// time is written in the schedule's own zone, named.</summary>
internal static class ServerRebootStatusText
{
    public static string When(IStringLocalizer<AppStrings> l, ServerRebootScheduleDto schedule) =>
        string.Format(CultureInfo.CurrentCulture, l["ServerRebootDaily"].Value,
            string.Create(CultureInfo.InvariantCulture, $"{schedule.Hour:00}:{schedule.Minute:00}"), schedule.TimeZoneId);

    public static string Outcome(IStringLocalizer<AppStrings> l, ServerRebootScheduleDto schedule)
    {
        var at = Utc(schedule.LastOutcomeAtUtc);
        return schedule.LastOutcome switch
        {
            RebootScheduleOutcome.Postponed when schedule.OutcomeDetail == ServerRebootOrder.PackageCheckMissingDetail =>
                Format(l, "ServerRebootPostponedPackageCheckMissing", at),
            RebootScheduleOutcome.Postponed => Format(l, "ServerRebootPostponed", at, schedule.OutcomeDetail ?? string.Empty),
            RebootScheduleOutcome.Skipped => Skipped(l, schedule, at),
            RebootScheduleOutcome.Ordered => Ordered(l, schedule, at),
            _ => schedule.Enabled ? Planned(l, schedule) : l["ServerRebootDisabled"].Value
        };
    }

    /// <summary>O-36: the line that says what happened to the system updates before the last reboot (time, outcome,
    /// packages); null when none was ever tried, so the card shows nothing.</summary>
    public static string? Update(IStringLocalizer<AppStrings> l, ServerRebootScheduleDto schedule)
    {
        var at = Utc(schedule.UpdateAtUtc);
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
        schedule.NextRunUtc is { } next ? Format(l, "ServerRebootPlanned", Utc(next)) : l["ServerRebootDisabled"].Value;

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
        [RebootSkipReason.PackageCheckMissing] = ("ServerRebootSkippedPackageCheckMissing", false)
    };

    private static string Skipped(IStringLocalizer<AppStrings> l, ServerRebootScheduleDto schedule, string at)
    {
        if (!SkippedSentences.TryGetValue(schedule.SkipReason, out var sentence))
            return Format(l, "ServerRebootSkippedMissed", at);
        return sentence.WithDetail ? Format(l, sentence.Key, at, schedule.OutcomeDetail ?? string.Empty) : Format(l, sentence.Key, at);
    }

    private static string Ordered(IStringLocalizer<AppStrings> l, ServerRebootScheduleDto schedule, string at) => schedule.LastTaskStatus switch
    {
        TaskExecutionStatus.Success => Format(l, "ServerRebootDone", Utc(schedule.LastTaskCompletedAtUtc ?? schedule.LastOutcomeAtUtc)),
        TaskExecutionStatus.Failed when Enum.TryParse<RebootOrderRefusal>(schedule.LastTaskFailureReason, out var refusal)
            && Enum.IsDefined(refusal) && refusal != RebootOrderRefusal.None =>
            Format(l, "ServerRebootRefused", at, l["ServerRebootRefusal" + refusal].Value),
        TaskExecutionStatus.Failed => Format(l, "ServerRebootFailed", at),
        TaskExecutionStatus.Timeout => Format(l, "ServerRebootUnknown", at),
        TaskExecutionStatus.Cancelled => Format(l, "ServerRebootCancelled", at),
        _ => Format(l, "ServerRebootOrdered", at)
    };

    private static string Format(IStringLocalizer<AppStrings> l, string key, params object[] values) =>
        string.Format(CultureInfo.CurrentCulture, l[key].Value, values);

    private static string Utc(DateTime? value) => value is { } at
        ? string.Create(CultureInfo.InvariantCulture, $"{DateTime.SpecifyKind(at, DateTimeKind.Utc):dd/MM/yyyy HH:mm} UTC")
        : string.Empty;
}
