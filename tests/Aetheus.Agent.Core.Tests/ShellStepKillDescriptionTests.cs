// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Agent.Core.Executors;

namespace Aetheus.Agent.Core.Tests;

/// <summary>
/// Incident of 2026-11-27: a step whose processes the out-of-memory killer ends must show a memory failure. The
/// agent cgroup's own kill count decides for any non-zero exit (the usual victim is csc or an MSBuild node and the
/// step then exits 1); without it, the host-wide count is only trusted for a step itself killed (exit 137).
/// </summary>
public sealed class ShellStepKillDescriptionTests
{
    private readonly List<(string Line, TaskLogLevel Level)> _output = [];

    private Task Capture(string line, TaskLogLevel level)
    {
        _output.Add((line, level));
        return Task.CompletedTask;
    }

    private static OomKillCounters Cgroup(long kills, long host = 100) => new(kills, host);
    private static OomKillCounters HostOnly(long kills) => new(null, kills);

    // Review finding 3: the compiler child is killed, dotnet itself exits 1.
    [Theory]
    [InlineData(1)]
    [InlineData(137)]
    public async Task AnyFailure_WhileTheCgroupOomKillCountRose_IsAnOutOfMemoryFailure(int exitCode)
    {
        var result = await ShellExecutorBase.DescribeKillAsync(new ExecutorResult(exitCode, false), Cgroup(4), Cgroup(5), Capture);

        Assert.Equal(exitCode, result.ExitCode);
        Assert.Equal(TaskFailureCodes.OutOfMemory, result.FailureCode);
        Assert.Contains("agent's cgroup", result.FailureReason, StringComparison.Ordinal);
        Assert.Contains(_output, line => line.Level == TaskLogLevel.Error && line.Line == result.FailureReason);
    }

    // Review finding 3: a kill elsewhere on the host is not this step's failure once the cgroup count is known.
    [Fact]
    public async Task Exit137_WhileOnlyTheHostCountRose_IsASigKillOnly()
    {
        var original = new ExecutorResult(137, false);

        var result = await ShellExecutorBase.DescribeKillAsync(original, Cgroup(4, host: 10), Cgroup(4, host: 11), Capture);

        Assert.Same(original, result);
        Assert.Contains(_output, line => line.Line.Contains("cgroup recorded no out-of-memory kill", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WithoutTheCgroupCount_Exit137WhileTheHostCountRose_IsAnOutOfMemoryFailure()
    {
        var result = await ShellExecutorBase.DescribeKillAsync(new ExecutorResult(137, false), HostOnly(4), HostOnly(5), Capture);

        Assert.Equal(TaskFailureCodes.OutOfMemory, result.FailureCode);
        Assert.Contains("out-of-memory killer", result.FailureReason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WithoutTheCgroupCount_Exit137WithoutAnOomKill_IsSaidToBeASigKillOnly()
    {
        var original = new ExecutorResult(137, false);

        var result = await ShellExecutorBase.DescribeKillAsync(original, HostOnly(4), HostOnly(4), Capture);

        Assert.Same(original, result);
        Assert.Contains(_output, line => line.Line.Contains("no out-of-memory kill", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(1, false, null, null, 4L, 5L)]      // host count only: an exit 1 is not attributed
    [InlineData(0, false, 4L, 5L, 4L, 5L)]          // success stays success
    [InlineData(1, false, 4L, 4L, 4L, 5L)]          // ordinary failure
    [InlineData(137, true, 4L, 5L, 4L, 5L)]         // a timeout keeps its own reason
    [InlineData(137, false, null, null, null, null)]
    public async Task OtherOutcomes_AreLeftAsTheyAre(
        int exitCode, bool timedOut, long? cgroupBefore, long? cgroupAfter, long? hostBefore, long? hostAfter)
    {
        var original = new ExecutorResult(exitCode, timedOut);

        var result = await ShellExecutorBase.DescribeKillAsync(
            original, new OomKillCounters(cgroupBefore, hostBefore), new OomKillCounters(cgroupAfter, hostAfter), Capture);

        Assert.Same(original, result);
        Assert.Empty(_output);
    }

    // Incident of 2026-11-29: a tree the liveness watchdog ended keeps the watchdog's reason, even when an
    // out-of-memory kill was counted while it ran.
    [Fact]
    public async Task WatchdogAbort_KeepsItsOwnReason()
    {
        var original = new ExecutorResult(-1, false, FailureReason: "Aetheus agent self-repair: heartbeat stalled");

        var result = await ShellExecutorBase.DescribeKillAsync(original, Cgroup(4), Cgroup(5), Capture);

        Assert.Same(original, result);
        Assert.Empty(_output);
    }
}
