// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using System.Runtime.InteropServices;

namespace Aetheus.Agent.Core.Operations;

/// <summary>
/// Recette R-8 (option B of 2026-11-07): executes a reboot order of Aetheus's reboot scheduler. The order is refused,
/// and the host left alone, when it carries no deadline, or when the backend does not confirm it: its deadline is past on
/// the backend's clock (the agent's is never compared with it), schedule removed, disabled or changed since the order was
/// emitted, another order, something else running on the server, or no answer at all. O-36: it is refused too while packages are
/// being installed on the host (the system update unit still running, or the dpkg lock held, see
/// <see cref="IHostPackageActivityProbe"/>): a reboot never cuts dpkg short; and while dpkg is left half-done (an
/// interrupted run, packages <c>dpkg --audit</c> reports): a reboot never follows a failed dpkg; and while that state
/// could not be read (<see cref="HostPackageState.Unreadable"/>): an unknown state is never taken for a clean one. It is
/// refused as well when this host already ran the reboot command for the same occurrence, as its own disk says
/// (<see cref="IRebootOccurrenceJournal"/>): a backend whose database was restored from an older copy orders it again. Only
/// then does it run <c>sudo -n /bin/systemctl reboot</c>, argv-exact against the <c>/etc/sudoers.d/aetheus-reboot</c>
/// drop-in.
/// </summary>
public sealed class ServerRebootOperationExecutor(
    IShellRunner shell, IRebootOrderConfirmer confirmer, IHostPackageActivityProbe packages, IRebootOccurrenceJournal journal,
    ILogger<ServerRebootOperationExecutor> logger)
    : EnvironmentOperationExecutor
{
    internal const string TaskIdEnvVar = "AETHEUS_TASK_ID";

    /// <summary>The argv given to <c>sudo</c>; it must match the <c>aetheus-reboot</c> drop-in one-to-one.</summary>
    internal static readonly IReadOnlyList<string> RebootArgv = ["-n", "/bin/systemctl", "reboot"];

    public override bool CanHandle(OperationKind kind) => kind == OperationKind.ServerReboot;

    public override async Task<ExecutorResult> ExecuteAsync(
        OperationKind kind, string target, IReadOnlyDictionary<string, string> envVars,
        int timeoutSeconds, Func<string, TaskLogLevel, Task> onOutput, CancellationToken cancellationToken)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            await onOutput("A scheduled reboot is only supported on Linux; the host was not rebooted.", TaskLogLevel.Error).ConfigureAwait(false);
            return new ExecutorResult(-1, false);
        }

        return await RebootAsync(envVars, onOutput, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The order past the platform check: confirmation, the host's record of its last planned reboot, package state,
    /// then the reboot command.</summary>
    internal async Task<ExecutorResult> RebootAsync(
        IReadOnlyDictionary<string, string> envVars, Func<string, TaskLogLevel, Task> onOutput, CancellationToken cancellationToken)
    {
        if (!envVars.TryGetValue(TaskIdEnvVar, out var taskText)
            || !int.TryParse(taskText, NumberStyles.None, CultureInfo.InvariantCulture, out var taskId))
        {
            return await RefuseAsync(RebootOrderRefusal.NotARebootOrder, "the order carries no task id", onOutput).ConfigureAwait(false);
        }

        if (!envVars.TryGetValue(ServerRebootOrder.NotAfterEnvVar, out var notAfterText)
            || !DateTime.TryParse(notAfterText, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out _))
        {
            return await RefuseAsync(RebootOrderRefusal.Expired, "the order carries no deadline", onOutput).ConfigureAwait(false);
        }

        if (!envVars.TryGetValue(ServerRebootOrder.OccurrenceEnvVar, out var occurrenceText)
            || !DateTime.TryParse(occurrenceText, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var occurrence))
        {
            return await RefuseAsync(RebootOrderRefusal.NotARebootOrder, "the order carries no occurrence", onOutput).ConfigureAwait(false);
        }

        var confirmation = await confirmer.ConfirmAsync(taskId, cancellationToken).ConfigureAwait(false);
        if (confirmation is null)
        {
            return await RefuseAsync(RebootOrderRefusal.NotTheCurrentOrder, "the backend could not confirm it", onOutput).ConfigureAwait(false);
        }

        if (!confirmation.Allowed)
        {
            return await RefuseAsync(confirmation.Refusal, "the backend refused it", onOutput).ConfigureAwait(false);
        }

        // The packages are read last, right before the reboot: the narrowest window for an installation to start in between.
        if ((AlreadyRun(occurrence) ?? OfPackages(await packages.ReadAsync(cancellationToken).ConfigureAwait(false))) is var (refusal, why))
        {
            return await RefuseAsync(refusal, why, onOutput).ConfigureAwait(false);
        }

        // Before the command, never after it: the host may go down at once.
        if (!journal.TryRecord(occurrence))
        {
            return await RefuseAsync(RebootOrderRefusal.RebootRecordUnavailable, "the reboot could not be recorded on the host", onOutput)
                .ConfigureAwait(false);
        }

        await onOutput("Reboot order confirmed by Aetheus; rebooting the host now.", TaskLogLevel.Info).ConfigureAwait(false);
        logger.LogWarning("Rebooting the host for the scheduled reboot order {TaskId}", taskId);
        var result = await shell.RunExecAsync("sudo", RebootArgv, cancellationToken).ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            await onOutput(
                string.Create(CultureInfo.InvariantCulture, $"systemctl reboot failed (exit {result.ExitCode}): {result.StdErr.Trim()}"),
                TaskLogLevel.Error).ConfigureAwait(false);
            return new ExecutorResult(result.ExitCode, false);
        }

        return new ExecutorResult(0, false);
    }

    /// <summary>Never two reboots for one occurrence, whatever the backend remembers.</summary>
    private (RebootOrderRefusal Refusal, string Why)? AlreadyRun(DateTime occurrence) => journal.Read(occurrence) switch
    {
        RebootOccurrenceState.Rebooted => (RebootOrderRefusal.AlreadyRebooted, "this host already rebooted for this occurrence"),
        RebootOccurrenceState.CommandRun => (RebootOrderRefusal.RebootAlreadyRun, "the reboot command was already run for this occurrence"),
        RebootOccurrenceState.Unreadable => (RebootOrderRefusal.RebootRecordUnavailable, "the record of the last planned reboot could not be read"),
        _ => null
    };

    private static (RebootOrderRefusal Refusal, string Why)? OfPackages(HostPackageState state) => state switch
    {
        { Installing: { Length: > 0 } installing } => (RebootOrderRefusal.PackagesInstalling, installing),
        // A reading that failed tells nothing: dpkg may be installing or half-done, so no reboot on an unknown state.
        { Unreadable: { Length: > 0 } unreadable } =>
            (RebootOrderRefusal.PackageStateUnknown, $"the package state could not be read ({unreadable})"),
        // A reboot never follows an interrupted or failed dpkg: the host could come back with half-configured packages.
        { Interrupted: { Length: > 0 } interrupted } => (RebootOrderRefusal.PackagesInterrupted, interrupted),
        _ => null
    };

    private async Task<ExecutorResult> RefuseAsync(
        RebootOrderRefusal refusal, string why, Func<string, TaskLogLevel, Task> onOutput)
    {
        await onOutput($"Reboot order refused ({refusal}): {why}. The host was not rebooted.", TaskLogLevel.Error).ConfigureAwait(false);
        logger.LogWarning("Reboot order refused: {Refusal}, {Why}", refusal, why);
        return new ExecutorResult(1, false, TaskFailureCodes.RebootRefused, refusal.ToString());
    }
}
