// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using Aetheus.Back.Components.Audit;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Components.Servers;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// O-31b (follow-up of O-31): when several runners can take a stage, a fresh choice leaves the runner whose reboot window
/// falls within the run for another eligible runner out of any window, instead of handing it a stage the reboot kills.
/// Real selector, resolver, window reader and duration source over an in-memory database, with the production fleet: the
/// Linux VPS (server 5, rebooted by Aetheus at 02:05 Paris, 01:05 UTC in December) and the Windows workstation (server 6).
/// </summary>
public sealed class PipelineRebootWindowPlacementTests : IDisposable
{
    private const int OrganizationId = 3;
    private const int LinuxId = 5;
    private const int WindowsId = 6;
    private const int ProjectId = 40;
    private const int RunId = 5000;

    // Monday 2026-12-14 00:30 UTC (01:30 Paris): the VPS reboots in 35 minutes, inside a run of the default 60 minutes.
    private static readonly DateTimeOffset BeforeReboot = new(2026, 12, 14, 0, 30, 0, TimeSpan.Zero);

    // Sunday 2026-12-13 20:00 UTC: the next reboot is five hours away, past any run of the default length.
    private static readonly DateTimeOffset Evening = new(2026, 12, 13, 20, 0, 0, TimeSpan.Zero);

    private readonly AppDbContext _db;
    // The earliest moment of the tests: each one moves the clock forward to its own (a fake clock never goes back).
    private readonly FakeTimeProvider _clock = new(Evening);
    private readonly PipelineServerResolver _reader;
    private readonly PipelineReadyStageServerSelector _selector;

