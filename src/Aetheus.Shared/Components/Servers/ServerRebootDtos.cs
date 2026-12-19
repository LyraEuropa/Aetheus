// SPDX-License-Identifier: EUPL-1.2
using System.ComponentModel.DataAnnotations;
using Aetheus.Shared.Components.Tasks;

namespace Aetheus.Shared.Components.Servers;

/// <summary>Recette R-8 (option B of 2026-11-07): what a reboot order carries to the agent, and the bounds every side
/// applies to it. The order is a typed task of the server-action pipeline (<see cref="OperationKind.ServerReboot"/>);
/// these values ride in its environment.</summary>
public static class ServerRebootOrder
{
    /// <summary>The schedule version the order was emitted for: the agent's confirmation fails once it changed.</summary>
    public const string ScheduleVersionEnvVar = "AETHEUS_REBOOT_SCHEDULE_VERSION";

    /// <summary>The occurrence the order serves, ISO 8601 UTC.</summary>
    public const string OccurrenceEnvVar = "AETHEUS_REBOOT_OCCURRENCE_UTC";

    /// <summary>The moment past which the agent refuses the order on its own, ISO 8601 UTC.</summary>
    public const string NotAfterEnvVar = "AETHEUS_REBOOT_NOT_AFTER_UTC";

    /// <summary>The time zone that means "UTC" in a schedule.</summary>
    public const string UtcTimeZone = "UTC";

    /// <summary>How long an occurrence may wait for its server to be idle before it is skipped; also how long an order
    /// stays valid after its occurrence.</summary>
    public static readonly TimeSpan MaxPostponement = TimeSpan.FromMinutes(60);

    /// <summary>Duration the planner draws for a reboot: the host is away a few minutes.</summary>
    public const int PlannedMinutes = 5;

    /// <summary>The postponement detail while the host asks for a reboot but its agent sends no package check (an agent
    /// older than O-36, see <see cref="RebootSkipReason.PackageCheckMissing"/>). Kept in English like every detail; the
    /// front recognises it to say it in the user's language.</summary>
    public const string PackageCheckMissingDetail =
        "an agent that checks the host's packages before a reboot (this agent is older than O-36: update it)";
}

/// <summary>O-31b: the <see cref="Aetheus.Shared.Components.Shared.ApiError.Code"/> values of a refused reboot schedule
/// save, which the front says in the user's language.</summary>
public static class ServerRebootErrorCodes
{
    /// <summary>O-31b: a reboot schedule is refused on a Windows server (400); only Linux agents reboot their host through
    /// Aetheus (decision of 2026-12-13).</summary>
    public const string WindowsServer = "ServerRebootWindowsServer";
}

/// <summary>What the scheduler last did for a schedule.</summary>
public enum RebootScheduleOutcome
{
    /// <summary>No occurrence handled yet.</summary>
    None = 0,

    /// <summary>The reboot order was handed to the agent; the task says how it ended.</summary>
    Ordered = 1,

    /// <summary>The occurrence waits for the server to be idle (<see cref="ServerRebootScheduleDto.OutcomeDetail"/> names
    /// what runs).</summary>
    Postponed = 2,

    /// <summary>The occurrence was given up; <see cref="ServerRebootScheduleDto.SkipReason"/> says why.</summary>
    Skipped = 3
}

public enum RebootSkipReason
{
    None = 0,

    /// <summary>Something still ran on the server when the postponement ran out.</summary>
    ServerBusy = 1,

    /// <summary>Aetheus did not run at the time of the occurrence (stopped or restarting) and its window is over.</summary>
    Missed = 2,

    /// <summary>O-31 (option A of 2026-12-13): the host did not ask for a reboot (no <c>/var/run/reboot-required</c>), so none
    /// was ordered.</summary>
    NotRequired = 3,

    /// <summary>O-31: the agent never said whether its host needs a reboot (an older agent, a Windows agent, or no reading yet). A reboot is
    /// ordered only when the host asked for one, never on a guess.</summary>
    NeedUnknown = 4,

