// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Agent.Core.Services;

namespace Aetheus.Agent.Core.Workers;

/// <summary>What the admission check decided for one poll.</summary>
public enum MemoryAdmissionVerdict
{
    /// <summary>Plenty of memory and nothing running, or the check is off: the free slots are claimed as they are.</summary>
    Admit,
    /// <summary>Enough memory, but a task already runs or the room left is under twice the threshold: one new task
    /// at most, so the next poll measures again once that newcomer has grown.</summary>
    AdmitOne,
    /// <summary>Too little memory with tasks already running: nothing new is claimed, the queue waits.</summary>
    Hold,
    /// <summary>Too little memory but nothing runs on this agent: one task starts anyway, so the queue can never
    /// wait on memory that no task of this agent holds.</summary>
    AdmitAlone,
    /// <summary>The host's memory could not be read: the free slots are claimed as they are.</summary>
    Unknown
}

public sealed record MemoryAdmission(MemoryAdmissionVerdict Verdict, long AvailableMiB, long ThresholdMiB);

/// <summary>
/// The memory admission check run before the agent claims more work (incident of 2026-11-27: a compile and a
/// deployment started side by side on a 16 GB host took it to its last page and froze it for six hours). The
/// budget is the host's available memory, bounded by the room left under the agent's own cgroup limit
/// (MemoryMax of the unit) when it has one, and the threshold is taken from that limit rather than from the host.
/// Below the threshold, the agent claims nothing while one of its tasks runs: the queued step stays Pending on the
/// control plane, which shows the run's waiting reason, and the next poll checks again. With nothing running
/// it still starts one task, with a warning, because waiting would then wait on memory this agent cannot free.
/// </summary>
public sealed class MemoryAdmissionGate(
    IHostMemoryReader memoryReader,
    IServerApiClient apiClient,
    IOptions<AetheusAgentOptions> options,
    TimeProvider timeProvider,
    ILogger<MemoryAdmissionGate> logger)
{
    /// <summary>A hold that lasts is re-sent at this pace, so a step queued during it shows the reason too; a report
    /// that failed is tried again at the same pace, never on every poll.</summary>
    internal static readonly TimeSpan HoldReportInterval = TimeSpan.FromSeconds(30);

    private const long MiB = 1024 * 1024;
    private readonly MemoryAdmissionOptions _options = options.Value.MemoryAdmission;
    private MemoryAdmission? _pending;
    // True at start: a process that replaces one stopped during a hold (restart, self-update, crash) clears the
    // wait its predecessor reported, which nobody else would end, with one report on its first admitted poll.
    private bool _holdOutstanding = options.Value.MemoryAdmission.Enabled;
    private bool _heldInThisProcess;
    private bool _holdLogged;
    private DateTimeOffset? _lastHoldSent;
    private DateTimeOffset _retryNotBefore = DateTimeOffset.MinValue;

    /// <summary>The threshold in MiB: the larger of the configured floor and the configured share of
    /// <paramref name="totalMiB"/>.</summary>
    public static long ThresholdMiB(long totalMiB, MemoryAdmissionOptions options) =>
        Math.Max(options.MinimumAvailableMiB, totalMiB * options.MinimumAvailablePercent / 100);

    public static MemoryAdmission Decide(HostMemorySnapshot? memory, int runningTasks, MemoryAdmissionOptions options)
    {
        if (!options.Enabled)
            return new MemoryAdmission(MemoryAdmissionVerdict.Admit, 0, 0);
        if (memory is null || memory.TotalBytes <= 0)
            return new MemoryAdmission(MemoryAdmissionVerdict.Unknown, 0, 0);

        var budgetBytes = memory.TotalBytes;
        var availableBytes = memory.AvailableBytes;
        if (memory.CgroupLimitBytes is > 0 and var limit)
        {
            budgetBytes = Math.Min(budgetBytes, limit);
            if (memory.CgroupUsageBytes is { } usage)
                availableBytes = Math.Min(availableBytes, Math.Max(0, limit - usage));
        }

        var availableMiB = availableBytes / MiB;
        var thresholdMiB = ThresholdMiB(budgetBytes / MiB, options);
        MemoryAdmissionVerdict verdict;
        if (availableMiB < thresholdMiB)
            verdict = runningTasks > 0 ? MemoryAdmissionVerdict.Hold : MemoryAdmissionVerdict.AdmitAlone;
        else
            verdict = runningTasks > 0 || availableMiB < 2 * thresholdMiB
                ? MemoryAdmissionVerdict.AdmitOne
                : MemoryAdmissionVerdict.Admit;
        return new MemoryAdmission(verdict, availableMiB, thresholdMiB);
    }

    /// <summary>The number of tasks this poll may claim, given <paramref name="freeSlots"/> and the
    /// <paramref name="runningTasks"/> already tracked. The control plane is told afterwards, by
    /// <see cref="ReportAsync"/>, once the claim is made.</summary>
    public int Admit(int freeSlots, int runningTasks)
    {
        if (freeSlots <= 0)
            return freeSlots;

        var admission = Decide(memoryReader.ReadMemory(), runningTasks, _options);
        _pending = admission;
        switch (admission.Verdict)
        {
            case MemoryAdmissionVerdict.Hold:
                if (!_holdLogged)
                    logger.LogWarning(
                        "Queued work waits for memory: {Available} MiB available, {Threshold} MiB required to start a task beside the {Running} running",
                        admission.AvailableMiB, admission.ThresholdMiB, runningTasks);
                _holdLogged = true;
                return 0;
            case MemoryAdmissionVerdict.AdmitAlone:
                // Warned in ReportAsync, and only when a task was really claimed: an idle agent polls every few
                // seconds and must not warn about a start that never happens.
                _holdLogged = false;
                return 1;
            case MemoryAdmissionVerdict.AdmitOne:
                _holdLogged = false;
                return 1;
            case MemoryAdmissionVerdict.Unknown:
                logger.LogDebug("Host memory unreadable: the memory admission check does not apply to this poll");
                _holdLogged = false;
                return freeSlots;
            default:
                _holdLogged = false;
                return freeSlots;
        }
    }

    /// <summary>Tells the control plane about the last decision, best effort: a hold when it starts and then every
    /// <see cref="HoldReportInterval"/>, its end once. The report only explains the wait on the run page; the hold
    /// itself is the claim of zero tasks, so a control plane that cannot be told (an older backend, a network
    /// blip, an open circuit) still sees the queue wait. Nothing here ever fails the poll.
    /// <paramref name="claimedTasks"/> is the number of tasks the poll actually claimed: a start under the threshold
    /// is only warned about when one really happens.</summary>
    public async Task ReportAsync(int serverId, int claimedTasks, CancellationToken ct)
    {
        if (_pending is not { } admission)
            return;
        _pending = null;

        if (admission.Verdict == MemoryAdmissionVerdict.AdmitAlone && claimedTasks > 0)
            logger.LogWarning(
                "Only {Available} MiB available ({Threshold} MiB required), but no task runs on this agent: starting one task anyway",
                admission.AvailableMiB, admission.ThresholdMiB);

        var now = timeProvider.GetUtcNow();
        if (admission.Verdict == MemoryAdmissionVerdict.Hold)
        {
            // Counted as soon as it is decided, so its end is always sent.
            _holdOutstanding = true;
            _heldInThisProcess = true;
            if (_lastHoldSent is { } sent && now - sent < HoldReportInterval)
                return;
            if (await SendAsync(serverId, admission, holding: true, now, ct).ConfigureAwait(false))
                _lastHoldSent = now;
            return;
        }

        if (!_holdOutstanding)
            return;
        if (await SendAsync(serverId, admission, holding: false, now, ct).ConfigureAwait(false))
        {
            if (_heldInThisProcess)
                logger.LogInformation("Memory is available again ({Available} MiB): queued work is claimed again", admission.AvailableMiB);
            _holdOutstanding = false;
            _heldInThisProcess = false;
            _lastHoldSent = null;
        }
    }

    private async Task<bool> SendAsync(int serverId, MemoryAdmission admission, bool holding, DateTimeOffset now, CancellationToken ct)
    {
        if (now < _retryNotBefore)
            return false;
        try
        {
            await apiClient.ReportMemoryHoldAsync(serverId, new AgentMemoryHoldRequest
            {
                Holding = holding,
                AvailableMiB = admission.AvailableMiB,
                ThresholdMiB = admission.ThresholdMiB
            }, ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (
            ex is HttpRequestException or Polly.ExecutionRejectedException
            || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            logger.LogDebug(ex, "The memory wait could not be reported; the queued work waits all the same");
            _retryNotBefore = now + HoldReportInterval;
            return false;
        }
    }
}
