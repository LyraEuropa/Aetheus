// SPDX-License-Identifier: EUPL-1.2
using System.ComponentModel.DataAnnotations;

namespace Aetheus.Shared.Components.Servers;

/// <summary>Where a reboot the machine decides by itself comes from (recette R-11, option A of 2026-11-09). The value is
/// stored in the server's last report: never reorder.</summary>
public enum MachineRebootSource
{
    /// <summary><c>Unattended-Upgrade::Automatic-Reboot</c> of the unattended-upgrades package (apt configuration).</summary>
    UnattendedUpgrades = 0,

    /// <summary>A cron entry whose command reboots the host (<c>reboot</c>, <c>shutdown -r</c>, <c>systemctl reboot</c>).</summary>
    Cron = 1,

    /// <summary>An enabled systemd timer whose service reboots the host.</summary>
    SystemdTimer = 2,

    /// <summary>A reboot already scheduled on the running system (<c>shutdown -r</c>, systemd's <c>scheduled</c> file).</summary>
    ScheduledShutdown = 3
}

public static class MachineRebootLimits
{
    /// <summary>Entries one report may carry; also the multiplier that keeps the planner row id of an entry unique.</summary>
    public const int MaxEntries = 32;
}

/// <summary>One reboot the machine decides by itself, as its agent read it. A time the agent could not establish is absent,
/// never guessed: an entry with neither <see cref="CronExpression"/> nor <see cref="AtUtc"/> (unattended-upgrades set to
/// reboot "now", right after an upgrade) has no time of day and is never drawn.</summary>
public sealed record MachineRebootEntryDto
{
    public MachineRebootSource Source { get; init; }

    /// <summary>Five fields (minutes first) read in <see cref="TimeZoneId"/>; null for a single instant or an entry with no time.</summary>
    [StringLength(200)]
    public string? CronExpression { get; init; }

    /// <summary>The IANA zone <see cref="CronExpression"/> is read in: the machine's own, or the one the entry names.</summary>
    [StringLength(64)]
    public string? TimeZoneId { get; init; }

    /// <summary>The instant of a reboot already scheduled on the running system.</summary>
    public DateTime? AtUtc { get; init; }

    /// <summary>True when the reboot only happens if something else holds (unattended-upgrades reboots only after an upgrade
    /// that needs it; a cron command guarded by a test): the time is the earliest one, not a certain one.</summary>
    public bool Conditional { get; init; }

    /// <summary>The file or unit the entry was read from.</summary>
    [StringLength(300)]
    public string Detail { get; init; } = string.Empty;
}

/// <summary>What the agent read of the reboots the host schedules itself. Null in a heartbeat means "not collected yet" (an
/// older agent, or the first beat after a start): the stored reading is then left alone.</summary>
public sealed record MachineRebootDataDto
{
    /// <summary>True when the agent read the host (Linux): an empty <see cref="Entries"/> then means nothing is scheduled.
    /// False on a host with nothing to read (Windows).</summary>
    public bool Collected { get; init; }

    [MaxLength(MachineRebootLimits.MaxEntries)]
    public List<MachineRebootEntryDto> Entries { get; init; } = [];

    /// <summary>O-31 (option A of 2026-12-13): whether the host asks for a reboot right now (Linux only:
    /// <c>/var/run/reboot-required</c> exists). Null when the agent did not read it: an older agent, or a Windows agent
    /// (Aetheus does not reboot Windows hosts, user decision 2026-12-13). Shown, never a condition: the scheduled reboot
    /// happens at every occurrence (user decision of 2026-12-21).</summary>
    public bool? RebootRequired { get; init; }

    /// <summary>O-36: what installs packages on the host right now (the <c>aetheus-system-update.service</c> unit still
    /// running, or the dpkg lock held by apt, dpkg or unattended-upgrades), or null when nothing does or the agent did not
    /// read it (an older agent, a Windows agent). The reboot scheduler postpones a reboot while it is set.</summary>
    [StringLength(200)]
    public string? PackageActivity { get; init; }

    /// <summary>O-36: the <c>aetheus-system-update.service</c> unit is still running (part of <see cref="PackageActivity"/>).
    /// The backend keeps it on the server, so no pipeline stage is sent there while apt runs, even after the update order
    /// itself closed (an agent restart).</summary>
    public bool SystemUpdateRunning { get; init; }

    /// <summary>O-36: why dpkg is left half-done (an interrupted run, packages <c>dpkg --audit</c> reports), read only when
    /// nothing installs; null when it is clean or the agent did not read it. No reboot follows while it is set: the reboot
    /// scheduler skips the night and raises a server alert, and the agent refuses a reboot order.</summary>
    [StringLength(200)]
    public string? PackagesInterrupted { get; init; }

    /// <summary>O-36: why the agent could not read the package state (<c>systemctl show</c> failed, the kernel's lock table
    /// or the dpkg lock files could not be read, dpkg's journal could not be listed, <c>dpkg --audit</c> failed without
    /// saying anything), or null when it read it or did not try (an older agent, a Windows agent). An unknown state is
    /// never a clean one: while it is set, <see cref="PackageActivity"/> and <see cref="PackagesInterrupted"/> say nothing,
    /// the reboot scheduler postpones as for <see cref="PackageActivity"/> and, when the postponement runs out, skips the
    /// night with a server alert; the agent refuses a reboot order too.</summary>
    [StringLength(200)]
    public string? PackageStateUnknown { get; init; }

    /// <summary>O-36: when the agent read the package state (its own clock), null when it did not (an older agent, which
    /// does not check dpkg before rebooting either). The reboot scheduler never orders a reboot on a reading without it
    /// (<see cref="RebootSkipReason.PackageCheckMissing"/>). Never compared with a time of the backend, whose clock is another
    /// one: it only tells a new reading from the one already stored.</summary>
    public DateTime? CollectedAtUtc { get; init; }

    /// <summary>When the backend first received this reading, on its own clock; set by the backend as it stores it, whatever an
    /// agent sends here. A reboot after failed or unconfirmed system updates, or after an order the agent refused or never
    /// took, waits for a reading received after them.</summary>
    public DateTime? ReceivedAtUtc { get; init; }
}
