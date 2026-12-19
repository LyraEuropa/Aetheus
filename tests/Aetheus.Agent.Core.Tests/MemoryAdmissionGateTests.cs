// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Agent.Core.Configuration;
using Aetheus.Agent.Core.Services;
using Aetheus.Agent.Core.Workers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Aetheus.Agent.Core.Tests;

/// <summary>A gate whose memory reading is unavailable: it never changes the free slots, for the tests about
/// something else.</summary>
internal static class MemoryAdmissionFixture
{
    public static MemoryAdmissionGate Unchecked(IServerApiClient api) =>
        new(new FixedMemory(null), api, Options.Create(new AetheusAgentOptions()), TimeProvider.System,
            NullLogger<MemoryAdmissionGate>.Instance);

    public sealed class FixedMemory(HostMemorySnapshot? snapshot) : IHostMemoryReader
    {
        public HostMemorySnapshot? Current { get; set; } = snapshot;
        public HostMemorySnapshot? ReadMemory() => Current;
    }
}

/// <summary>
/// The admission check before the agent claims more work (incident of 2026-11-27: a compile and a deployment
/// started side by side froze a 16 GB host). Below the threshold it claims nothing while a task runs and says why;
/// alone on the agent it still starts one task, with a warning. The budget is the agent's cgroup when it has a
/// limit, and beside a running task (or close to the threshold) one task starts per poll at most.
/// </summary>
public sealed class MemoryAdmissionGateTests
{
    private const long MiB = 1024 * 1024;
    private const long Host16GiB = 16L * 1024 * MiB;

