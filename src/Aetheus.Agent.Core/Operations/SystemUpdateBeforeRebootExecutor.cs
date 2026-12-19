// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;

namespace Aetheus.Agent.Core.Operations;

/// <summary>
/// O-36 (user decision 2026-12-13): applies the available system updates a little before the server's scheduled reboot,
/// for an order of Aetheus's update scheduler. Linux only: on Windows the order is an explicit no-op (nothing is run, the
/// log says so), and a Windows agent never announces the grant, so the backend never sends one. On Linux the order is
/// refused, and nothing run, when it carries no task id or its deadline (the reboot occurrence) is past, and when another
/// apt operation of this agent still holds the apt lock after <see cref="LockWait"/> (two updates never overlap; systemd
/// also runs the update unit once at a time). Otherwise the root oneshot unit <c>aetheus-system-update.service</c> runs
/// through <see cref="ISystemUpdateCommandRunner"/> and is followed within the task's time limit; its outcome
/// (packages upgraded from apt's summary line, or the exit code and the tail of the output, or the timeout) and whether
/// <c>/var/run/reboot-required</c> now exists are reported to the backend. A failed report or a failed update ends the task
/// with its real status and never throws into the agent loop.
/// </summary>
public sealed class SystemUpdateBeforeRebootExecutor(
    ISystemUpdateCommandRunner runner,
    ISystemUpdateResultReporter reporter,
    TimeProvider clock,
    ILogger<SystemUpdateBeforeRebootExecutor> logger,
    Func<string, bool>? fileExists = null,
    bool? isLinux = null,
    SemaphoreSlim? aptGate = null,
    TimeSpan? lockWait = null) : EnvironmentOperationExecutor
{
    internal const string TaskIdEnvVar = "AETHEUS_TASK_ID";

    /// <summary>Where Debian and Ubuntu record that an installed package needs a restart.</summary>
    internal const string RebootRequiredPath = "/var/run/reboot-required";

    /// <summary>How long the update waits for another apt operation of this agent before giving up.</summary>
    internal static readonly TimeSpan LockWait = TimeSpan.FromMinutes(2);

    /// <summary>Exit codes of coreutils <c>timeout</c>, which the helper puts only around its two network-bound steps
    /// (<c>apt-get update</c> and the download): 124 when one of them ran out of time, 137 when it had to be killed after
    /// the grace period. The dpkg steps (<c>dpkg --configure -a</c>, the install) are never bounded nor killed by the
    /// helper: only their wait for the dpkg lock is limited, and the unit's own <c>TimeoutStartSec</c> is the outer net.
    /// The task's limit coming first is the runner's own timeout (<see cref="ExecutorResult.TimedOut"/>), not one of these
    /// codes.</summary>
    private static readonly int[] TimeoutExitCodes = [124, 137];

    private const int TailLines = 40;

    private readonly Func<string, bool> _fileExists = fileExists ?? File.Exists;
    private readonly bool _isLinux = isLinux ?? OperatingSystem.IsLinux();
    private readonly SemaphoreSlim _aptGate = aptGate ?? AptLock.Gate;
    private readonly TimeSpan _lockWait = lockWait ?? LockWait;

    public override bool CanHandle(OperationKind kind) => kind == OperationKind.SystemUpdateBeforeReboot;

    public override async Task<ExecutorResult> ExecuteAsync(
        OperationKind kind, string target, IReadOnlyDictionary<string, string> envVars,
        int timeoutSeconds, Func<string, TaskLogLevel, Task> onOutput, CancellationToken cancellationToken)
    {
        if (!_isLinux)
        {
            // User decision 2026-12-13: nothing is applied on a Windows agent for now.
            await onOutput("System updates before a reboot are not applied on this operating system (Linux agents only); nothing was run.",
                TaskLogLevel.Info).ConfigureAwait(false);
            return new ExecutorResult(0, false);
        }

        if (!envVars.TryGetValue(TaskIdEnvVar, out var taskText)
            || !int.TryParse(taskText, NumberStyles.None, CultureInfo.InvariantCulture, out var taskId))
        {
            await onOutput("System update order refused: it carries no task id. Nothing was run.", TaskLogLevel.Error).ConfigureAwait(false);
            return new ExecutorResult(1, false);
        }

        if (!envVars.TryGetValue(ServerSystemUpdateOrder.NotAfterEnvVar, out var notAfterText)
            || !DateTime.TryParse(notAfterText, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var notAfter)
            || clock.GetUtcNow().UtcDateTime > notAfter)
        {
            return await NotStartedAsync(taskId, "the order is past its deadline (the reboot time) or carries none", onOutput, cancellationToken)
                .ConfigureAwait(false);
        }

        if (!await _aptGate.WaitAsync(_lockWait, cancellationToken).ConfigureAwait(false))
        {
            return await NotStartedAsync(taskId, "another apt operation of this agent is still running", onOutput, cancellationToken)
                .ConfigureAwait(false);
        }

        try
        {
            var onDemand = envVars.TryGetValue(ServerSystemUpdateOrder.OnDemandEnvVar, out var flag) && flag == "1";
            return await RunAsync(taskId, onDemand, timeoutSeconds, onOutput, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _aptGate.Release();
        }
    }

    private async Task<ExecutorResult> RunAsync(
        int taskId, bool onDemand, int timeoutSeconds, Func<string, TaskLogLevel, Task> onOutput, CancellationToken cancellationToken)
    {
        // R15-8: an order given from the server page prepares no reboot; this agent never reboots after it.
        await onOutput(onDemand
            ? "Applying the system updates requested from the server page (no reboot is ordered by this task)."
            : "Applying the system updates before the scheduled reboot.", TaskLogLevel.Info).ConfigureAwait(false);
        var tail = new Queue<string>(TailLines);
        int? upgraded = null;
        var result = await runner.RunAsync(timeoutSeconds, async (line, level) =>
        {
            if (tail.Count == TailLines) tail.Dequeue();
            tail.Enqueue(line);
            if (AptUpgradeSummary.Count(line) is { } count) upgraded = count;
            await onOutput(line, level).ConfigureAwait(false);
        }, logger, cancellationToken).ConfigureAwait(false);

        var outcome = result.TimedOut || TimeoutExitCodes.Contains(result.ExitCode)
            ? SystemUpdateOutcome.TimedOut
            : result.ExitCode == 0 ? SystemUpdateOutcome.Succeeded : SystemUpdateOutcome.Failed;
        var rebootRequired = _fileExists(RebootRequiredPath);
        var summary = outcome switch
        {
            SystemUpdateOutcome.Succeeded => string.Create(CultureInfo.InvariantCulture,
                $"System updates applied: {upgraded?.ToString(CultureInfo.InvariantCulture) ?? "an unknown number of"} package(s) upgraded or installed."),
            SystemUpdateOutcome.TimedOut => "System updates stopped: the time limit was reached.",
            _ => string.Create(CultureInfo.InvariantCulture, $"System updates failed (exit {result.ExitCode}).")
        };
        await onOutput(summary, outcome == SystemUpdateOutcome.Succeeded ? TaskLogLevel.Info : TaskLogLevel.Error).ConfigureAwait(false);
        if (rebootRequired)
            await onOutput($"The host now asks for a reboot ({RebootRequiredPath} exists).", TaskLogLevel.Info).ConfigureAwait(false);

        await reporter.ReportAsync(taskId, new SystemUpdateResultDto
        {
            Outcome = outcome,
            UpgradedPackages = outcome == SystemUpdateOutcome.Succeeded ? upgraded : null,
            ExitCode = result.ExitCode,
            Detail = outcome == SystemUpdateOutcome.Succeeded ? null : Tail(tail),
            RebootRequired = rebootRequired
        }, cancellationToken).ConfigureAwait(false);
        return result;
    }

    private async Task<ExecutorResult> NotStartedAsync(
        int taskId, string why, Func<string, TaskLogLevel, Task> onOutput, CancellationToken cancellationToken)
    {
        await onOutput($"System updates not started: {why}.", TaskLogLevel.Error).ConfigureAwait(false);
        logger.LogWarning("System update order {TaskId} not started: {Why}", taskId, why);
        await reporter.ReportAsync(taskId, new SystemUpdateResultDto
        {
            Outcome = SystemUpdateOutcome.Skipped,
            Detail = why,
            RebootRequired = _fileExists(RebootRequiredPath)
        }, cancellationToken).ConfigureAwait(false);
        return new ExecutorResult(1, false);
    }

    private static string Tail(IEnumerable<string> lines)
    {
        var text = string.Join('\n', lines);
        return text.Length <= ServerSystemUpdateOrder.OutputTailMaxLength
            ? text
            : text[^ServerSystemUpdateOrder.OutputTailMaxLength..];
    }
}
