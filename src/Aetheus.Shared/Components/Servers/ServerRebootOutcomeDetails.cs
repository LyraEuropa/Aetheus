// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;

namespace Aetheus.Shared.Components.Servers;

/// <summary>The sentences the backend and the agent write in <see cref="ServerRebootScheduleDto.OutcomeDetail"/>, kept in
/// English in the database, the logs and the alerts. The front recognises them to say them in the user's language; whatever it does
/// not recognise is the name of a task, shown as it is.</summary>
public static class ServerRebootOutcomeDetails
{
    /// <summary>O-36: waits for a package check taken after failed updates, or after a refusal while packages were installed.</summary>
    public const string PackageCheck = "a package check taken after the system updates (they did not end cleanly)";

    /// <summary>O-36: the start of the detail while the agent cannot read the host's package state; its reason follows.</summary>
    public const string PackageStateUnknown = "a package state the agent can read; its last reading failed: ";

    /// <summary>The last order never reached the reboot command (no agent took it, or Aetheus could not confirm it to the agent):
    /// waits for a sign of the agent before giving it again.</summary>
    public const string OrderLost = "a sign of the agent: its last reboot order was lost";

    /// <summary>The start of the detail once the agent refused the last order without a word on its packages; the name of its
    /// <see cref="RebootOrderRefusal"/> follows.</summary>
    public const string OrderRefused = "another try: the agent refused its last reboot order, ";

    /// <summary>An agent took the order, and what it said since shows that its host did not reboot.</summary>
    public const string HostNotRebooted = "the agent took the order and its host did not reboot";

    /// <summary>O-36: the agent refused the reboot because dpkg was left half-done, and its reading does not say why.</summary>
    public const string RefusedInterrupted = "the agent refused the reboot: dpkg was left half-done";

    /// <summary>What the agent reads when its system update unit still runs.</summary>
    public const string UpdateUnitRunning = "aetheus-system-update.service is running";

    /// <summary>What the agent reads when anyone holds the dpkg lock.</summary>
    public const string DpkgLockHeld = "the dpkg lock is held (apt, dpkg or unattended-upgrades is installing packages)";

    /// <summary>What the agent reads when dpkg's journal is not empty.</summary>
    public const string DpkgInterrupted = "dpkg was interrupted: /var/lib/dpkg/updates is not empty (run 'dpkg --configure -a')";

    /// <summary>The start of what the agent reads when <c>dpkg --audit</c> reports packages; its first line follows.</summary>
    public const string DpkgAudit = "dpkg --audit reports packages left half-done: ";

    private const string CutStart = "Cut by the scheduled reboot of server '";

    /// <summary>Why the run of a step that ran at the hour of the reboot was cancelled.</summary>
    public static string Cut(string serverName) => CutStart + serverName + "'";

    /// <summary>The server a <see cref="Cut"/> reason names, also inside the reason a run got from the parent that was cut.</summary>
    public static bool TryReadCut(string? reason, out string serverName)
    {
        var at = reason?.IndexOf(CutStart, StringComparison.Ordinal) ?? -1;
        serverName = at < 0 ? string.Empty : reason![(at + CutStart.Length)..].TrimEnd('\'');
        return at >= 0;
    }

    private const string DeploymentStart = "production deployment ";
    private const string DeploymentRun = ", run ";

    /// <summary>A production deployment under way, named with its run.</summary>
    public static string ProductionDeployment(string pipeline, int runId) =>
        string.Create(CultureInfo.InvariantCulture, $"{DeploymentStart}{pipeline}{DeploymentRun}{runId}");

    /// <summary>The pipeline and the run a <see cref="ProductionDeployment"/> detail names.</summary>
    public static bool TryReadProductionDeployment(string detail, out string pipeline, out string run)
    {
        ArgumentNullException.ThrowIfNull(detail);
        var at = detail.LastIndexOf(DeploymentRun, StringComparison.Ordinal);
        var named = detail.StartsWith(DeploymentStart, StringComparison.Ordinal) && at > DeploymentStart.Length;
        pipeline = named ? detail[DeploymentStart.Length..at] : string.Empty;
        run = named ? detail[(at + DeploymentRun.Length)..] : string.Empty;
        return named;
    }
}
