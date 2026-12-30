// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// PLAN-003 L51 (user order of 2026-12-11: "whatever agent is online, if it can run the task, it must"): a stage that
/// demands <c>shell.posix</c> is no longer pinned to Linux. The Windows agent takes it when it reports Git for Windows'
/// bash (<see cref="AgentCapabilities.PosixShell"/>), and then receives its shell steps as POSIX scripts for that bash
/// (<see cref="ExecutorType.PosixShell"/>), never a PowerShell rewrite; a Windows agent without that bash never takes it:
/// the stage goes to a runner that has one, waits for it, or is unmatched when none is configured. Real resolver,
/// selector and task builder over an in-memory database, with the fleet of the production installation: the Linux VPS
/// (server 5) and the Windows workstation WORKSTATION-01 (server 6).
/// </summary>
public sealed class PosixShellRunnerTests : IDisposable
{
    private const int OrganizationId = 3;
    private const int LinuxId = 5;
    private const int WindowsId = 6;
    private readonly AppDbContext _db;
    private readonly PipelineServerResolver _reader;
    private readonly PipelineDispatchServerResolver _resolver;
    private readonly PipelineReadyStageServerSelector _selector;

    public PosixShellRunnerTests()
    {
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options);
        _reader = new PipelineServerResolver(_db);
        _resolver = new PipelineDispatchServerResolver(_reader);
        _selector = new PipelineReadyStageServerSelector(_reader, _resolver, NullLogger.Instance);
    }

    public void Dispose() => _db.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task SeedAsync(bool linux, bool linuxOnline, bool windowsOnline, bool windowsGitBash, bool windowsDocker = true)
    {
        if (linux) _db.Servers.Add(Runner(LinuxId, "vps-linux", OsType.Linux, linuxOnline, posixShell: false, docker: true));
        _db.Servers.Add(Runner(WindowsId, "WORKSTATION-01", OsType.Windows, windowsOnline, windowsGitBash, windowsDocker));
        await _db.SaveChangesAsync(Ct);
    }

    // The Linux runner is seeded as an agent older than L51 (no shell.posix in its list): it still meets the demand.
    private static Server Runner(int id, string name, OsType os, bool online, bool posixShell, bool docker) => new()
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
        AgentCapabilitiesJson = JsonSerializer.Serialize(posixShell
            ? new[] { AgentCapabilities.PipelineBuild, AgentCapabilities.PosixShell }
            : new[] { AgentCapabilities.PipelineBuild })
    };

    private static PipelineStageDefinition PosixStage(PipelineIsolationDefinition? isolation = null) => new()
    {
        Name = "Remove bounded analysis material",
        Demands = [RunnerDemands.PosixShell],
        Isolation = isolation,
        Steps = [new PipelineStepDefinition { Name = "remove", WorkingDirectory = "$(WORKSPACE)", Shell = "rm -rf .analysis-image && echo done" }]
    };

    private Task<ReadyStageServerResolution> ResolveAsync(PipelineStageDefinition stage, int? affinity = null) =>
        _selector.ResolveAsync(
            runId: 4900, stage.Name, stage, new Dictionary<string, string>(), OrganizationId,
            stageHasDeploy: false, affinityServerId: affinity, projectId: null, Ct);

    [Fact]
    public async Task OnlyWindowsWithGitBashOnline_APosixStage_IsDispatchedToWindows()
    {
        await SeedAsync(linux: true, linuxOnline: false, windowsOnline: true, windowsGitBash: true);

        var resolution = await ResolveAsync(PosixStage());

        Assert.Equal(WindowsId, resolution.Server?.Id);
        Assert.Null(PipelineRunHelpers.CheckIsolationPolicy(PosixStage().Name, PosixStage(), resolution.Server!));
    }

    [Fact]
    public async Task OnlyWindowsWithoutGitBashOnline_APosixStage_WaitsForTheLinuxRunner()
    {
        await SeedAsync(linux: true, linuxOnline: false, windowsOnline: true, windowsGitBash: false);

        var resolution = await ResolveAsync(PosixStage());

        Assert.Null(resolution.Server);
        Assert.True(resolution.RunnerTemporarilyUnavailable);
    }

    [Fact]
    public async Task NoRunnerWithABash_APosixStage_IsUnmatchedWithTheDemandInTheReason()
    {
        await SeedAsync(linux: false, linuxOnline: false, windowsOnline: true, windowsGitBash: false);

        var resolution = await ResolveAsync(PosixStage());

        Assert.Null(resolution.Server);
        Assert.False(resolution.RunnerTemporarilyUnavailable);
        Assert.Contains("demands 'shell.posix'", resolution.Reason, StringComparison.Ordinal);
    }

    // The organization fallback picks the least busy runner first: the idle Windows agent without Git's bash. The POSIX
    // stage then moves to the busy Linux runner, which can run it.
    [Fact]
    public async Task TheLeastBusyRunnerHasNoBash_APosixStage_GoesToTheRunnerThatHasOne()
    {
        await SeedAsync(linux: true, linuxOnline: true, windowsOnline: true, windowsGitBash: false);
        _db.Tasks.Add(new ServerTask { ServerId = LinuxId, Name = "busy", Command = "sleep 60", Status = TaskExecutionStatus.Running });
        await _db.SaveChangesAsync(Ct);
        Assert.Equal(WindowsId, (await ResolveAsync(new PipelineStageDefinition { Name = "Any", Steps = PosixStage().Steps })).Server?.Id);

        var resolution = await ResolveAsync(PosixStage());

        Assert.Equal(LinuxId, resolution.Server?.Id);
    }

    [Fact]
    public async Task AWindowsRunnerWithoutGitBash_IsRefusedBeforeAnyTask_AContainerStageIsNot()
    {
        await SeedAsync(linux: false, linuxOnline: false, windowsOnline: true, windowsGitBash: false);
        var windows = await _db.Servers.SingleAsync(server => server.Id == WindowsId, Ct);

        var refusal = PipelineRunHelpers.CheckIsolationPolicy(PosixStage().Name, PosixStage(), windows);
        var container = PosixStage(new PipelineIsolationDefinition { Mode = "container", Image = "alpine:3.20" });

        Assert.NotNull(refusal);
        Assert.Contains("demands 'shell.posix'", refusal, StringComparison.Ordinal);
        Assert.Contains("WORKSTATION-01", refusal, StringComparison.Ordinal);
        Assert.DoesNotContain("shell.posix", PipelineRunHelpers.CheckIsolationPolicy(container.Name, container, windows) ?? string.Empty, StringComparison.Ordinal);
    }

    private const string SecurityShapedPipeline = """
        name: security
        stages:
          - name: Checkout
            steps:
              - name: checkout
                checkout: true
          - name: Scan source
            depends_on: [Checkout]
            steps:
              - name: secrets
                type: scanner
                scanner: gitleaks
          - name: Remove bounded analysis material
            demands: [shell.posix]
            depends_on: [Scan source]
            steps:
              - name: remove
                shell: rm -rf .analysis-image
        """;

    // The clone (System:Prepare) is placed with the first stage widened to the needs of the stages that follow the
    // workspace: here Docker and a bash. Only the Windows agent online, with both: the whole run goes to Windows.
    [Fact]
    public async Task AnOsLessPipelineWithAPosixStage_IsClonedOnTheWindowsAgent_WhenItHasGitBashAndDocker()
    {
        await SeedAsync(linux: true, linuxOnline: false, windowsOnline: true, windowsGitBash: true, windowsDocker: true);

        var server = await ResolveWorkspaceAsync(SecurityShapedPipeline);

        Assert.Equal(WindowsId, server?.Id);
    }

    [Fact]
    public async Task AnOsLessPipelineWithAPosixStage_IsNotClonedOnAWindowsAgentWithoutGitBash_ItWaitsForLinux()
    {
        await SeedAsync(linux: true, linuxOnline: false, windowsOnline: true, windowsGitBash: false, windowsDocker: true);

        var server = await ResolveWorkspaceAsync(SecurityShapedPipeline);

        Assert.Null(server);
    }

    private Task<Server?> ResolveWorkspaceAsync(string yaml)
    {
        var workspace = PipelineWorkspaceRunnerStage.For(
            YamlParsingHelper.Deserializer.Deserialize<PipelineYamlDefinition>(yaml), new Dictionary<string, string>())!;
        return _resolver.ResolveServerForTargetAsync(
            workspace, new Dictionary<string, string>(), OrganizationId, deploymentStage: false, projectId: null, Ct);
    }

    [Fact]
    public async Task OnTheWindowsAgentWithGitBash_APosixStepIsSentAsAPosixScript_ForGitBash()
    {
        await SeedAsync(linux: false, linuxOnline: false, windowsOnline: true, windowsGitBash: true);
        var windows = await _db.Servers.SingleAsync(server => server.Id == WindowsId, Ct);

        var task = BuildShellTask(PosixStage(), windows);

        Assert.Equal(ExecutorType.PosixShell, task.Executor);
        Assert.StartsWith("set -e", task.Command, StringComparison.Ordinal);
        Assert.Contains("cd \"C:\\w\\1\\s\"", task.Command, StringComparison.Ordinal);
        Assert.Contains("rm -rf .analysis-image && echo done", task.Command, StringComparison.Ordinal);
        Assert.DoesNotContain("$ErrorActionPreference", task.Command, StringComparison.Ordinal);
        Assert.DoesNotContain("$LASTEXITCODE", task.Command, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AStageWithoutTheDemand_KeepsItsPowerShellStepsOnWindows_AndALinuxRunnerKeepsItsShellExecutor()
    {
        await SeedAsync(linux: true, linuxOnline: true, windowsOnline: true, windowsGitBash: true);
        var windows = await _db.Servers.SingleAsync(server => server.Id == WindowsId, Ct);
        var linux = await _db.Servers.SingleAsync(server => server.Id == LinuxId, Ct);

        var powershell = BuildShellTask(PosixStage() with { Demands = [] }, windows);
        var onLinux = BuildShellTask(PosixStage(), linux);

        Assert.Equal(ExecutorType.Shell, powershell.Executor);
        Assert.Contains("$ErrorActionPreference", powershell.Command, StringComparison.Ordinal);
        Assert.Equal(ExecutorType.Shell, onLinux.Executor);
        Assert.StartsWith("set -e", onLinux.Command, StringComparison.Ordinal);
    }

    private static ServerTask BuildShellTask(PipelineStageDefinition stage, Server server)
    {
        var tracked = new List<ServerTask>();
        var repository = Substitute.For<IPipelineRepository>();
        repository.When(repo => repo.TrackTask(Arg.Any<ServerTask>())).Do(call => tracked.Add(call.Arg<ServerTask>()));
        var encryption = Substitute.For<IEncryptionService>();
        encryption.EncryptValue(Arg.Any<string>()).Returns(call => call.Arg<string>());
        var builder = new PipelineStepTaskBuilder(repository, encryption, NullLogger<PipelineStepTaskBuilder>.Instance);
        var workspace = OsTypeHelper.IsWindows(server.OsType, server.OsDescription) ? @"C:\w\1\s" : "/var/lib/aetheus-agent/w/1/s";

        builder.CreateCommandTask(
            runId: 4900, server, new PipelineStepRun { Id = 1, StageName = stage.Name, StepName = "remove" },
            stage.Steps[0], new Dictionary<string, string> { ["WORKSPACE"] = workspace }, stage,
            stageIsContainer: false, secretKeys: []);

        return Assert.Single(tracked);
    }
}
