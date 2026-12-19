// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;

namespace Aetheus.Agent.Core.Services;

internal sealed class AgentLivenessWatchdogService(
    AgentRuntimeHealth health,
    AgentState agentState,
    IEnrollmentService enrollment,
    IAgentProcessRestarter processRestarter,
    TimeProvider timeProvider,
    IOptions<AetheusAgentOptions> options,
    ILogger<AgentLivenessWatchdogService> logger) : BackgroundService
{
    private readonly TimeSpan _heartbeatStallThreshold = TimeSpan.FromSeconds(Math.Max(
        90,
        (options.Value.HeartbeatIntervalSeconds * 2)
        + options.Value.HeartbeatCollectionTimeoutSeconds
        + 15));
    private readonly TimeSpan _pollingStallThreshold = TimeSpan.FromSeconds(Math.Max(
        90,
        (options.Value.PollingIntervalSeconds * 3) + 30));
    private readonly TimeSpan _taskTreeAbortThreshold = TimeSpan.FromSeconds(Math.Max(
        AgentRuntimeDefaults.StalledTaskTreeAbortAfter.TotalSeconds,
        Math.Max(
            (options.Value.HeartbeatIntervalSeconds * 2) + options.Value.HeartbeatCollectionTimeoutSeconds + 15,
            (options.Value.PollingIntervalSeconds * 3) + 30)));
    private readonly TimeSpan _restartJitter = TimeSpan.FromSeconds(
        15 + Math.Abs(agentState.ServerId.GetValueOrDefault()) % 30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(AgentRuntimeDefaults.LivenessCheckInterval, timeProvider);
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            if (CheckAndRestartIfStalled())
                return;
        }
    }

    internal bool CheckAndRestartIfStalled()
    {
        if (!enrollment.IsEnrolled)
            return false;

        var now = timeProvider.GetUtcNow();
        var heartbeatAge = Age(now, health.LastHeartbeatSuccessAt);
        var pollingAge = Age(now, health.LastPollingSuccessAt);
        var heartbeatStalled = heartbeatAge > _heartbeatStallThreshold;
        var pollingStalled = pollingAge > _pollingStallThreshold;

        if (AbortStarvingTaskTrees(heartbeatStalled ? heartbeatAge : null, pollingStalled ? pollingAge : null))
            return false;

        if (heartbeatStalled && pollingStalled)
        {
            logger.LogWarning(
                "Control plane is unreachable: heartbeat and polling have both stalled; preserving the process and retry backoff");
            return false;
        }

        if (!heartbeatStalled && !pollingStalled)
            return false;

        if (!health.IsIdle)
        {
            logger.LogWarning(
                "Local {Loop} loop is stalled but activity remains: tasks={TaskCount}, processes={ProcessCount}; restart deferred",
                heartbeatStalled ? "heartbeat" : "polling",
                health.ActiveTaskCount,
                health.ActiveProcessCount);
            return false;
        }

        var stalledAge = heartbeatStalled ? heartbeatAge!.Value : pollingAge!.Value;
        var threshold = heartbeatStalled ? _heartbeatStallThreshold : _pollingStallThreshold;
        if (stalledAge <= threshold + _restartJitter)
            return false;

        var stalledLoop = heartbeatStalled
            ? $"heartbeat loop ({heartbeatAge!.Value.TotalSeconds:F0}s without a successful heartbeat)"
            : $"polling loop ({pollingAge!.Value.TotalSeconds:F0}s without a successful poll)";
        var reason = $"Aetheus agent self-repair: {stalledLoop} stalled";
        logger.LogCritical(
            "{Reason}; terminating the process so the service manager restarts it",
            reason);
        processRestarter.Restart(reason);
        return true;
    }

    /// <summary>
    /// Incident of 2026-11-29: a build ran in the agent's own cgroup, the cgroup's MemoryHigh throttled every thread
    /// of the agent, and heartbeat and polling stalled for two hours while this watchdog only preserved the process.
    /// A loop stalled beyond <see cref="AgentRuntimeDefaults.StalledTaskTreeAbortAfter"/> while a task process tree
    /// runs now kills that tree: the task fails with the reason below and the agent gets its memory back. The
    /// process itself is kept; the checks below apply again on the next tick, once the tree is gone.
    /// </summary>
    private bool AbortStarvingTaskTrees(TimeSpan? heartbeatStall, TimeSpan? pollingStall)
    {
        var longestStall = (heartbeatStall ?? TimeSpan.Zero) > (pollingStall ?? TimeSpan.Zero)
            ? heartbeatStall
            : pollingStall;
        if (longestStall is not { } stall || stall <= _taskTreeAbortThreshold || !health.HasAbortableTaskTrees)
            return false;

        var loops = (heartbeatStall, pollingStall) switch
        {
            ({ }, { }) => "heartbeat and polling",
            ({ }, null) => "heartbeat",
            _ => "polling"
        };
        var reason = string.Create(
            CultureInfo.InvariantCulture,
            $"Aetheus agent self-repair: the agent's {loops} stalled for {stall.TotalSeconds:F0}s while this task ran; the task's process tree was killed so the agent can report again (a task that starves the agent of memory or CPU stalls it)");
        var aborted = health.AbortTaskTrees(reason);
        logger.LogCritical("{Reason}; {Count} task process tree(s) ended", reason, aborted);
        return true;
    }

    private static TimeSpan? Age(DateTimeOffset now, DateTimeOffset? lastSuccess) =>
        lastSuccess is null ? null : now - lastSuccess.Value;
}
