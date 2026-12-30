// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics;
using System.Globalization;

namespace Aetheus.Agent.Core.Executors;

/// <summary>Out-of-memory kill counts at one instant: the agent cgroup's own (<c>memory.events</c>) and the
/// host's (<c>/proc/vmstat</c>), each null when unreadable.</summary>
public sealed record OomKillCounters(long? Cgroup, long? Host)
{
    public static OomKillCounters None { get; } = new(null, null);
}

public abstract class ShellExecutorBase(
    ICommandValidator commandValidator,
    IOptions<AetheusAgentOptions> options,
    ExecutorProcessRunner processRunner,
    ILogger logger) : IExecutor
{
    protected AetheusAgentOptions Options { get; } = options.Value;
    protected ILogger Logger { get; } = logger;

    public virtual ExecutorType Type => ExecutorType.Shell;

    public async Task<ExecutorResult> ExecuteAsync(
        string command,
        Dictionary<string, string> environmentVariables,
        int timeoutSeconds,
        Func<string, TaskLogLevel, Task> onOutput,
        CancellationToken cancellationToken)
    {
        var rejection = await ValidateAsync(command, environmentVariables, onOutput).ConfigureAwait(false);
        if (rejection is not null)
            return rejection;
        if (UnavailableReason() is { } unavailable)
        {
            await onOutput(unavailable, TaskLogLevel.Error).ConfigureAwait(false);
            return new ExecutorResult(-1, false, TaskFailureCodes.InfrastructureMismatch, unavailable);
        }

        timeoutSeconds = Math.Clamp(timeoutSeconds, Options.MinTimeoutSeconds, Options.MaxTimeoutSeconds);
        var startInfo = BuildProcessStartInfo(command);
        try
        {
            DotnetToolOutput.UseEnglishUtf8(startInfo);
            ConfigureEnvironment(startInfo, Options, environmentVariables);
            LogExecution(timeoutSeconds);

            var oomKillsBefore = ReadOomKillCounters();
            var result = await processRunner.RunAsync(
                startInfo, timeoutSeconds, onOutput, cancellationToken).ConfigureAwait(false);
            return await DescribeKillAsync(result, oomKillsBefore, ReadOomKillCounters(), onOutput).ConfigureAwait(false);
        }
        finally
        {
            ReleaseProcessResources(startInfo);
        }
    }

    /// <summary>Why this executor cannot run a step on this host (its shell is missing), or null when it can. Checked
    /// after the command validation and before anything is started: the step fails with the reason, never runs under
    /// another shell.</summary>
    protected virtual string? UnavailableReason() => null;

    /// <summary>Releases what <see cref="BuildProcessStartInfo"/> created for one step (a script file), once the
    /// process has ended, whatever its outcome.</summary>
    protected virtual void ReleaseProcessResources(ProcessStartInfo startInfo)
    {
    }

    /// <summary>The out-of-memory kill counters read before and after the step (Linux: the agent cgroup's
    /// <c>memory.events</c> and the host's /proc/vmstat); none where the platform has them.</summary>
    protected virtual OomKillCounters ReadOomKillCounters() => OomKillCounters.None;

    /// <summary>Exit code of a shell process ended by SIGKILL (128 + 9).</summary>
    internal const int SigKillExitCode = 137;

    /// <summary>
    /// Incident of 2026-11-27: a step whose processes the out-of-memory killer ends fails as a memory failure, in
    /// the step log and as the failure reason, instead of a bare exit code. The usual victim is a child (csc,
    /// an MSBuild node) and the step itself then exits 1, so when the agent cgroup's own <c>oom_kill</c> count rose
    /// while the step ran, any non-zero exit is an out-of-memory failure. Without the cgroup count, the host-wide
    /// count of /proc/vmstat, which also counts kills of unrelated processes, is only trusted for a step that was
    /// itself killed (exit 137). Without either the result is left as it is.
    /// </summary>
    internal static async Task<ExecutorResult> DescribeKillAsync(
        ExecutorResult result, OomKillCounters before, OomKillCounters after, Func<string, TaskLogLevel, Task> onOutput)
    {
        // A result that already says why it failed (the liveness watchdog ended the tree) keeps its own reason.
        if (result.TimedOut || result.ExitCode == 0 || result.FailureCode is not null || result.FailureReason is not null)
            return result;

        if (before.Cgroup is { } cgroupBefore && after.Cgroup is { } cgroupAfter)
        {
            if (cgroupAfter > cgroupBefore)
                return await OutOfMemoryAsync(
                    result,
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"The out-of-memory killer ended {cgroupAfter - cgroupBefore} process(es) of the agent's cgroup while the step ran (exit {result.ExitCode}): the agent's memory limit (MemoryMax of aetheus-agent.service) was reached."),
                    onOutput).ConfigureAwait(false);
            if (result.ExitCode == SigKillExitCode)
                await onOutput(
                    "The step was killed by SIGKILL (exit 137); the agent's cgroup recorded no out-of-memory kill while it ran.",
                    TaskLogLevel.Error).ConfigureAwait(false);
            return result;
        }

        if (result.ExitCode != SigKillExitCode || before.Host is not { } hostBefore || after.Host is not { } hostAfter)
            return result;
        if (hostAfter > hostBefore)
            return await OutOfMemoryAsync(
                result,
                "The step was killed by the kernel's out-of-memory killer (SIGKILL, exit 137): its memory limit "
                + "(MemoryMax of aetheus-agent.service, or of its own scope under aetheus-tasks.slice) or the host's "
                + "memory was exhausted while it ran.",
                onOutput).ConfigureAwait(false);

        await onOutput(
            "The step was killed by SIGKILL (exit 137); the kernel recorded no out-of-memory kill while it ran.",
            TaskLogLevel.Error).ConfigureAwait(false);
        return result;
    }

    private static async Task<ExecutorResult> OutOfMemoryAsync(
        ExecutorResult result, string reason, Func<string, TaskLogLevel, Task> onOutput)
    {
        await onOutput(reason, TaskLogLevel.Error).ConfigureAwait(false);
        return result with { FailureCode = TaskFailureCodes.OutOfMemory, FailureReason = reason };
    }

    protected abstract ProcessStartInfo BuildProcessStartInfo(string command);

    protected abstract void LogExecution(int timeoutSeconds);

    private async Task<ExecutorResult?> ValidateAsync(
        string command,
        Dictionary<string, string> environmentVariables,
        Func<string, TaskLogLevel, Task> onOutput)
    {
        if (!commandValidator.IsAllowed(command))
        {
            var reason = commandValidator.GetRejectionReason(command) ?? "Unknown";
            // AC-3: the reason quotes the refused segment, and the command already carries its resolved secrets
            // (PipelineSecretPlaceholder): the agent log names no command text, the task log (masked by the
            // control plane) keeps the full reason.
            Logger.LogWarning("Command blocked by validator; the reason is in the task log");
            await onOutput($"Command blocked by security policy - {reason}", TaskLogLevel.Error)
                .ConfigureAwait(false);
            return new ExecutorResult(-1, false);
        }

        var dangerousNames = commandValidator.GetDangerousEnvironmentVariableNames(environmentVariables);
        if (dangerousNames.Count == 0)
            return null;

        var names = string.Join(", ", dangerousNames);
        Logger.LogWarning("Dangerous environment variables detected: {Names}", names);
        await onOutput(
            $"Blocked dangerous environment variable(s): {names}. Rename application settings to a scoped name such as DEPLOY_ENV.",
            TaskLogLevel.Error).ConfigureAwait(false);
        return new ExecutorResult(-1, false);
    }

    internal static void ConfigureEnvironment(
        ProcessStartInfo startInfo,
        AetheusAgentOptions options,
        IReadOnlyDictionary<string, string> environmentVariables)
    {
        if (!string.IsNullOrWhiteSpace(options.WorkDirectory) && Directory.Exists(options.WorkDirectory))
            startInfo.WorkingDirectory = options.WorkDirectory;

        foreach (var (key, value) in environmentVariables)
            startInfo.Environment[key] = value;
    }
}