    /// <summary>O-36: dpkg was left half-done on the host (an interrupted run, packages <c>dpkg --audit</c> reports), as the
    /// agent's reading or its refusal says: no reboot that night, and a server alert asks for <c>dpkg --configure -a</c>.</summary>
    PackagesInterrupted = 5,

    /// <summary>O-36: the system updates of the night failed, timed out or never reported, and no package check taken after
    /// them said dpkg was clean before the postponement ran out: a reboot never follows a failed dpkg.</summary>
    PackagesUnchecked = 6,

    /// <summary>O-36: the agent could not read the host's package state (<c>systemctl show</c>, the kernel's lock table,
    /// the dpkg lock files, dpkg's journal or <c>dpkg --audit</c> failed) on every reading of the postponement: an unknown
    /// state is never taken for a clean one, so no reboot that night, and a server alert says what could not be read.</summary>
    PackageStateUnknown = 7,

    /// <summary>The host asked for a reboot, but its agent sent no package check with that reading (no
    /// <see cref="MachineRebootDataDto.CollectedAtUtc"/>): an agent older than O-36, which neither reads the dpkg state nor
    /// checks it before rebooting. A reboot is never blind: it waited within the postponement for an updated agent, then the
    /// night was skipped with a server alert that asks to update the agent.</summary>
    PackageCheckMissing = 8
}

/// <summary>Why the backend refuses to confirm a reboot order to the agent.</summary>
public enum RebootOrderRefusal
{
    None = 0,
    NotARebootOrder = 1,
    ScheduleRemoved = 2,
    ScheduleDisabled = 3,
    ScheduleChanged = 4,
    NotTheCurrentOrder = 5,
    ServerBusy = 6,
    Expired = 7,

    /// <summary>O-36: the agent found packages being installed on its host (the system update unit still running, or the
    /// dpkg lock held): it does not reboot in the middle of an installation. The backend postpones and orders again within
    /// the postponement limit.</summary>
    PackagesInstalling = 8,

    /// <summary>O-36: the agent found dpkg left half-done on its host (an interrupted run, packages <c>dpkg --audit</c>
    /// reports): a reboot never follows a failed dpkg. The backend skips the night and raises a server alert.</summary>
    PackagesInterrupted = 9,

    /// <summary>O-36: the agent could not read its host's package state right before the reboot (see
    /// <see cref="MachineRebootDataDto.PackageStateUnknown"/>): an unknown state is never taken for a clean one. The
    /// backend treats it like <see cref="PackagesInstalling"/>: it postpones and orders again, within the postponement limit,
    /// only once a reading taken after the refusal is clean.</summary>
    PackageStateUnknown = 10
}

/// <summary>The backend's answer to an agent about to execute a reboot order.</summary>
public sealed record RebootOrderConfirmationDto
{
    public bool Allowed { get; init; }
    public RebootOrderRefusal Refusal { get; init; }
}

/// <summary>A server's reboot schedule as the server page and the planner show it.</summary>
public sealed record ServerRebootScheduleDto
{
    public int ServerId { get; init; }
    public string ServerName { get; init; } = string.Empty;
    public bool Enabled { get; init; }

    /// <summary>Hour and minute of the daily reboot, in <see cref="TimeZoneId"/>.</summary>
    public int Hour { get; init; }
    public int Minute { get; init; }

    /// <summary><c>UTC</c> or an IANA zone (<c>Europe/Paris</c>).</summary>
    public string TimeZoneId { get; init; } = ServerRebootOrder.UtcTimeZone;

    /// <summary>Raised by every change: an order emitted for an older version is refused.</summary>
    public int Version { get; init; }

    public DateTime UpdatedAtUtc { get; init; }
    public string UpdatedBy { get; init; } = string.Empty;
    public DateTime? NextRunUtc { get; init; }

    public RebootScheduleOutcome LastOutcome { get; init; }
    public DateTime? LastOutcomeAtUtc { get; init; }
    public DateTime? LastOccurrenceUtc { get; init; }
    public RebootSkipReason SkipReason { get; init; }

