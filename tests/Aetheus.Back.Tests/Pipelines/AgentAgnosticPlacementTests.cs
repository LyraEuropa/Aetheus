// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// O-34 (user order of 2026-12-13, PRIORITY): every step runs on whichever agent is available, Linux or Windows. A stage
/// that names no OS goes to the free runner that can run it, whatever its system; a stage that pins an OS goes only to a
/// runner of that system, busy or not, and waits for it. When several runners are free the choice is fair: work waiting
/// to be claimed counts as work, and equal runners take turns. Real resolver and selector over an in-memory database,
/// with the production fleet: the Linux VPS (server 5) and the Windows workstation DESKTOP-G3DN2PK (server 6), both
/// with Docker; the Windows one with Git for Windows' bash.
/// </summary>
public sealed class AgentAgnosticPlacementTests : IDisposable
{
    private const int OrganizationId = 3;
    private const int LinuxId = 5;
    private const int WindowsId = 6;
    private readonly AppDbContext _db;
    private readonly PipelineReadyStageServerSelector _selector;

    public AgentAgnosticPlacementTests()
    {
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options);
        var reader = new PipelineServerResolver(_db);
        _selector = new PipelineReadyStageServerSelector(reader, new PipelineDispatchServerResolver(reader), NullLogger.Instance);
    }

    public void Dispose() => _db.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task SeedAsync(bool linuxOnline = true, bool windowsOnline = true, bool windowsDocker = true)
    {
        _db.Servers.Add(Runner(LinuxId, "build-host-01.example", OsType.Linux, linuxOnline, docker: true));
        _db.Servers.Add(Runner(WindowsId, "DESKTOP-G3DN2PK", OsType.Windows, windowsOnline, windowsDocker));
        await _db.SaveChangesAsync(Ct);
    }

    private static Server Runner(int id, string name, OsType os, bool online, bool docker) => new()
    {
        Id = id,
        Name = name,
        Hostname = name,
        OrganizationId = OrganizationId,
        Status = online ? ServerStatus.Online : ServerStatus.Offline,
        OsType = os,
        PipelineRunnerEnabled = true,
        DockerAvailable = docker,
        Tags = "[]",
        AgentProtocolVersion = AgentProtocol.CurrentVersion,
        AgentCapabilitiesJson = JsonSerializer.Serialize(new[]
        {
            AgentCapabilities.PipelineBuild, AgentCapabilities.PosixShell
        })
    };

    private async Task GiveWorkAsync(int serverId, TaskExecutionStatus status, int count = 1)
    {
        for (var i = 0; i < count; i++)
            _db.Tasks.Add(new ServerTask { ServerId = serverId, Name = $"work-{i}", Command = "true", Status = status });
        await _db.SaveChangesAsync(Ct);
    }

    private static PipelineStageDefinition AnyStage(string name = "Unit tests") => new()
    {
        Name = name,
        Steps = [new PipelineStepDefinition { Name = "test", Type = "dotnet-test" }]
    };

    private static PipelineStageDefinition PinnedStage(string os) => new()
    {
        Name = "Build images",
        Os = os,
        OsReason = "docker buildx and setsid build the production images on the host",
        Steps = [new PipelineStepDefinition { Name = "build", Shell = "docker buildx build ." }]
    };

    private static PipelineStageDefinition ScannerStage() => new()
    {
        Name = "Scan source",
        Steps = [new PipelineStepDefinition { Name = "secrets", Type = "scanner", Scanner = "gitleaks" }]
    };

    private Task<ReadyStageServerResolution> ResolveAsync(PipelineStageDefinition stage) =>
        _selector.ResolveAsync(
            runId: 5000, stage.Name, stage, new Dictionary<string, string>(), OrganizationId,
            stageHasDeploy: false, affinityServerId: null, projectId: null, Ct);

    [Fact]
    public async Task AStageWithoutOs_GoesToTheWindowsAgent_WhenTheLinuxOneIsBusy()
    {
        await SeedAsync();
        await GiveWorkAsync(LinuxId, TaskExecutionStatus.Running);

        Assert.Equal(WindowsId, (await ResolveAsync(AnyStage())).Server?.Id);
    }

    [Fact]
    public async Task AStageWithoutOs_GoesToTheLinuxAgent_WhenTheWindowsOneIsBusy()
    {
        await SeedAsync();
        await GiveWorkAsync(WindowsId, TaskExecutionStatus.Running);

        Assert.Equal(LinuxId, (await ResolveAsync(AnyStage())).Server?.Id);
    }

    [Fact]
    public async Task AStageWithoutOs_GoesToTheOnlyOnlineAgent_WhicheverSystemItRuns()
    {
        await SeedAsync(linuxOnline: false);
        Assert.Equal(WindowsId, (await ResolveAsync(AnyStage())).Server?.Id);
    }

    [Fact]
    public async Task AnExplicitOsAny_IsTheSameAsNoOs()
    {
        await SeedAsync();
        await GiveWorkAsync(LinuxId, TaskExecutionStatus.Running);

        Assert.Equal(WindowsId, (await ResolveAsync(AnyStage() with { Os = "any" })).Server?.Id);
    }

    // Capabilities first, load second: the idle Windows agent reports no Docker, so the scanner stage goes to the busy
    // Linux agent, the only one that can run it.
    [Fact]
    public async Task AStageWithoutOs_ThatNeedsDocker_SkipsAFreeAgentWithoutDocker()
    {
        await SeedAsync(windowsDocker: false);
        await GiveWorkAsync(LinuxId, TaskExecutionStatus.Running, count: 3);

        Assert.Equal(LinuxId, (await ResolveAsync(ScannerStage())).Server?.Id);
    }

    [Fact]
    public async Task AStageWithoutOs_ThatNeedsDocker_GoesToTheFreeAgentWhenBothHaveDocker()
    {
        await SeedAsync();
        await GiveWorkAsync(LinuxId, TaskExecutionStatus.Running);

        Assert.Equal(WindowsId, (await ResolveAsync(ScannerStage())).Server?.Id);
    }

    [Fact]
    public async Task APinnedLinuxStage_StaysOnLinux_EvenWhenLinuxIsBusyAndWindowsIsFree()
    {
        await SeedAsync();
        await GiveWorkAsync(LinuxId, TaskExecutionStatus.Running, count: 4);

        Assert.Equal(LinuxId, (await ResolveAsync(PinnedStage("linux"))).Server?.Id);
    }

    [Fact]
    public async Task APinnedLinuxStage_WaitsForLinux_AndNeverFallsBackToWindows()
    {
        await SeedAsync(linuxOnline: false);

        var resolution = await ResolveAsync(PinnedStage("linux"));

        Assert.Null(resolution.Server);
        Assert.True(resolution.RunnerTemporarilyUnavailable);
    }

    [Fact]
    public async Task APinnedWindowsStage_GoesOnlyToWindows()
    {
        await SeedAsync();
        await GiveWorkAsync(WindowsId, TaskExecutionStatus.Running, count: 4);

        Assert.Equal(WindowsId, (await ResolveAsync(PinnedStage("windows"))).Server?.Id);
    }

    // A candidate launches its children in one pass: the first child's task is still waiting to be claimed when the
    // second child is placed. Counting only running tasks sent both to the lowest id; waiting work now counts.
    [Fact]
    public async Task WorkWaitingToBeClaimed_CountsAsWork()
    {
        await SeedAsync();
        await GiveWorkAsync(LinuxId, TaskExecutionStatus.Pending);
        Assert.Equal(WindowsId, (await ResolveAsync(AnyStage())).Server?.Id);

        await GiveWorkAsync(WindowsId, TaskExecutionStatus.Assigned, count: 2);
        Assert.Equal(LinuxId, (await ResolveAsync(AnyStage())).Server?.Id);
    }

    [Fact]
    public async Task TwoChildrenPlacedInOnePass_LandOnTwoAgents()
    {
        await SeedAsync();

        var quality = (await ResolveAsync(AnyStage("Quality checkout"))).Server!;
        await GiveWorkAsync(quality.Id, TaskExecutionStatus.Pending);
        var security = (await ResolveAsync(AnyStage("Security checkout"))).Server!;

        Assert.NotEqual(quality.Id, security.Id);
    }

    // Two idle runners: the one given work least recently comes first, so equal runners take turns rather than the
    // lowest id taking everything.
    [Fact]
    public async Task BetweenIdleRunners_TheOneGivenWorkLeastRecently_ComesFirst()
    {
        await SeedAsync();
        await GiveWorkAsync(WindowsId, TaskExecutionStatus.Success);
        await GiveWorkAsync(LinuxId, TaskExecutionStatus.Success);
        Assert.Equal(WindowsId, (await ResolveAsync(AnyStage())).Server?.Id);

        await GiveWorkAsync(WindowsId, TaskExecutionStatus.Success);
        Assert.Equal(LinuxId, (await ResolveAsync(AnyStage())).Server?.Id);
    }
}
