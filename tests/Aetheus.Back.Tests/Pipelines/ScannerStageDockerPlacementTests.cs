// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Services;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>PLAN-002 L4 (ADR-065): every platform scanner runs in a Linux container (OpenGrep's verified binary
/// included), so a stage with a scanner step needs Docker on its runner like an <c>isolation: container</c> stage. On a
/// runner without Docker it is refused at placement with a sentence naming the stage, the scanner and the runner, instead
/// of being handed to the agent and failing there as "unavailable"; a runner just back from a restart is waited for.</summary>
public class ScannerStageDockerPlacementTests
{
    private static readonly DateTime RestartReported = new(2026, 12, 8, 22, 0, 0, DateTimeKind.Utc);

    private static PipelineStageDefinition ScannerStage() => new()
    {
        Name = "Scan source",
        Steps =
        [
            new PipelineStepDefinition { Name = "Scan secrets", Type = "scanner", Scanner = "gitleaks" },
            new PipelineStepDefinition { Name = "Scan code (SAST)", Type = "scanner", Scanner = "opengrep" }
        ]
    };

    private static Server Runner(bool dockerAvailable) =>
        new() { Id = 6, Name = "DESKTOP-G3DN2PK", DockerAvailable = dockerAvailable };

    [Fact]
    public void CheckIsolationPolicy_ScannerStageOnARunnerWithoutDocker_IsRefusedWithTheReason()
    {
        var refusal = PipelineRunHelpers.CheckIsolationPolicy("Scan source", ScannerStage(), Runner(dockerAvailable: false));

        Assert.NotNull(refusal);
        Assert.Contains("Stage 'Scan source'", refusal, StringComparison.Ordinal);
        Assert.Contains("'Scan secrets'", refusal, StringComparison.Ordinal);
        Assert.Contains("runner 'DESKTOP-G3DN2PK' has no Docker available", refusal, StringComparison.Ordinal);
        Assert.Contains("Docker Desktop", refusal, StringComparison.Ordinal);
    }

    [Fact]
    public void CheckIsolationPolicy_ScannerStageOnARunnerWithDocker_IsAccepted() =>
        Assert.Null(PipelineRunHelpers.CheckIsolationPolicy("Scan source", ScannerStage(), Runner(dockerAvailable: true)));

    [Fact]
    public void CheckIsolationPolicy_ShellStageOnARunnerWithoutDocker_StaysAccepted()
    {
        var stage = new PipelineStageDefinition
        {
            Name = "Build",
            Steps = [new PipelineStepDefinition { Name = "build", Shell = "dotnet build" }]
        };

        Assert.Null(PipelineRunHelpers.CheckIsolationPolicy("Build", stage, Runner(dockerAvailable: false)));
    }

    [Fact]
    public void DockerStartupWait_ScannerStageRightAfterARestart_Waits()
    {
        var restart = new AgentRestartInfo(
            "Stopped", "The host asked the agent process to stop", RestartReported.AddMinutes(-2),
            HostRebootVerdict.Yes, RestartReported);

        var wait = RunnerDockerStartupWait.Describe(
            "Scan source", ScannerStage(), Runner(dockerAvailable: false), restart, RestartReported.AddSeconds(30));

        Assert.NotNull(wait);
        Assert.Contains("waits for Docker on runner 'DESKTOP-G3DN2PK'", wait, StringComparison.Ordinal);
    }
}
