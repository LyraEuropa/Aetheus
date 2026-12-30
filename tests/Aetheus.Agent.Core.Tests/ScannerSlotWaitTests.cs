// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics;
using Aetheus.Agent.Core.Configuration;
using Aetheus.Agent.Core.Executors;
using Aetheus.Agent.Core.Operations;
using Aetheus.Agent.Core.Services;
using Aetheus.Shared.Components.Pipelines;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace Aetheus.Agent.Core.Tests;

/// <summary>Run 6068 (2026-12-26): a scan that waited 722 s for its slot was ended after 172 s of its 900 s. The clock
/// and the scanner process are doubles; the budget is the one every scan of the agent shares.</summary>
[Collection(ProcessSpawningTestCollection.Name)]
public sealed class ScannerSlotWaitTests : IDisposable
{
    private const string Scanner = "trivy-iac";
    private readonly string _root = Directory.CreateTempSubdirectory("aetheus-scanner-slot-").FullName;
    private readonly IServerApiClient _api = Substitute.For<IServerApiClient>();
    private readonly IScannerProcessRunner _runner = Substitute.For<IScannerProcessRunner>();
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 26, 16, 0, 0, TimeSpan.Zero));
    private readonly TaskCompletionSource<string> _waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<string> _log = [];

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    [InlineData(4500, "900", 900)]
    [InlineData(900, null, 178)] // a backend that sends no scan limit ends the task at 900 s whatever the agent does
    public async Task TheWaitForASlot_LeavesTheScanItsOwnLimit(int taskTimeout, string? scanTimeout, int expected)
    {
        var occupied = await OccupyAsync();
        var scan = StartAsync(taskTimeout, scanTimeout);
        var waiting = await _waiting.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        _clock.Advance(TimeSpan.FromSeconds(722));
        Assert.False(scan.IsCompleted);

        await occupied.DisposeAsync();
        var result = await scan.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        Assert.True(result.TimedOut);
        await _runner.Received(1).RunAsync(Arg.Any<ProcessStartInfo>(), expected,
            Arg.Any<Func<string, TaskLogLevel, Task>>(), Arg.Any<CancellationToken>());
        Assert.Contains("on zz-server", waiting, StringComparison.Ordinal);
        Assert.Contains("trivy-dependencies of run 41", waiting, StringComparison.Ordinal);
        Assert.Contains("##aetheus[pipelinemetric key=scanner.budget.wait;type=Duration;unit=s]722", _log);
    }

    [Fact]
    public async Task AWaitPastItsOwnLimit_FailsTheStepAndNamesTheServer_WithoutScanning()
    {
        await using var occupied = await OccupyAsync();
        var scan = StartAsync(4500, "900");
        await _waiting.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        _clock.Advance(TimeSpan.FromSeconds(3599));
        Assert.False(scan.IsCompleted);
        _clock.Advance(TimeSpan.FromSeconds(1));

        var result = await scan.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        Assert.True(result.TimedOut);
        Assert.NotEqual(0, result.ExitCode);
        await _runner.DidNotReceive().RunAsync(Arg.Any<ProcessStartInfo>(), Arg.Any<int>(),
            Arg.Any<Func<string, TaskLogLevel, Task>>(), Arg.Any<CancellationToken>());
        await _api.Received(1).PublishAnalysisReportAsync(42,
            Arg.Is<PublishAnalysisReportRequest>(request => request.Status == AnalysisReportStatus.TimedOut
                && request.ErrorMessage!.Contains("waited 3600 s for a scanner slot on zz-server", StringComparison.Ordinal)),
            Arg.Any<CancellationToken>());
    }

    // The whole budget, so the scan waits whatever its own declaration.
    private static Task<IAsyncDisposable> OccupyAsync() => ScannerResourceBudget.Shared.AcquireAsync(
        new ScannerManifestEntry { Key = "full", Memory = "6656m", Cpus = "7" }, TestContext.Current.CancellationToken, "trivy-dependencies of run 41");

    private Task<ExecutorResult> StartAsync(int taskTimeout, string? scanTimeout)
    {
        var source = Directory.CreateDirectory(Path.Combine(_root, "source")).FullName;
        _runner.RunAsync(Arg.Any<ProcessStartInfo>(), Arg.Any<int>(), Arg.Any<Func<string, TaskLogLevel, Task>>(),
            Arg.Any<CancellationToken>()).Returns(new ExecutorResult(-1, true));
        _api.PublishAnalysisReportAsync(42, Arg.Any<PublishAnalysisReportRequest>(), Arg.Any<CancellationToken>())
            .Returns(new AnalysisReportDto { GateStatus = AnalysisGateStatus.Error });
        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["AETHEUS_RUN_ID"] = "42",
            ["AETHEUS_WORKING_DIR"] = source,
            ["AETHEUS_WORKSPACE_MODE"] = "process",
            ["AGENT_NAME"] = "zz-server"
        };
        if (scanTimeout is not null) environment["AETHEUS_SCANNER_TIMEOUT_SECONDS"] = scanTimeout;
        var executor = new ScannerOperationExecutor(
            _api,
            Substitute.For<IHttpClientFactory>(),
            Options.Create(new AetheusAgentOptions { WorkDirectory = _root }),
            _runner,
            new ScannerSourceProjectionManager(NullLogger.Instance, TimeSpan.Zero),
            _clock,
            NullLogger<ScannerOperationExecutor>.Instance);
        return executor.ExecuteAsync(OperationKind.PipelineRunScanner, Scanner, environment, taskTimeout,
            (message, _) =>
            {
                lock (_log) _log.Add(message);
                if (message.StartsWith("Waiting for a scanner slot", StringComparison.Ordinal)) _waiting.TrySetResult(message);
                return Task.CompletedTask;
            }, TestContext.Current.CancellationToken);
    }
}
