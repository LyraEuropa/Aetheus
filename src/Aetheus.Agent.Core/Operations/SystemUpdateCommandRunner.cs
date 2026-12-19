// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using Aetheus.Agent.Core.Services;

namespace Aetheus.Agent.Core.Operations;

/// <summary>O-36: runs the system updates and streams their output. A seam so the executor's decisions are tested against a
/// recorded runner, never against the real apt of the machine running the tests.</summary>
public interface ISystemUpdateCommandRunner
{
    /// <summary>Runs the updates within <paramref name="timeoutSeconds"/>; every output line goes to
    /// <paramref name="onOutput"/>.</summary>
    Task<ExecutorResult> RunAsync(
        int timeoutSeconds, Func<string, TaskLogLevel, Task> onOutput, ILogger logger, CancellationToken cancellationToken);
}

/// <summary>
/// The production runner. The updates run in the root oneshot unit <c>aetheus-system-update.service</c>, outside the
/// agent's sandbox (whose read-only system and kernel-module protection would break dpkg) and outside its cgroup (an agent
/// restart neither kills them nor leaves them orphaned: systemd owns the run). The agent only starts the unit
/// (<see cref="StartArgv"/>, the one command of the exact <c>aetheus-system-update</c> sudoers grant), then follows it
/// without privilege: <c>systemctl show</c> for its state, and the log the helper writes (<see cref="AgentHelperPaths.SystemUpdateLog"/>,
/// first line <c>aetheus-system-update: started &lt;epoch&gt;</c>, last line <c>aetheus-system-update: exit &lt;code&gt;</c>).
/// A unit already running (started before an agent restart) is followed, never started twice. When <c>systemctl show</c>
/// cannot answer (no D-Bus), a fresh exit line in the log (a run begun after this order) ends the wait. When the task's
/// limit comes first, the result is a timeout and the unit goes on, bounded by its own <c>TimeoutStartSec</c>; the reboot
/// waits for it (agent guard and heartbeat reading, <see cref="HostPackageActivityProbe"/>).
/// </summary>
internal sealed class SystemUpdateUnitRunner(
    IShellRunner shell, TimeProvider clock, Func<string, string?>? readText = null, TimeSpan? pollInterval = null)
    : ISystemUpdateCommandRunner
{
    /// <summary>The argv given to <c>sudo</c>; it must match the <c>aetheus-system-update</c> drop-in one-to-one.</summary>
    internal static readonly IReadOnlyList<string> StartArgv =
        ["-n", "/bin/systemctl", "--no-block", "start", AgentHelperPaths.SystemUpdateUnit];

    internal static readonly IReadOnlyList<string> ShowArgv =
        ["show", "--property=ActiveState", "--property=Result", "--property=ExecMainStatus", "--", AgentHelperPaths.SystemUpdateUnit];

    internal const string StartedMarker = "aetheus-system-update: started ";
    internal const string ExitMarker = "aetheus-system-update: exit ";

    /// <summary>How long a started unit may take to write a fresh log before the start counts as failed.</summary>
    internal static readonly TimeSpan StartWait = TimeSpan.FromSeconds(90);

    // The helper's start time is written in whole seconds by date(1): a run started in the same second counts as fresh.
    private static readonly TimeSpan Slack = TimeSpan.FromSeconds(2);

    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(30);

    private const int LimitMarginSeconds = 30;

    private readonly Func<string, string?> _readText = readText ?? ReadFile;
    private readonly TimeSpan _poll = pollInterval ?? TimeSpan.FromSeconds(5);

    public async Task<ExecutorResult> RunAsync(
        int timeoutSeconds, Func<string, TaskLogLevel, Task> onOutput, ILogger logger, CancellationToken cancellationToken)
    {
        var startedAt = clock.GetUtcNow();
        // A little before the task's own limit, so the result is this runner's timeout, not a cancellation.
        var deadline = startedAt + TimeSpan.FromSeconds(Math.Max(1, timeoutSeconds - LimitMarginSeconds));
        var (following, startFailed) = await StartOrFollowAsync(onOutput, cancellationToken).ConfigureAwait(false);
        if (startFailed is not null)
            return startFailed;

        while (true)
        {
            await Task.Delay(_poll, clock, cancellationToken).ConfigureAwait(false);
            var state = await ShowAsync(cancellationToken).ConfigureAwait(false);
            var log = ParseLog(_readText(AgentHelperPaths.SystemUpdateLog));
            var startedAfterOrder = log.StartedAt is { } at && at >= startedAt - Slack;
            var fresh = following || startedAfterOrder;
            // Without systemd's answer (no D-Bus for systemctl show), the helper's own exit line in a log it began after
            // this order is the end of the run: it writes that line last, on its way out.
            if (state is null && startedAfterOrder && log.ExitCode is not null)
            {
                await ReplayAsync(log, onOutput).ConfigureAwait(false);
                return Ended(null, log, logger);
            }

            var now = clock.GetUtcNow();
            if (state is null || state.Running || (!fresh && now - startedAt < StartWait))
            {
                if (now < deadline) continue;
                await onOutput(string.Create(CultureInfo.InvariantCulture,
                        $"The task's limit ({timeoutSeconds} s) was reached; {AgentHelperPaths.SystemUpdateUnit} goes on, bounded by its own time limit."),
                    TaskLogLevel.Error).ConfigureAwait(false);
                return new ExecutorResult(-1, true);
            }

            if (!fresh)
            {
                await onOutput($"{AgentHelperPaths.SystemUpdateUnit} did not run: its log was not rewritten.", TaskLogLevel.Error)
                    .ConfigureAwait(false);
                return new ExecutorResult(1, false);
            }

            await ReplayAsync(log, onOutput).ConfigureAwait(false);
            return Ended(state, log, logger);
        }
    }

    /// <summary>Follows a unit already running (an agent restarted during a run), else starts it. A failed start is
    /// the order's result.</summary>
    private async Task<(bool Following, ExecutorResult? Failed)> StartOrFollowAsync(
        Func<string, TaskLogLevel, Task> onOutput, CancellationToken cancellationToken)
    {
        var before = await ShowAsync(cancellationToken).ConfigureAwait(false);
        if (before?.Running == true)
        {
            await onOutput($"{AgentHelperPaths.SystemUpdateUnit} is already running (started before this order): following it.",
                TaskLogLevel.Info).ConfigureAwait(false);
            return (true, null);
        }

        var start = await shell.RunExecAsync("sudo", StartArgv, cancellationToken, CallTimeout).ConfigureAwait(false);
        if (start.ExitCode == 0)
            return (false, null);
        await onOutput(string.Create(CultureInfo.InvariantCulture,
                $"Could not start {AgentHelperPaths.SystemUpdateUnit} (exit {start.ExitCode}): {start.StdErr.Trim()}"),
            TaskLogLevel.Error).ConfigureAwait(false);
        return (false, new ExecutorResult(start.ExitCode, false));
    }

    private static async Task ReplayAsync(UpdateLog log, Func<string, TaskLogLevel, Task> onOutput)
    {
        foreach (var line in log.Lines)
            await onOutput(line, TaskLogLevel.Info).ConfigureAwait(false);
    }

    /// <summary>The run's result: the helper's own exit line, else the unit's result (killed at its time limit, or by a
    /// signal, before the helper could write it).</summary>
    private static ExecutorResult Ended(UnitState? state, UpdateLog log, ILogger logger)
    {
        if (log.ExitCode is { } exit)
            return new ExecutorResult(exit, false);
        if (state is null)
            return new ExecutorResult(1, false);
        logger.LogWarning("System update unit ended without an exit line: result {Result}, status {Status}", state.Result, state.ExecMainStatus);
        return string.Equals(state.Result, "timeout", StringComparison.Ordinal)
            ? new ExecutorResult(124, true)
            : new ExecutorResult(state.ExecMainStatus is 0 ? 1 : state.ExecMainStatus, false);
    }

    private async Task<UnitState?> ShowAsync(CancellationToken cancellationToken)
    {
        var show = await shell.RunExecAsync("systemctl", ShowArgv, cancellationToken, CallTimeout).ConfigureAwait(false);
        return show.ExitCode == 0 ? UnitState.Parse(show.StdOut) : null;
    }

    internal static UpdateLog ParseLog(string? text)
    {
        if (string.IsNullOrEmpty(text)) return new UpdateLog(null, null, []);
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n').Split('\n');
        DateTimeOffset? started = lines[0].StartsWith(StartedMarker, StringComparison.Ordinal)
            && long.TryParse(lines[0].AsSpan(StartedMarker.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var epoch)
                ? DateTimeOffset.FromUnixTimeSeconds(epoch)
                : null;
        int? exit = lines[^1].StartsWith(ExitMarker, StringComparison.Ordinal)
            && int.TryParse(lines[^1].AsSpan(ExitMarker.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var code)
                ? code
                : null;
        return new UpdateLog(started, exit, lines);
    }

    private static string? ReadFile(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal sealed record UpdateLog(DateTimeOffset? StartedAt, int? ExitCode, IReadOnlyList<string> Lines);
}

/// <summary>O-36: what <c>systemctl show</c> says of the update unit.</summary>
internal sealed record UnitState(string ActiveState, string Result, int ExecMainStatus)
{
    /// <summary>States in which the unit's process may still be running or about to.</summary>
    public bool Running => ActiveState is "active" or "activating" or "deactivating" or "reloading" or "refreshing";

    public static UnitState Parse(string output)
    {
        var values = output.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n')
            .Select(line => line.Split('=', 2))
            .Where(pair => pair.Length == 2)
            .GroupBy(pair => pair[0], StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Last()[1].Trim(), StringComparer.Ordinal);
        return new UnitState(
            values.GetValueOrDefault("ActiveState", string.Empty),
            values.GetValueOrDefault("Result", string.Empty),
            int.TryParse(values.GetValueOrDefault("ExecMainStatus"), NumberStyles.None, CultureInfo.InvariantCulture, out var status)
                ? status
                : 0);
    }
}