    public PipelineRebootWindowPlacementTests()
    {
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options);
        _reader = new PipelineServerResolver(_db);
        _selector = new PipelineReadyStageServerSelector(
            _reader, new PipelineDispatchServerResolver(_reader), NullLogger.Instance, Placement());
    }

    public void Dispose() => _db.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private PipelineRebootWindowPlacement Placement(IPipelineRunnerTargetReader? targets = null) => new(
        targets ?? _reader,
        new ServerRebootWindowReader(new ServerRebootRepository(_db), _clock),
        new PipelineScheduleRepository(_db),
        _clock,
        NullLogger<PipelineRebootWindowPlacement>.Instance);

    private async Task SeedFleetAsync(bool windowsOnline = true, DateTimeOffset? now = null)
    {
        _clock.SetUtcNow(now ?? BeforeReboot);
        _db.Servers.Add(Runner(LinuxId, "build-host-01.example", OsType.Linux, online: true));
        _db.Servers.Add(Runner(WindowsId, "WORKSTATION-01", OsType.Windows, windowsOnline));
        _db.ServerRebootSchedules.Add(new ServerRebootSchedule
        {
            ServerId = LinuxId,
            Enabled = true,
            Hour = 2,
            Minute = 5,
            TimeZoneId = "Europe/Paris",
            UpdatedBy = "admin"
        });
        await _db.SaveChangesAsync(Ct);
        // The Windows runner has more work in hand: the usual fair choice is the VPS.
        _db.Tasks.Add(new ServerTask { ServerId = WindowsId, Name = "work", Command = "true", Status = TaskExecutionStatus.Running });
        await _db.SaveChangesAsync(Ct);
    }

    private static Server Runner(int id, string name, OsType os, bool online) => new()
    {
        Id = id,
        Name = name,
        Hostname = name,
        OrganizationId = OrganizationId,
        Status = online ? ServerStatus.Online : ServerStatus.Offline,
        OsType = os,
        PipelineRunnerEnabled = true,
        DockerAvailable = true,
        Tags = "[]",
        AgentProtocolVersion = AgentProtocol.CurrentVersion,
        AgentCapabilitiesJson = JsonSerializer.Serialize(new[] { AgentCapabilities.PipelineBuild, AgentCapabilities.PosixShell })
    };

    private async Task SeedImportedRunAsync(params int[] linkedServerIds)
    {
        _db.Projects.Add(new Project { Id = ProjectId, Name = "oe1", OrganizationId = OrganizationId });
        _db.Pipelines.Add(new Pipeline { Id = 70, Name = "oe1-ci", ProjectId = ProjectId, YamlDefinition = "name: oe1-ci", ExternalImportCommit = new string('a', 40) });
        _db.PipelineRuns.Add(new PipelineRun { Id = RunId, PipelineId = 70, Status = PipelineStatus.Running });
        var link = 1;
        foreach (var serverId in linkedServerIds)
            _db.ProjectServers.Add(new ProjectServer { Id = link++, ProjectId = ProjectId, ServerId = serverId });
        await _db.SaveChangesAsync(Ct);
    }

    private static PipelineStageDefinition AnyStage() => new()
    {
        Name = "Unit tests",
        Steps = [new PipelineStepDefinition { Name = "test", Type = "dotnet-test" }]
    };

    private Task<ReadyStageServerResolution> ResolveAsync(int? affinityServerId = null, int? projectId = null) =>
        _selector.ResolveAsync(
            RunId, "Unit tests", AnyStage(), new Dictionary<string, string>(), OrganizationId,
            stageHasDeploy: false, affinityServerId, projectId, Ct);

    [Fact]
    public async Task AStage_LeavesTheRunnerWhoseRebootFallsWithinTheRun_ForAnEligibleRunnerOutOfAnyWindow()
    {
        await SeedFleetAsync();

        Assert.Equal(WindowsId, (await ResolveAsync()).Server?.Id);
    }

    // D21-28: a reboot postponed for what runs on its server may take hours to leave, and takes no new stage meanwhile.
    [Theory]
    [InlineData(RebootScheduleOutcome.Postponed, WindowsId)]
    [InlineData(RebootScheduleOutcome.Skipped, LinuxId)]
    public async Task ThreeHoursAfterItsTime_APostponedRebootStillSendsTheStageElsewhere_ASettledOneDoesNot(
        RebootScheduleOutcome outcome, int expected)
    {
        await SeedFleetAsync(now: BeforeReboot);
        var schedule = await _db.ServerRebootSchedules.SingleAsync(Ct);
        schedule.LastOutcome = outcome;
        schedule.LastOccurrenceUtc = new DateTime(2026, 12, 14, 1, 5, 0, DateTimeKind.Utc);
        await _db.SaveChangesAsync(Ct);
        _clock.SetUtcNow(new DateTimeOffset(2026, 12, 14, 4, 5, 0, TimeSpan.Zero));

        Assert.Equal(expected, (await ResolveAsync()).Server?.Id);
    }

    [Fact]
    public async Task WithoutAWindowWithinTheRun_TheFairChoiceStays()
    {
        await SeedFleetAsync(now: Evening);

        Assert.Equal(LinuxId, (await ResolveAsync()).Server?.Id);
    }

    [Fact]
    public async Task WithNoEligibleRunnerOutOfAWindow_TheFirstChoiceStays_NoRunIsHeldHere()
    {
        await SeedFleetAsync(windowsOnline: false);

        var resolution = await ResolveAsync();

        Assert.Equal(LinuxId, resolution.Server?.Id);
        Assert.False(resolution.RunnerTemporarilyUnavailable);
    }

    [Fact]
    public async Task AStageThatFollowsTheRunsWorkspace_StaysOnItsAffinityRunner()
    {
        await SeedFleetAsync();

        Assert.Equal(LinuxId, (await ResolveAsync(affinityServerId: LinuxId)).Server?.Id);
    }

    [Fact]
    public async Task ImportedPipeline_NeverLeavesForARunnerNotLinkedToItsProject()
    {
        await SeedFleetAsync();
        await SeedImportedRunAsync(LinuxId);

        Assert.Equal(LinuxId, (await ResolveAsync(projectId: ProjectId)).Server?.Id);
    }

    [Fact]
    public async Task ImportedPipeline_LeavesTheRunnerInAWindow_ForAnotherRunnerLinkedToItsProject()
    {
        await SeedFleetAsync();
        await SeedImportedRunAsync(LinuxId, WindowsId);

        Assert.Equal(WindowsId, (await ResolveAsync(projectId: ProjectId)).Server?.Id);
    }

    [Fact]
    public async Task TheRunsExpectedDuration_DecidesWhetherAWindowIsNear()
    {
        // 23:00 UTC: the reboot is 2h05 away. A pipeline whose last success took 3 hours would be cut by it.
        await SeedFleetAsync(now: new DateTimeOffset(2026, 12, 13, 23, 0, 0, TimeSpan.Zero));
        _db.Pipelines.Add(new Pipeline { Id = 71, Name = "aetheus-nightly", YamlDefinition = "name: aetheus-nightly" });
        var started = new DateTime(2026, 12, 12, 23, 0, 0, DateTimeKind.Utc);
        _db.PipelineRuns.Add(new PipelineRun
        {
            PipelineId = 71,
            Status = PipelineStatus.Success,
            StartedAt = started,
            CompletedAt = started.AddHours(3),
            StepRuns = [new PipelineStepRun { StageName = "build", StepName = "all", Status = TaskExecutionStatus.Success, StartedAt = started, CompletedAt = started.AddHours(3) }]
        });
        await _db.SaveChangesAsync(Ct);
        var vps = await _db.Servers.SingleAsync(server => server.Id == LinuxId, Ct);
        var needs = new RunnerPlacementNeeds(OsType.Unknown, DeploymentStage: false, RequireDocker: false, RequirePosixShell: false);

        var longRun = await Placement().AvoidRebootWindowAsync(vps, [LinuxId, WindowsId], needs, RunExpectedDuration.Of(71), Ct);
        var defaultRun = await Placement().AvoidRebootWindowAsync(vps, [LinuxId, WindowsId], needs, RunExpectedDuration.Of(null), Ct);

        Assert.Equal(WindowsId, longRun.Id);
        Assert.Equal(LinuxId, defaultRun.Id);
    }

    private static readonly RunnerPlacementNeeds PlainStage = new(OsType.Unknown, DeploymentStage: false, RequireDocker: false, RequirePosixShell: false);

    // O-31b: a runner with a containers-only policy takes only a container-isolated stage; it is never the replacement of
    // a stage the placement would then refuse on it (PipelineRunHelpers.CheckIsolationPolicy).
    [Fact]
    public async Task AContainersOnlyRunner_ReplacesOnlyAContainerIsolatedStage()
    {
        await SeedFleetAsync();
        var pc = await _db.Servers.SingleAsync(server => server.Id == WindowsId, Ct);
        pc.RequireContainerIsolation = true;
        await _db.SaveChangesAsync(Ct);
        var vps = await _db.Servers.SingleAsync(server => server.Id == LinuxId, Ct);

        var plain = await Placement().AvoidRebootWindowAsync(vps, [LinuxId, WindowsId], PlainStage, RunExpectedDuration.Of(null), Ct);
        var contained = await Placement().AvoidRebootWindowAsync(
            vps, [LinuxId, WindowsId], PlainStage with { RequireDocker = true, ContainerIsolated = true }, RunExpectedDuration.Of(null), Ct);

        Assert.Equal(LinuxId, plain.Id);
        Assert.Equal(WindowsId, contained.Id);
    }

    // O-31b: a schedule left on a Windows server does not make it a runner in a window (Aetheus reboots Linux hosts only).
    [Fact]
    public async Task AScheduleLeftOnTheWindowsRunner_DoesNotKeepTheStageOffIt()
    {
        await SeedFleetAsync();
        _db.ServerRebootSchedules.Add(new ServerRebootSchedule
        {
            ServerId = WindowsId,
            Enabled = true,
            Hour = 2,
            Minute = 5,
            TimeZoneId = "Europe/Paris",
            UpdatedBy = "admin"
        });
        await _db.SaveChangesAsync(Ct);

        Assert.Equal(WindowsId, (await ResolveAsync()).Server?.Id);
    }

    // O-31b: the expected duration (and the run's pipeline behind it) is read only when the chosen runner may be rebooted,
    // and once per run however many stages are placed.
    [Fact]
    public async Task TheRunsDuration_IsReadOnlyForARunnerThatMayReboot_AndOnce()
    {
        await SeedFleetAsync();
        var reads = 0;
        var duration = new RunExpectedDuration(_ =>
        {
            reads++;
            return Task.FromResult<int?>(null);
        });
        var vps = await _db.Servers.SingleAsync(server => server.Id == LinuxId, Ct);
        var pc = await _db.Servers.SingleAsync(server => server.Id == WindowsId, Ct);

        Assert.Equal(WindowsId, (await Placement().AvoidRebootWindowAsync(pc, [LinuxId, WindowsId], PlainStage, duration, Ct)).Id);
        Assert.Equal(0, reads);
        Assert.Equal(WindowsId, (await Placement().AvoidRebootWindowAsync(vps, [LinuxId, WindowsId], PlainStage, duration, Ct)).Id);
        Assert.Equal(WindowsId, (await Placement().AvoidRebootWindowAsync(vps, [LinuxId, WindowsId], PlainStage, duration, Ct)).Id);
        Assert.Equal(1, reads);
    }

    [Fact]
    public async Task TheWorkspaceRunnerOfANewRun_LeavesTheRunnerInAWindow()
    {
        await SeedFleetAsync();
        var vps = await _db.Servers.SingleAsync(server => server.Id == LinuxId, Ct);
        var repo = Substitute.For<IPipelineRepository>();
        var resolver = Substitute.For<IPipelineDispatchServerResolver>();
        resolver.ResolveEffectiveStageTarget(Arg.Any<PipelineStageDefinition>(), Arg.Any<IReadOnlyDictionary<string, string>>())
            .Returns(call => call.Arg<PipelineStageDefinition>());
        resolver.ResolveServerForTargetAsync(
                Arg.Any<PipelineStageDefinition>(), Arg.Any<IReadOnlyDictionary<string, string>>(), OrganizationId, false,
                Arg.Any<int?>(), Arg.Any<CancellationToken>())
            .Returns(vps);
        repo.FindCandidateTargetServerIdsAsync(
                Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), OsType.Unknown, OrganizationId, false, null, Arg.Any<CancellationToken>())
            .Returns([LinuxId, WindowsId]);
        var factory = new PipelineSystemTaskFactory(
            repo, resolver, Substitute.For<IPipelineRunFinalizer>(),
            Substitute.For<IPipelineRunDefinitionParser>(), Substitute.For<IPipelineVariableResolver>(),
            Substitute.For<ISecretMaskingService>(), Substitute.For<IAuditService>(), Substitute.For<IEncryptionService>(),
            new ConfigurationBuilder().Build(), _clock, NullLogger<PipelineSystemTaskFactory>.Instance,
            rebootPlacement: Placement());
        List<PipelineStepRun> steps = [new() { Id = 1, StageName = PipelineRunHelpers.SystemPrepareStage, StepName = "Clone Repository", IsSystem = true }];
        var definition = new PipelineYamlDefinition { Stages = [AnyStage()] };
        var run = new PipelineRun { Id = RunId, PipelineId = 71, Pipeline = new Pipeline { Id = 71, Name = "CI" } };

        var dispatched = await factory.CreateSystemTasksAsync(
            RunId, steps, [], [], definition, OrganizationId, projectId: null, completedStages: [], Ct,
            run, new KnownRunAffinity(null));

        Assert.True(dispatched);
        Assert.Equal(WindowsId, steps.Single().ServerId);
    }
}