    /// <summary>For a postponement or a busy skip: the name of the task that was running.</summary>
    public string? OutcomeDetail { get; init; }

    /// <summary>The order task of the last <see cref="RebootScheduleOutcome.Ordered"/> outcome, when there is one.</summary>
    public int? LastTaskId { get; init; }
    public TaskExecutionStatus? LastTaskStatus { get; init; }
    public DateTime? LastTaskCompletedAtUtc { get; init; }
    public string? LastTaskFailureReason { get; init; }

    /// <summary>True when the caller administers the server (may change or remove the schedule).</summary>
    public bool CanManage { get; init; }

    /// <summary>True when the host announces the reboot capability (the <c>aetheus-reboot</c> grant).</summary>
    public bool AgentCanReboot { get; init; }

    /// <summary>O-36: true when the host announces the system-update capability (the <c>aetheus-system-update</c> grant,
    /// Linux only).</summary>
    public bool AgentCanUpdate { get; init; }

    /// <summary>O-36: what Aetheus last did about the system updates before a reboot; <see cref="SystemUpdateOutcome.None"/>
    /// when nothing was ever tried.</summary>
    public SystemUpdateOutcome UpdateOutcome { get; init; }

    /// <summary>When <see cref="UpdateOutcome"/> was recorded (UTC).</summary>
    public DateTime? UpdateAtUtc { get; init; }

    /// <summary>The packages the last update upgraded or newly installed, as apt counted them; null when unknown.</summary>
    public int? UpdatePackageCount { get; init; }

    /// <summary>The exit code of the last update, when the agent reported one.</summary>
    public int? UpdateExitCode { get; init; }

    /// <summary>For a wait or a skip: what kept the server busy or why; for a failure: the tail of the output.</summary>
    public string? UpdateDetail { get; init; }
}

/// <summary>O-36 (2026-12-13): the system updates a Linux agent applies a little before its server's scheduled reboot. The
/// order is a typed task (<see cref="OperationKind.SystemUpdateBeforeReboot"/>); these values ride in its environment and
/// bound every side.</summary>
public static class ServerSystemUpdateOrder
{
    /// <summary>The reboot occurrence the update prepares, ISO 8601 UTC.</summary>
    public const string OccurrenceEnvVar = "AETHEUS_SYSTEM_UPDATE_OCCURRENCE_UTC";

    /// <summary>The moment past which the agent refuses to start the update (the occurrence itself), ISO 8601 UTC.</summary>
    public const string NotAfterEnvVar = "AETHEUS_SYSTEM_UPDATE_NOT_AFTER_UTC";

    /// <summary>How long before the reboot the update is ordered, when the configuration says nothing.</summary>
    public const int DefaultLeadMinutes = 15;

    /// <summary>The bounds of a configured lead time.</summary>
    public const int MinLeadMinutes = 5;
    public const int MaxLeadMinutes = 120;

    /// <summary>The task timeout of an update order: how long the agent follows the update unit before it reports
    /// <see cref="SystemUpdateOutcome.TimedOut"/> and ends the task. It does not bound the update itself: the root-owned
    /// helper bounds only what leaves dpkg alone (index refresh 300 s, download 1200 s, each with 60 s of grace) and the
    /// dpkg steps' waits for the dpkg lock (600 s each), never dpkg itself; a unit still running past this limit goes on, bounded only by its own
    /// <c>TimeoutStartSec</c> (3 hours), and the reboot stays refused while it runs.</summary>
    public const int TimeoutSeconds = 3000;

    /// <summary>The longest output tail kept with a result.</summary>
    public const int OutputTailMaxLength = 2000;

    /// <summary>R15-8: set to <c>1</c> on an order a user gave from the server page (no reboot occurrence): the agent words
    /// its log for it, and the backend records its result in the audit log instead of the reboot schedule.</summary>
    public const string OnDemandEnvVar = "AETHEUS_SYSTEM_UPDATE_ON_DEMAND";

