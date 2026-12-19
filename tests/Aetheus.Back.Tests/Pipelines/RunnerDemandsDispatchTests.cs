// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// PLAN-003 (user order of 2026-12-11: "whatever agent is online, if it can run the task, it must"): a stage that asks
/// for no OS goes to any online pipeline runner, the Windows one included; a stage that asks for Linux (by <c>os</c> or
/// by a <c>shell.posix</c> demand) waits while only Windows is online; a <c>docker</c> demand picks the runner that
/// reports Docker and is refused before dispatch when none does. Real resolver and selector over an in-memory database,
/// the fleet of the production installation: a Linux VPS and a Windows workstation.
/// </summary>
public sealed class RunnerDemandsDispatchTests : IDisposable
{
    private const int OrganizationId = 3;
    private const int LinuxId = 5;
    private const int WindowsId = 6;
    private readonly AppDbContext _db;
    private readonly PipelineServerResolver _reader;
    private readonly PipelineDispatchServerResolver _resolver;
    private readonly PipelineReadyStageServerSelector _selector;

    public RunnerDemandsDispatchTests()
    {
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options);
        _reader = new PipelineServerResolver(_db);
        _resolver = new PipelineDispatchServerResolver(_reader);
        _selector = new PipelineReadyStageServerSelector(_reader, _resolver, NullLogger.Instance);
    }

    public void Dispose() => _db.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task SeedFleetAsync(bool linuxOnline, bool windowsOnline, bool linuxDocker = true, bool windowsDocker = false)
    {
        _db.Servers.Add(Runner(LinuxId, "vps-linux", OsType.Linux, linuxOnline, linuxDocker));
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
        AgentCapabilitiesJson = $"[\"{AgentCapabilities.PipelineBuild}\"]"
    };

    private static PipelineStageDefinition Stage(string? os = null, params string[] demands) => new()
    {
        Name = "Unit tests",
        Os = os,
        Demands = [.. demands],
        Steps = [new PipelineStepDefinition { Name = "test", Type = "dotnet-test", TestProject = "tests/A.Tests" }]
    };

    private Task<ReadyStageServerResolution> ResolveAsync(PipelineStageDefinition stage, int? affinity = null) =>
        _selector.ResolveAsync(
            runId: 4852, stage.Name, stage, new Dictionary<string, string>(), OrganizationId,
            stageHasDeploy: false, affinityServerId: affinity, projectId: null, Ct);

    [Fact]
    public async Task OnlyWindowsOnline_StageWithoutOs_IsDispatchedToWindows()
    {
        await SeedFleetAsync(linuxOnline: false, windowsOnline: true);

        var resolution = await ResolveAsync(Stage());

        Assert.Equal(WindowsId, resolution.Server?.Id);
        Assert.False(resolution.RunnerTemporarilyUnavailable);
        Assert.Null(resolution.Reason);
    }

    [Fact]
    public async Task OnlyWindowsOnline_StageWithOsAny_IsDispatchedToWindows()
    {
        await SeedFleetAsync(linuxOnline: false, windowsOnline: true);

        Assert.Equal(WindowsId, (await ResolveAsync(Stage(os: "any"))).Server?.Id);
    }

    [Fact]
    public async Task OnlyWindowsOnline_LinuxStage_WaitsAndIsNotDispatched()
    {
        await SeedFleetAsync(linuxOnline: false, windowsOnline: true);

        var resolution = await ResolveAsync(Stage(os: "linux"));

        Assert.Null(resolution.Server);
        Assert.True(resolution.RunnerTemporarilyUnavailable);
        Assert.Null(resolution.Reason);
    }

    [Fact]
    public async Task OnlyWindowsOnline_PosixShellDemand_WaitsForTheLinuxRunner()
    {
        await SeedFleetAsync(linuxOnline: false, windowsOnline: true);

        var resolution = await ResolveAsync(Stage(null, RunnerDemands.PosixShell));

        Assert.Null(resolution.Server);
        Assert.True(resolution.RunnerTemporarilyUnavailable);
    }

    [Fact]
    public async Task BothOnline_PowerShellDemand_GoesToWindows_EvenFromALinuxAffinity()
    {
        await SeedFleetAsync(linuxOnline: true, windowsOnline: true);

        Assert.Equal(WindowsId, (await ResolveAsync(Stage(null, RunnerDemands.PowerShell), affinity: LinuxId)).Server?.Id);
    }

    [Fact]
    public async Task BothOnline_StageWithoutOs_KeepsTheRunsAffinityRunner()
    {
        await SeedFleetAsync(linuxOnline: true, windowsOnline: true);

        Assert.Equal(LinuxId, (await ResolveAsync(Stage(), affinity: LinuxId)).Server?.Id);
        Assert.Equal(WindowsId, (await ResolveAsync(Stage(), affinity: WindowsId)).Server?.Id);
    }

    [Fact]
    public async Task BothOnline_DockerDemand_GoesToTheRunnerThatReportsDocker()
    {
        await SeedFleetAsync(linuxOnline: true, windowsOnline: true, linuxDocker: true, windowsDocker: false);

        var resolution = await ResolveAsync(Stage(null, RunnerDemands.Docker), affinity: WindowsId);

        Assert.Equal(LinuxId, resolution.Server?.Id);
        Assert.Null(PipelineRunHelpers.CheckIsolationPolicy("Unit tests", Stage(null, RunnerDemands.Docker), resolution.Server!));
    }

    [Fact]
    public async Task OnlyWindowsWithoutDockerOnline_DockerDemand_IsRefusedBeforeAnyTask()
    {
        await SeedFleetAsync(linuxOnline: false, windowsOnline: true, linuxDocker: false, windowsDocker: false);
        var stage = Stage(null, RunnerDemands.Docker);

        var resolution = await ResolveAsync(stage);
        var refusal = PipelineRunHelpers.CheckIsolationPolicy(stage.Name, stage, resolution.Server!);

        Assert.NotNull(refusal);
        Assert.Contains("demands 'docker'", refusal, StringComparison.Ordinal);
        Assert.Contains("DESKTOP-G3DN2PK", refusal, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NoRunnerOfTheDemandedSystem_IsUnmatchedWithTheDemandInTheReason()
    {
        _db.Servers.Add(Runner(WindowsId, "DESKTOP-G3DN2PK", OsType.Windows, online: true, docker: false));
        await _db.SaveChangesAsync(Ct);

        var resolution = await ResolveAsync(Stage(null, RunnerDemands.PosixShell));

        Assert.Null(resolution.Server);
        Assert.False(resolution.RunnerTemporarilyUnavailable);
        Assert.Contains("demands 'shell.posix'", resolution.Reason, StringComparison.Ordinal);
    }

    // Review L46: affinity on the Linux runner, which went offline, and Windows online: a stage that asks no OS
    // waits for its workspace runner, it does not move to Windows without the checkout.
    [Fact]
    public async Task AffinityLinuxOffline_WindowsOnline_StageWithoutOs_WaitsForTheWorkspaceRunner()
    {
        await SeedFleetAsync(linuxOnline: false, windowsOnline: true);

        var resolution = await ResolveAsync(Stage(), affinity: LinuxId);

        Assert.Null(resolution.Server);
        Assert.True(resolution.RunnerTemporarilyUnavailable);
    }

    private const string LinuxPipelineWithARelaxedStage = """
        name: ci
        stages:
          - name: Checkout
            os: linux
            steps:
              - name: checkout
                checkout: true
          - name: Unit tests
            depends_on: [Checkout]
            steps:
              - name: test
                type: dotnet-test
                test_project: tests/A.Tests
        """;

    // Review L46: with no affinity to hold it (a runner that lost its role, a fresh pass), the OS-less stage of a
    // Linux pipeline is placed on the workspace's OS, not on the only runner online.
    [Fact]
    public async Task NoAffinity_OnlyWindowsOnline_TheOsLessStageOfALinuxPipeline_WaitsForLinux()
    {
        await SeedFleetAsync(linuxOnline: false, windowsOnline: true);
        var stages = YamlParsingHelper.FlattenJobs(YamlParsingHelper.Deserializer.Deserialize<PipelineYamlDefinition>(LinuxPipelineWithARelaxedStage));

        var resolution = await ResolveAsync(PipelineWorkspaceRunnerStage.Placed(stages, stages[1]));

        Assert.Null(resolution.Server);
        Assert.True(resolution.RunnerTemporarilyUnavailable);
    }

    // Review L46: a launch is authorized against the runners its stages can reach. The relaxed stage of a Linux
    // pipeline never leaves the Linux workspace runner, so the Windows runner is not in the set, and an owner without
    // rights on it is not refused.
    [Fact]
    public async Task TheLaunch_OfALinuxPipelineWithARelaxedStage_IsAuthorizedOnTheLinuxRunnerOnly()
    {
        await SeedFleetAsync(linuxOnline: true, windowsOnline: true);

        var ids = await CandidateTargetsAsync(LinuxPipelineWithARelaxedStage);

        Assert.Equal([LinuxId], ids.Order());
    }

    [Fact]
    public async Task TheLaunch_OfAPipelineThatAsksNoOs_IsAuthorizedOnEveryRunner()
    {
        await SeedFleetAsync(linuxOnline: true, windowsOnline: true);

        var ids = await CandidateTargetsAsync(LinuxPipelineWithARelaxedStage.Replace("os: linux", "os: any", StringComparison.Ordinal));

        Assert.Equal([LinuxId, WindowsId], ids.Order());
    }

    private Task<IReadOnlyCollection<int>> CandidateTargetsAsync(string yaml)
    {
        var repo = Substitute.For<IPipelineRepository>();
        repo.FindCandidateTargetServerIdsAsync(
                Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<OsType>(),
                Arg.Any<int?>(), Arg.Any<bool>(), Arg.Any<int?>(), Arg.Any<CancellationToken>())
            .Returns(call => _reader.FindCandidateTargetServerIdsAsync(
                call.ArgAt<string?>(0), call.ArgAt<string?>(1), call.ArgAt<string?>(2), call.ArgAt<OsType>(3),
                call.ArgAt<int?>(4), call.ArgAt<bool>(5), call.ArgAt<int?>(6), Ct));
        var sut = new PipelineRunParameterResolver(repo, new PipelineTemplateResolver(repo), new PipelineDispatchServerResolver(repo));
        return sut.ResolveCandidateTargetServerIdsAsync(
            YamlParsingHelper.Deserializer.Deserialize<PipelineYamlDefinition>(yaml), OrganizationId, projectId: null, Ct);
    }
}