    private readonly IServerApiClient _api = Substitute.For<IServerApiClient>();
    private readonly CapturingLogger _logger = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 28, 8, 0, 0, TimeSpan.Zero));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private MemoryAdmissionGate Gate(MemoryAdmissionFixture.FixedMemory memory, MemoryAdmissionOptions? options = null) =>
        new(memory, _api, Options.Create(new AetheusAgentOptions { MemoryAdmission = options ?? new() }), _time, _logger);

    // By default the queue holds enough work for every slot granted, so the poll claims them all.
    private async Task<int> PollAsync(MemoryAdmissionGate gate, int freeSlots, int runningTasks, int? claimed = null)
    {
        var slots = gate.Admit(freeSlots, runningTasks);
        await gate.ReportAsync(7, claimed ?? slots, Ct);
        return slots;
    }

    private Task HoldsSent(int count) => _api.Received(count).ReportMemoryHoldAsync(
        7, Arg.Is<AgentMemoryHoldRequest>(hold => hold.Holding), Arg.Any<CancellationToken>());

    [Fact]
    public void Threshold_IsTheLargerOfTheFloorAndTheShareOfTotalMemory()
    {
        Assert.Equal(2457, MemoryAdmissionGate.ThresholdMiB(16_384, new MemoryAdmissionOptions()));
        Assert.Equal(2048, MemoryAdmissionGate.ThresholdMiB(4_096, new MemoryAdmissionOptions()));
        Assert.Equal(4915, MemoryAdmissionGate.ThresholdMiB(16_384,
            new MemoryAdmissionOptions { MinimumAvailableMiB = 1024, MinimumAvailablePercent = 30 }));
    }

    [Fact]
    public async Task BelowThreshold_WithATaskRunning_ClaimsNothingAndReportsTheWait()
    {
        var gate = Gate(new(new HostMemorySnapshot(Host16GiB, 1024 * MiB)));

        Assert.Equal(0, await PollAsync(gate, freeSlots: 1, runningTasks: 1));

        await _api.Received(1).ReportMemoryHoldAsync(
            7,
            Arg.Is<AgentMemoryHoldRequest>(hold => hold.Holding && hold.AvailableMiB == 1024 && hold.ThresholdMiB == 2457),
            Arg.Any<CancellationToken>());
        Assert.Contains(LogLevel.Warning, _logger.Levels);
    }

    // Review finding 1: the unit's MemoryMax bounds the steps however free the host is.
    [Fact]
    public async Task CgroupNearItsLimit_OnAHostWithPlentyFree_Holds()
    {
        var gate = Gate(new(new HostMemorySnapshot(
            Host16GiB, 12L * 1024 * MiB, CgroupLimitBytes: 8L * 1024 * MiB, CgroupUsageBytes: 7L * 1024 * MiB)));

        Assert.Equal(0, await PollAsync(gate, freeSlots: 1, runningTasks: 1));

        // 1024 MiB left under the 8 GiB limit; threshold max(2048, 15 % of 8192) = 2048.
        await _api.Received(1).ReportMemoryHoldAsync(
            7,
            Arg.Is<AgentMemoryHoldRequest>(hold => hold.Holding && hold.AvailableMiB == 1024 && hold.ThresholdMiB == 2048),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public void CgroupWithoutLimitOrUsage_LeavesTheHostReading()
    {
        var options = new MemoryAdmissionOptions();
        var noLimit = MemoryAdmissionGate.Decide(
            new HostMemorySnapshot(Host16GiB, 12L * 1024 * MiB, CgroupLimitBytes: null, CgroupUsageBytes: 15L * 1024 * MiB), 0, options);
        Assert.Equal((MemoryAdmissionVerdict.Admit, 12L * 1024, 2457L), (noLimit.Verdict, noLimit.AvailableMiB, noLimit.ThresholdMiB));

        var limitOnly = MemoryAdmissionGate.Decide(
            new HostMemorySnapshot(Host16GiB, 12L * 1024 * MiB, CgroupLimitBytes: 8L * 1024 * MiB), 0, options);
        Assert.Equal((MemoryAdmissionVerdict.Admit, 12L * 1024, 2048L), (limitOnly.Verdict, limitOnly.AvailableMiB, limitOnly.ThresholdMiB));
    }

    // Review finding 2: one poll must not start a compile and a deployment in the same second.
    [Theory]
    [InlineData(8L * 1024, 1, 1)]   // plenty, but a task already runs
    [InlineData(4L * 1024, 0, 1)]   // nothing runs, but under twice the threshold (2 x 2457 MiB)
    [InlineData(8L * 1024, 0, 3)]   // nothing runs and plenty: every free slot
    public async Task AboveThreshold_ClaimsOneTaskBesideARunningOneOrCloseToTheThreshold(
        long availableMiB, int runningTasks, int expectedSlots)
    {
        var gate = Gate(new(new HostMemorySnapshot(Host16GiB, availableMiB * MiB)));

        Assert.Equal(expectedSlots, await PollAsync(gate, freeSlots: 3, runningTasks));
        await HoldsSent(0);
    }

    [Fact]
    public async Task BelowThreshold_AloneOnTheAgent_StartsOneTaskWithAWarning()
    {
        var gate = Gate(new(new HostMemorySnapshot(Host16GiB, 512 * MiB)));

        Assert.Equal(1, await PollAsync(gate, freeSlots: 2, runningTasks: 0));
        Assert.Single(_logger.Levels, level => level == LogLevel.Warning);
        await HoldsSent(0);
    }

    // O-16 (2026-12-04): an idle Windows agent under a build's memory pressure warned every 10 s poll about "starting
    // one task anyway" while its queue was empty. Polls that claim nothing stay silent; the start that really
    // happens is still warned about, once.
    [Fact]
    public async Task BelowThreshold_AloneOnTheAgent_WithAnEmptyQueue_DoesNotWarn()
    {
        var gate = Gate(new(new HostMemorySnapshot(Host16GiB, 512 * MiB)));

        for (var poll = 0; poll < 12; poll++)
        {
            Assert.Equal(1, await PollAsync(gate, freeSlots: 2, runningTasks: 0, claimed: 0));
            _time.Advance(TimeSpan.FromSeconds(10));
        }
        Assert.DoesNotContain(LogLevel.Warning, _logger.Levels);

        await PollAsync(gate, freeSlots: 2, runningTasks: 0, claimed: 1);
        Assert.Single(_logger.Levels, level => level == LogLevel.Warning);
    }

    // Review finding 8: a lasting hold is not re-sent on every 2 s poll.
    [Fact]
    public async Task LastingHold_IsResentEveryThirtySecondsOnly()
    {
        var gate = Gate(new(new HostMemorySnapshot(Host16GiB, 1024 * MiB)));

        await PollAsync(gate, 1, 1);
        _time.Advance(TimeSpan.FromSeconds(2));
        await PollAsync(gate, 1, 1);
        _time.Advance(TimeSpan.FromSeconds(2));
        await PollAsync(gate, 1, 1);
        await HoldsSent(1);

        _time.Advance(MemoryAdmissionGate.HoldReportInterval);
        await PollAsync(gate, 1, 1);
        await HoldsSent(2);
    }

    [Fact]
    public async Task MemoryBack_EndsTheReportedWaitOnce()
    {
        var memory = new MemoryAdmissionFixture.FixedMemory(new HostMemorySnapshot(Host16GiB, 1024 * MiB));
        var gate = Gate(memory);
        await PollAsync(gate, 1, 1);

        memory.Current = new HostMemorySnapshot(Host16GiB, 6L * 1024 * MiB);
        Assert.Equal(1, await PollAsync(gate, 1, 1));
        Assert.Equal(1, await PollAsync(gate, 1, 1));

        await _api.Received(1).ReportMemoryHoldAsync(
            7, Arg.Is<AgentMemoryHoldRequest>(hold => !hold.Holding), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UnreadableMemory_OrCheckTurnedOff_LeavesTheSlotsAsTheyAre()
    {
        Assert.Equal(2, await PollAsync(Gate(new(null)), 2, 1));
        Assert.Equal(2, await PollAsync(Gate(
            new(new HostMemorySnapshot(Host16GiB, 10 * MiB)),
            new MemoryAdmissionOptions { Enabled = false }), 2, 1));
    }

    // Review finding 9: the resilience handler's own rejections (timeout, open circuit) never abort the poll, and
    // an end that could not be sent is sent again.
    [Fact]
    public async Task UnreachableControlPlane_StillHoldsTheQueue_AndRetriesTheEnd()
    {
        var memory = new MemoryAdmissionFixture.FixedMemory(new HostMemorySnapshot(Host16GiB, 1024 * MiB));
        var gate = Gate(memory);
        _api.ReportMemoryHoldAsync(Arg.Any<int>(), Arg.Any<AgentMemoryHoldRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new Polly.Timeout.TimeoutRejectedException());
        Assert.Equal(0, await PollAsync(gate, 1, 1));

        _api.ReportMemoryHoldAsync(Arg.Any<int>(), Arg.Any<AgentMemoryHoldRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new Polly.CircuitBreaker.BrokenCircuitException());
        memory.Current = new HostMemorySnapshot(Host16GiB, 6L * 1024 * MiB);
        // A failed report is not retried on every poll: the next try waits for the report interval.
        Assert.Equal(1, await PollAsync(gate, 1, 1));
        _time.Advance(MemoryAdmissionGate.HoldReportInterval);
        Assert.Equal(1, await PollAsync(gate, 1, 1));

        _api.ReportMemoryHoldAsync(Arg.Any<int>(), Arg.Any<AgentMemoryHoldRequest>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        await PollAsync(gate, 1, 1);
        _time.Advance(MemoryAdmissionGate.HoldReportInterval);
        await PollAsync(gate, 1, 1);
        await PollAsync(gate, 1, 1);
        // The failed end, then its successful retry; nothing after it.
        await _api.Received(2).ReportMemoryHoldAsync(
            7, Arg.Is<AgentMemoryHoldRequest>(hold => !hold.Holding), Arg.Any<CancellationToken>());
    }

    // Review finding 8: a process that replaces one stopped during a hold clears the wait its predecessor reported.
    [Fact]
    public async Task FreshProcess_ClearsAPredecessorsWaitOnce_UnlessTheCheckIsOff()
    {
        var gate = Gate(new(new HostMemorySnapshot(Host16GiB, 12L * 1024 * MiB)));
        await PollAsync(gate, 2, 0);
        await PollAsync(gate, 2, 0);
        await _api.Received(1).ReportMemoryHoldAsync(
            7, Arg.Is<AgentMemoryHoldRequest>(hold => !hold.Holding), Arg.Any<CancellationToken>());

        _api.ClearReceivedCalls();
        await PollAsync(Gate(new(new HostMemorySnapshot(Host16GiB, 12L * 1024 * MiB)), new MemoryAdmissionOptions { Enabled = false }), 2, 0);
        await _api.DidNotReceiveWithAnyArgs().ReportMemoryHoldAsync(default, default!, Arg.Any<CancellationToken>());
    }

    private sealed class CapturingLogger : ILogger<MemoryAdmissionGate>
    {
        public List<LogLevel> Levels { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Levels.Add(logLevel);
    }
}