    /// <summary>R15-8: how long an order given from the server page may wait for the agent before the agent refuses it
    /// (its <see cref="NotAfterEnvVar"/>), so an order left queued while the agent was away never starts hours later.</summary>
    public const int OnDemandStartWindowMinutes = 15;
}

/// <summary>R15-8: why the backend refuses to order the system updates of a server from its page.</summary>
public static class ServerSystemUpdateErrorCodes
{
    /// <summary>400: a Windows server; nothing is updated there for now (decision of 2026-12-13).</summary>
    public const string WindowsServer = "SystemUpdateWindowsServer";

    /// <summary>400: the agent does not announce the <c>host.system-update</c> grant (installer option
    /// <c>--enable-host-system-update</c> not used).</summary>
    public const string NotGranted = "SystemUpdateNotGranted";

    /// <summary>409: a task is queued or runs on the server, or an unfinished pipeline run holds it.</summary>
    public const string ServerBusy = "SystemUpdateServerBusy";

    /// <summary>409: the agent's last reading says packages are being installed (apt, dpkg or the update unit).</summary>
    public const string PackagesBusy = "SystemUpdatePackagesBusy";
}

/// <summary>R15-8: the order given from the server page: the task the page follows.</summary>
public sealed record ServerSystemUpdateOrderedDto
{
    public int TaskId { get; init; }
}

/// <summary>O-36: what Aetheus last did about the system updates before a reboot. Stored: never reorder.</summary>
public enum SystemUpdateOutcome
{
    /// <summary>Never tried.</summary>
    None = 0,

    /// <summary>In the lead window, waiting for the server to be idle (<see cref="ServerRebootScheduleDto.UpdateDetail"/>
    /// names what runs or holds it).</summary>
    Waiting = 1,

    /// <summary>The order was handed to the agent; no result yet.</summary>
    Ordered = 2,

    /// <summary>The updates were applied (possibly none was available).</summary>
    Succeeded = 3,

    /// <summary>The helper failed; the exit code and the tail of the output are kept.</summary>
    Failed = 4,

    /// <summary>A step of the helper, or the agent's own limit, ran out of time.</summary>
    TimedOut = 5,

    /// <summary>Not applied for this reboot: the server stayed busy over the whole lead window, or the order arrived past
    /// its deadline.</summary>
    Skipped = 6,

    /// <summary>The order's task ended (failed, timed out, cancelled, agent restarted) without the agent reporting any
    /// result: whether the updates ran is unknown.</summary>
    NoReport = 7
}

/// <summary>O-36: the result of a system update, as the agent reports it.</summary>
public sealed record SystemUpdateResultDto
{
    /// <summary><see cref="SystemUpdateOutcome.Succeeded"/>, <see cref="SystemUpdateOutcome.Failed"/>,
    /// <see cref="SystemUpdateOutcome.TimedOut"/> or <see cref="SystemUpdateOutcome.Skipped"/>.</summary>
    public SystemUpdateOutcome Outcome { get; init; }

    /// <summary>Upgraded plus newly installed packages, from apt's summary line; null when apt printed none.</summary>
    [Range(0, 100_000)]
    public int? UpgradedPackages { get; init; }

    public int? ExitCode { get; init; }

    /// <summary>The last lines of the output (a failure), or why the update was not started.</summary>
    [StringLength(ServerSystemUpdateOrder.OutputTailMaxLength)]
    public string? Detail { get; init; }

    /// <summary>Whether <c>/var/run/reboot-required</c> exists once the update ended.</summary>
    public bool RebootRequired { get; init; }
}

/// <summary>Creates or changes a server's daily reboot schedule.</summary>
public sealed record SaveServerRebootScheduleRequest
{
    [Range(0, 23)]
    public int Hour { get; init; }

    [Range(0, 59)]
    public int Minute { get; init; }

    [Required]
    [StringLength(64, MinimumLength = 1)]
    public string TimeZoneId { get; init; } = ServerRebootOrder.UtcTimeZone;

    public bool Enabled { get; init; } = true;
}
