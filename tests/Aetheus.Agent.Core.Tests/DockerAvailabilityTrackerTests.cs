// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Agent.Core.Configuration;
using Aetheus.Agent.Core.Services;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace Aetheus.Agent.Core.Tests;

public class DockerAvailabilityTrackerTests
{
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 10, 24, 3, 0, 0, TimeSpan.Zero));

    [Fact]
    public void Observe_IndeterminateWithoutAnyConfirmation_ReportsUnavailable()
    {
        var tracker = new DockerAvailabilityTracker(_time);

        Assert.False(tracker.Observe(DockerProbeOutcome.Indeterminate));
    }

    [Fact]
    public void Observe_IndeterminateWithinHoldAfterAvailable_KeepsAvailable()
    {
        var tracker = new DockerAvailabilityTracker(_time);
        Assert.True(tracker.Observe(DockerProbeOutcome.Available));

        _time.Advance(AgentRuntimeDefaults.DockerProbeIndeterminateHold);

        Assert.True(tracker.Observe(DockerProbeOutcome.Indeterminate));
    }

    [Fact]
    public void Observe_IndeterminatePastHold_ReportsUnavailable()
    {
        var tracker = new DockerAvailabilityTracker(_time);
        tracker.Observe(DockerProbeOutcome.Available);

        _time.Advance(AgentRuntimeDefaults.DockerProbeIndeterminateHold + TimeSpan.FromSeconds(1));

        Assert.False(tracker.Observe(DockerProbeOutcome.Indeterminate));
    }

    [Fact]
    public void Observe_DefinitiveUnavailable_ReportsUnavailableAtOnceAndIsNotHeldAsAvailable()
    {
        var tracker = new DockerAvailabilityTracker(_time);
        tracker.Observe(DockerProbeOutcome.Available);

        Assert.False(tracker.Observe(DockerProbeOutcome.Unavailable));
        Assert.False(tracker.Observe(DockerProbeOutcome.Indeterminate));
    }

    [Fact]
    public void AwaitingFirstAnswer_AfterStartWithDockerStillDown_IsTrueUntilDockerAnswers()
    {
        var tracker = new DockerAvailabilityTracker(_time);
        Assert.True(tracker.AwaitingFirstAnswer);

        tracker.Observe(DockerProbeOutcome.Unavailable);
        _time.Advance(TimeSpan.FromMinutes(2));
        Assert.True(tracker.AwaitingFirstAnswer);

        tracker.Observe(DockerProbeOutcome.Available);
        Assert.False(tracker.AwaitingFirstAnswer);

        // Once Docker answered, a later outage goes back to the slow-inventory period, never to per-beat probes.
        tracker.Observe(DockerProbeOutcome.Unavailable);
        Assert.False(tracker.AwaitingFirstAnswer);
    }

    [Fact]
    public void AwaitingFirstAnswer_PastTheStartupWindow_IsFalseOnAHostWithoutDocker()
    {
        var tracker = new DockerAvailabilityTracker(_time);
        tracker.Observe(DockerProbeOutcome.Unavailable);

        _time.Advance(AgentRuntimeDefaults.DockerStartupReprobeWindow);
        Assert.True(tracker.AwaitingFirstAnswer);

        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.False(tracker.AwaitingFirstAnswer);
    }

    [Fact]
    public async Task ProbeAsync_TimedOutCandidate_IsIndeterminateAndStopsProbing()
    {
        var shell = Substitute.For<IShellRunner>();
        shell.RunExecAsync(Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>(), Arg.Any<TimeSpan?>())
            .Returns(Task.FromException<ShellExecResult>(new OperationCanceledException("probe timeout")));

        var outcome = await DockerProbe.ProbeAsync(shell, TestContext.Current.CancellationToken);

        Assert.Equal(DockerProbeOutcome.Indeterminate, outcome);
        await shell.Received(1).RunExecAsync(
            Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>(), Arg.Any<TimeSpan?>());
    }

    [Fact]
    public async Task ProbeAsync_MissingBinaryOnEveryCandidate_IsUnavailable()
    {
        var shell = Substitute.For<IShellRunner>();
        shell.RunExecAsync(Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>(), Arg.Any<TimeSpan?>())
            .Returns(Task.FromException<ShellExecResult>(new System.ComponentModel.Win32Exception(2)));

        Assert.Equal(DockerProbeOutcome.Unavailable, await DockerProbe.ProbeAsync(shell, TestContext.Current.CancellationToken));
    }

    // The review of PLAN-002 (ADR-065): a Docker Desktop in Windows-containers mode answered the server-version probe,
    // so the heartbeat reported Docker available and every scanner stage then failed mid-run on a Linux image.
    [Theory]
    [InlineData("windows 27.3.1", DockerProbeOutcome.UnsupportedEngine)]
    [InlineData("linux 27.3.1", DockerProbeOutcome.Available)]
    [InlineData("LINUX 27.3.1", DockerProbeOutcome.Available)]
    [InlineData("", DockerProbeOutcome.Unavailable)]
    public async Task ProbeAsync_OnAWindowsHost_ReadsTheEngineKind(string answer, DockerProbeOutcome expected)
    {
        var shell = Substitute.For<IShellRunner>();
        shell.RunExecAsync("docker", Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>(), Arg.Any<TimeSpan?>())
            .Returns(new ShellExecResult(0, answer + "\n", string.Empty));

        var outcome = await DockerProbe.ProbeAsync(shell, isWindowsHost: true, TestContext.Current.CancellationToken);

        Assert.Equal(expected, outcome);
        await shell.Received(1).RunExecAsync(
            "docker",
            Arg.Is<IReadOnlyList<string>>(args => args.SequenceEqual(new[] { "info", "--format", "{{.OSType}} {{.ServerVersion}}" })),
            Arg.Any<CancellationToken>(), Arg.Any<TimeSpan?>());
    }

    [Fact]
    public async Task ProbeAsync_OnALinuxHost_StillReadsTheServerVersionOnly()
    {
        var shell = Substitute.For<IShellRunner>();
        shell.RunExecAsync(Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>(), Arg.Any<TimeSpan?>())
            .Returns(new ShellExecResult(0, "27.3.1\n", string.Empty));

        var outcome = await DockerProbe.ProbeAsync(shell, isWindowsHost: false, TestContext.Current.CancellationToken);

        Assert.Equal(DockerProbeOutcome.Available, outcome);
        await shell.Received(1).RunExecAsync(
            "docker",
            Arg.Is<IReadOnlyList<string>>(args => args.SequenceEqual(new[] { "info", "--format", "{{.ServerVersion}}" })),
            Arg.Any<CancellationToken>(), Arg.Any<TimeSpan?>());
    }

    [Fact]
    public void Observe_UnsupportedEngine_IsReportedUnavailableAtOnce()
    {
        var tracker = new DockerAvailabilityTracker(_time);
        tracker.Observe(DockerProbeOutcome.Available);

        Assert.False(tracker.Observe(DockerProbeOutcome.UnsupportedEngine));
        // Like a definitive absence, it is not a slow daemon: a later indeterminate probe does not bring Docker back.
        Assert.False(tracker.Observe(DockerProbeOutcome.Indeterminate));
    }

    [Fact]
    public async Task ProbeAsync_CallerCancellation_IsPropagatedNotReadAsAbsence()
    {
        var shell = Substitute.For<IShellRunner>();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        shell.RunExecAsync(Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>(), Arg.Any<TimeSpan?>())
            .Returns(Task.FromException<ShellExecResult>(new OperationCanceledException(cts.Token)));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => DockerProbe.ProbeAsync(shell, cts.Token));
        Assert.False(await DockerProbe.IsAvailableAsync(shell, cts.Token));
    }
}
