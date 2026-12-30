// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using Aetheus.Back.Components.Audit;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Components.Servers;
using Aetheus.Back.Components.Shared;
using Aetheus.Back.Components.Tasks;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Aetheus.Shared.Components.Servers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// O-31 (option B of 2026-12-13): the reboot-window guard over the real window reader and server repository (an in-memory
/// database, a fake clock). The VPS reboots at 02:05 Paris, 01:05 UTC in December; a window lasts 15 minutes.
/// </summary>
public sealed class PipelineRebootWindowGuardTests : IDisposable
{
    // Sunday 2026-12-13, 23:00 UTC: the next 02:05 Paris is 2026-12-14 01:05 UTC.
    private static readonly DateTimeOffset Now = new(2026, 12, 13, 23, 0, 0, TimeSpan.Zero);
    private static readonly DateTime Reboot = new(2026, 12, 14, 1, 5, 0, DateTimeKind.Utc);
    private const int PipelineId = 7;

    // A reboot the machine decides by itself at 02:05 Paris (a host cron): since D21-28 the only kind that holds a launch.
    private const string Nightly = "5 2 * * *";

    private readonly AppDbContext _db;
    private readonly FakeTimeProvider _clock = new(Now);
    private readonly PipelineRebootWindowGuard _guard;

    public PipelineRebootWindowGuardTests()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        _db = new AppDbContext(options);
        _guard = new PipelineRebootWindowGuard(
            new ServerRebootWindowReader(new ServerRebootRepository(_db), _clock), new PipelineScheduleRepository(_db),
            new PipelineServerResolver(_db));
    }

    public void Dispose() => _db.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // The real duration source of the planner: the execution time of the pipeline's latest successful run, from its steps.
    private async Task SeedLastSuccessAsync(int minutes)
    {
        if (!await _db.Pipelines.AnyAsync(pipeline => pipeline.Id == PipelineId, Ct))
            _db.Pipelines.Add(new Pipeline { Id = PipelineId, Name = "aetheus-nightly", YamlDefinition = "name: aetheus-nightly" });
        var started = Now.UtcDateTime.AddDays(-1).AddMinutes(_db.PipelineRuns.Count());
        var run = new PipelineRun
        {
            PipelineId = PipelineId,
            Status = PipelineStatus.Success,
            StartedAt = started,
            CompletedAt = started.AddMinutes(minutes),
            StepRuns = [new PipelineStepRun { StageName = "build", StepName = "all", Status = TaskExecutionStatus.Success, StartedAt = started, CompletedAt = started.AddMinutes(minutes) }]
        };
        _db.PipelineRuns.Add(run);
        await _db.SaveChangesAsync(Ct);
        _db.ChangeTracker.Clear();
    }

    // A stage with no particular need: any runner that can take work now may take it.
    private static readonly RunnerPlacementNeeds AnyStage = new(OsType.Unknown, DeploymentStage: false, RequireDocker: false, RequirePosixShell: false);

    private static PipelineRunnerCandidateSet Set(params int[] servers) => new(servers, AnyStage);

    private static PipelineRunnerCandidateSet Set(IReadOnlyCollection<int> servers) => new(servers, AnyStage);

    // By default an online pipeline runner whose agent can take a build now (RunnerLoadOrdering.WhereAvailableFor).
    private async Task<int> SeedServerAsync(
        string name, bool aetheusReboot = false, string? machineCron = null, bool runner = true, Action<Server>? shape = null)
    {
        var server = new Server
        {
            Name = name,
            Hostname = name,
            OrganizationId = 1,
            Status = ServerStatus.Online,
            PipelineRunnerEnabled = runner,
            AgentProtocolVersion = AgentProtocol.CurrentVersion,
            AgentCapabilitiesJson = JsonSerializer.Serialize(new[] { AgentCapabilities.PipelineBuild }),
            MachineRebootJson = machineCron is null ? null : JsonSerializer.Serialize(new MachineRebootDataDto
            {
                Collected = true,
                Entries = [.. machineCron.Split('|').Select(cron => new MachineRebootEntryDto { Source = MachineRebootSource.Cron, CronExpression = cron, TimeZoneId = "Europe/Paris", Detail = "/etc/crontab" })]
            })
        };
        shape?.Invoke(server);
        _db.Servers.Add(server);
        await _db.SaveChangesAsync(Ct);
        if (aetheusReboot)
        {
            await new ServerRebootScheduleService(new ServerRebootRepository(_db), Substitute.For<IAuditService>(), _clock).SaveAsync(server.Id,
                new SaveServerRebootScheduleRequest { Hour = 2, Minute = 5, TimeZoneId = "Europe/Paris", Enabled = true }, "admin", Ct);
        }
        _db.ChangeTracker.Clear();
        return server.Id;
    }

    [Fact]
    public async Task ARunWhoseExpectedDurationOverlapsTheNightlyReboot_IsHeldUntilTheWindowEnds()
    {
        await SeedLastSuccessAsync(95);
        var vps = await SeedServerAsync("build-host-01.example", machineCron: Nightly);

        // 00:00 UTC + 95 minutes = 01:35 UTC, past 01:05.
        var hold = await _guard.FindHoldAsync(PipelineId, [Set(vps)], Reboot.AddMinutes(-65), Ct);

        Assert.NotNull(hold);
        Assert.Equal(Reboot.AddMinutes(15), hold.UntilUtc);
        Assert.Equal(RebootWindowSource.Machine, hold.Window.Source);
        Assert.Equal(95, hold.ExpectedMinutes);
        Assert.Contains("build-host-01.example", hold.Describe(), StringComparison.Ordinal);
        Assert.Contains(PipelineRebootWindowHold.WaitMarker, hold.Describe(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ALaunchInsideTheWindow_IsHeld_ANightlyNeverStartsThere()
    {
        await SeedLastSuccessAsync(95);
        var vps = await SeedServerAsync("build-host-01.example", machineCron: Nightly);

        var hold = await _guard.FindHoldAsync(PipelineId, [Set(vps)], Reboot.AddMinutes(3), Ct);

        Assert.NotNull(hold);
        Assert.Equal(Reboot.AddMinutes(15), hold.UntilUtc);
    }

    [Fact]
    public async Task ARunThatEndsBeforeTheWindow_OrStartsAfterIt_IsNotHeld()
    {
        await SeedLastSuccessAsync(95);
        var vps = await SeedServerAsync("build-host-01.example", machineCron: Nightly);

        Assert.Null(await _guard.FindHoldAsync(PipelineId, [Set(vps)], Reboot.AddMinutes(-96), Ct));
        Assert.Null(await _guard.FindHoldAsync(PipelineId, [Set(vps)], Reboot.AddMinutes(15), Ct));
    }

    [Fact]
    public async Task ASelectorWithAServerOutOfAnyWindow_IsNotHeld()
    {
        await SeedLastSuccessAsync(95);
        var vps = await SeedServerAsync("build-host-01.example", machineCron: Nightly);
        var spare = await SeedServerAsync("spare-01");

        Assert.Null(await _guard.FindHoldAsync(PipelineId, [Set(vps, spare)], Reboot.AddMinutes(-30), Ct));
        // ... but a second selector that only the VPS serves still holds the chain.
        Assert.NotNull(await _guard.FindHoldAsync(PipelineId, [Set(vps, spare), Set(vps)], Reboot.AddMinutes(-30), Ct));
    }

    public static TheoryData<string> AlternativesThatCannotTakeTheStageNow => ["offline", "not a runner", "agent without the capability", "containers only"];

    // O-31b: the guard counts only the servers that can take the stage now, as the placement requires of a replacement.
    // An offline Windows PC out of any window once lifted the hold while the placement, which needs an online runner,
    // left the stage on the VPS in its window.
    [Theory]
    [MemberData(nameof(AlternativesThatCannotTakeTheStageNow))]
    public async Task AnAlternativeThatCannotTakeTheStageNow_DoesNotLiftTheHold(string why)
    {
        await SeedLastSuccessAsync(95);
        var vps = await SeedServerAsync("build-host-01.example", machineCron: Nightly);
        var pc = await SeedServerAsync("pc-windows", shape: server =>
        {
            switch (why)
            {
                case "offline": server.Status = ServerStatus.Offline; break;
                case "not a runner": server.PipelineRunnerEnabled = false; break;
                case "agent without the capability": server.AgentCapabilitiesJson = "[]"; break;
                default: server.RequireContainerIsolation = true; break;
            }
        });

        var hold = await _guard.FindHoldAsync(PipelineId, [Set(vps, pc)], Reboot.AddMinutes(-30), Ct);

        Assert.NotNull(hold);
        Assert.Equal(Reboot.AddMinutes(15), hold.UntilUtc);
    }

    [Fact]
    public async Task AContainerStage_IsNotHeld_WhenAContainersOnlyRunnerIsOutOfAnyWindow()
    {
        await SeedLastSuccessAsync(95);
        var vps = await SeedServerAsync("build-host-01.example", machineCron: Nightly);
        var pc = await SeedServerAsync("pc-windows", shape: server =>
        {
            server.RequireContainerIsolation = true;
            server.DockerAvailable = true;
        });
        var containerStage = new PipelineRunnerCandidateSet([vps, pc], AnyStage with { RequireDocker = true, ContainerIsolated = true });

        Assert.Null(await _guard.FindHoldAsync(PipelineId, [containerStage], Reboot.AddMinutes(-30), Ct));
    }

    // O-31b: a schedule left on a Windows server never reboots it (Aetheus reboots Linux hosts only): it holds nothing.
    [Fact]
    public async Task AScheduleLeftOnAWindowsServer_HoldsNothing()
    {
        await SeedLastSuccessAsync(95);
        var pc = await SeedServerAsync("pc-windows", aetheusReboot: true);
        var server = await _db.Servers.SingleAsync(item => item.Id == pc, Ct);
        server.OsType = OsType.Windows;
        await _db.SaveChangesAsync(Ct);
        _db.ChangeTracker.Clear();

        Assert.True(await _db.ServerRebootSchedules.AnyAsync(schedule => schedule.ServerId == pc && schedule.Enabled, Ct));
        Assert.Null(await _guard.FindHoldAsync(PipelineId, [Set(pc)], Reboot.AddMinutes(-30), Ct));
        Assert.True((await new ServerRebootWindowReader(new ServerRebootRepository(_db), _clock).LoadAsync([pc], Ct)).IsEmpty);
    }

    [Fact]
    public async Task AMachineManagedReboot_HoldsTheLaunch()
    {
        await SeedLastSuccessAsync(95);
        var host = await SeedServerAsync("host-01", machineCron: Nightly);

        var hold = await _guard.FindHoldAsync(PipelineId, [Set(host)], Reboot.AddMinutes(-30), Ct);

        Assert.NotNull(hold);
        Assert.Equal(RebootWindowSource.Machine, hold.Window.Source);
        Assert.Contains("machine-managed", hold.Describe(), StringComparison.Ordinal);
    }

    // D21-28 (lexaidos-nightly of 2026-12-20, held 2 h 20 from 23:00 for a reboot skipped at 01:05): the nightly
    // reboot Aetheus schedules waits for the steps that run, so it never holds a launch; it holds stages only while it
    // happens (ServerRebootProgressTests).
    [Fact]
    public async Task AnAetheusScheduledReboot_NeverHoldsALaunch_HoursAhead()
    {
        await SeedLastSuccessAsync(294);
        var vps = await SeedServerAsync("build-host-01.example", aetheusReboot: true);

        Assert.Null(await _guard.FindHoldAsync(PipelineId, [Set(vps)], Reboot.AddMinutes(-125), Ct));
        Assert.Null(await _guard.FindHoldAsync(PipelineId, [Set(vps)], Reboot.AddMinutes(3), Ct));
    }

    [Fact]
    public async Task BackToBackWindows_MoveTheStartPastBoth()
    {
        // The machine reboots at 02:15 Paris and at 02:05: a 20-minute run is clear only after 01:30 UTC.
        await SeedLastSuccessAsync(20);
        var vps = await SeedServerAsync("build-host-01.example", machineCron: Nightly + "|15 2 * * *");

        var hold = await _guard.FindHoldAsync(PipelineId, [Set(vps)], Reboot.AddMinutes(-10), Ct);

        Assert.NotNull(hold);
        Assert.Equal(Reboot.AddMinutes(25), hold.UntilUtc);
    }

    [Fact]
    public async Task APipelineThatNeverRan_UsesThePlannersDefaultDuration()
    {
        var vps = await SeedServerAsync("build-host-01.example", machineCron: Nightly);

        // 60 minutes by default: from 00:10 UTC it reaches 01:10, inside the window.
        var hold = await _guard.FindHoldAsync(PipelineId, [Set(vps)], Reboot.AddMinutes(-55), Ct);

        Assert.NotNull(hold);
        Assert.Equal(ScheduleDefaults.PlannedMinutes, hold.ExpectedMinutes);
    }

    // ---------------------------------------------------------------- a stage with no selector (O-34: no os, any agent)

    // The preflight asks the real resolver for the servers a stage may use; a stage with no pool, environment, agent or
    // os gets every pipeline runner of its organization (the dispatch's organization-wide fallback), so the guard judges
    // it on the whole eligible fleet, not on an empty set.
    private async Task<IReadOnlyCollection<int>> NoSelectorCandidatesAsync() =>
        await new PipelineServerResolver(_db).FindCandidateTargetServerIdsAsync(
            pool: null, environment: null, agent: null, OsType.Unknown, organizationId: 1, deploymentStage: false, projectId: null, Ct);

    private async Task MakeRunnerAsync(int serverId, OsType os)
    {
        var server = await _db.Servers.SingleAsync(item => item.Id == serverId, Ct);
        server.PipelineRunnerEnabled = true;
        server.OsType = os;
        await _db.SaveChangesAsync(Ct);
        _db.ChangeTracker.Clear();
    }

    [Fact]
    public async Task AStageWithNoSelector_IsJudgedOnEveryRunnerOfItsOrganization_AndHeldWhenTheyAreAllInAWindow()
    {
        await SeedLastSuccessAsync(95);
        var vps = await SeedServerAsync("build-host-01.example", machineCron: Nightly);
        await MakeRunnerAsync(vps, OsType.Linux);

        var candidates = await NoSelectorCandidatesAsync();
        var hold = await _guard.FindHoldAsync(PipelineId, [Set(candidates)], Reboot.AddMinutes(-30), Ct);

        Assert.Equal([vps], candidates);
        Assert.NotNull(hold);
        Assert.Equal(Reboot.AddMinutes(15), hold.UntilUtc);
    }

    [Fact]
    public async Task AStageWithNoSelector_WithARunnerOutOfAnyWindow_IsNotHeld_LikeAnyOtherSelector()
    {
        await SeedLastSuccessAsync(95);
        var vps = await SeedServerAsync("build-host-01.example", machineCron: Nightly);
        var pc = await SeedServerAsync("pc-windows");
        await MakeRunnerAsync(vps, OsType.Linux);
        await MakeRunnerAsync(pc, OsType.Windows);

        var candidates = await NoSelectorCandidatesAsync();

        Assert.Equal([vps, pc], candidates.Order());
        Assert.Null(await _guard.FindHoldAsync(PipelineId, [Set(candidates)], Reboot.AddMinutes(-30), Ct));
    }

    [Fact]
    public async Task AnEmptyCandidateSet_MeansNoRunnerAtAll_AndHoldsNothing()
    {
        // No pipeline runner in the organization: the set is empty because nothing can run the stage, not because the
        // stage has no selector. There is no server, so no window; the run waits for a runner either way.
        await SeedLastSuccessAsync(95);
        await SeedServerAsync("build-host-01.example", machineCron: Nightly, runner: false);

        var candidates = await NoSelectorCandidatesAsync();

        Assert.Empty(candidates);
        Assert.Null(await _guard.FindHoldAsync(PipelineId, [Set(candidates)], Reboot.AddMinutes(-30), Ct));
    }

    // ---------------------------------------------------------------- a cancelled held run

    private async Task<int> SeedHeldRunAsync(RebootWindowSource source = RebootWindowSource.Machine)
    {
        var hold = new PipelineRebootWindowHold(Reboot.AddMinutes(15),
            new RebootWindow(1, "build-host-01.example", source, Reboot, Reboot.AddMinutes(15)), 95);
        if (!await _db.Pipelines.AnyAsync(pipeline => pipeline.Id == PipelineId, Ct))
            _db.Pipelines.Add(new Pipeline { Id = PipelineId, Name = "aetheus-nightly", YamlDefinition = "name: aetheus-nightly" });
        var run = new PipelineRun
        {
            PipelineId = PipelineId,
            Status = PipelineStatus.Running,
            StartedAt = Now.UtcDateTime,
            HeldUntilUtc = hold.UntilUtc,
            WaitingReason = hold.Describe(),
            WaitingSince = Now.UtcDateTime,
            StepRuns = [new PipelineStepRun { StageName = PipelineSystemStages.Cleanup, StepName = "cleanup", Status = TaskExecutionStatus.Pending }]
        };
        _db.PipelineRuns.Add(run);
        await _db.SaveChangesAsync(Ct);
        _db.ChangeTracker.Clear();
        return run.Id;
    }

    private PipelineCancellationRepository Cancellations() =>
        new(_db, _clock, Substitute.For<IPipelineTaskLifecycle>());

    [Fact]
    public async Task ACancelledHeldRun_NoLongerWaitsForTheWindow_SoItsCleanupSettlesNow()
    {
        var holds = new PipelineRunRebootHoldRepository(_db, _clock);
        var heldId = await SeedHeldRunAsync();
        var otherId = await SeedHeldRunAsync();
        Assert.NotNull(await holds.FindActiveHoldAsync(heldId, null, Ct));

        await Cancellations().RequestPipelineRunCancellationAsync(heldId, PipelineRunCancellation.ByUser("alice"), Ct);
        await Cancellations().CancelPendingStepRunsExceptStagesAsync(heldId, [PipelineSystemStages.Cleanup], Ct);
        _db.ChangeTracker.Clear();

        // The planner asks this first: null means it dispatches the preserved Cleanup step at once.
        Assert.Null(await holds.FindActiveHoldAsync(heldId, null, Ct));
        var cancelled = await _db.PipelineRuns.AsNoTracking().Include(run => run.StepRuns).SingleAsync(run => run.Id == heldId, Ct);
        Assert.Null(cancelled.HeldUntilUtc);
        Assert.Null(cancelled.WaitingReason);
        Assert.Equal(TaskExecutionStatus.Pending, Assert.Single(cancelled.StepRuns).Status);
        // A run nobody cancelled keeps its hold.
        Assert.NotNull(await holds.FindActiveHoldAsync(otherId, null, Ct));
    }

    [Fact]
    public async Task TheStalledCancellationRecovery_LiftsTheHoldToo()
    {
        var holds = new PipelineRunRebootHoldRepository(_db, _clock);
        var heldId = await SeedHeldRunAsync();

        await Cancellations().CancelPendingStepRunsExceptStagesAsync(heldId, [PipelineSystemStages.Cleanup], Ct);
        _db.ChangeTracker.Clear();

        Assert.Null(await holds.FindActiveHoldAsync(heldId, null, Ct));
    }

    [Fact]
    public async Task ARunTheCallerAlreadyRead_AnswersTheHoldWithoutReadingTheDatabase()
    {
        var holds = new PipelineRunRebootHoldRepository(_db, _clock);
        var heldId = await SeedHeldRunAsync();
        var stored = await _db.PipelineRuns.AsNoTracking().SingleAsync(run => run.Id == heldId, Ct);

        // The id names no stored run: only the run handed in can answer, so no query took part.
        Assert.Equal(stored.WaitingReason, await holds.FindActiveHoldAsync(int.MaxValue, stored, Ct));

        stored.HeldUntilUtc = Now.UtcDateTime.AddMinutes(-1);
        Assert.Null(await holds.FindActiveHoldAsync(heldId, stored, Ct));
        stored.HeldUntilUtc = null;
        Assert.Null(await holds.FindActiveHoldAsync(heldId, stored, Ct));
        // The stored run is still held: the database path keeps answering from the database.
        Assert.NotNull(await holds.FindActiveHoldAsync(heldId, null, Ct));
    }

    [Fact]
    public async Task AHoldStoredAfterTheRunWasCreated_IsHonouredByTheRunReadInTheNextPass_AndByTheDatabasePath()
    {
        // O-39f: the in-memory answer (jxn5) reads the run the caller loaded in its pass. A run created free and held
        // afterwards must still be held for every pass that reads it once the hold is stored.
        var holds = new PipelineRunRebootHoldRepository(_db, _clock);
        var runId = await SeedHeldRunAsync();
        var created = await _db.PipelineRuns.SingleAsync(run => run.Id == runId, Ct);
        created.HeldUntilUtc = null;
        created.WaitingReason = null;
        created.WaitingSince = null;
        await _db.SaveChangesAsync(Ct);
        _db.ChangeTracker.Clear();
        var freeRun = await _db.PipelineRuns.AsNoTracking().SingleAsync(run => run.Id == runId, Ct);
        Assert.Null(await holds.FindActiveHoldAsync(runId, freeRun, Ct));
        Assert.Null(await holds.FindActiveHoldAsync(runId, null, Ct));

        var until = Now.UtcDateTime.AddMinutes(30);
        var stored = await _db.PipelineRuns.SingleAsync(run => run.Id == runId, Ct);
        stored.HeldUntilUtc = until;
        await _db.SaveChangesAsync(Ct);
        _db.ChangeTracker.Clear();

        var nextPassRun = await _db.PipelineRuns.AsNoTracking().SingleAsync(run => run.Id == runId, Ct);
        var inMemory = await holds.FindActiveHoldAsync(runId, nextPassRun, Ct);
        var fromDatabase = await holds.FindActiveHoldAsync(runId, null, Ct);
        Assert.NotNull(inMemory);
        Assert.Equal(inMemory, fromDatabase);
        Assert.Contains(PipelineRebootWindowHold.WaitMarker, inMemory, StringComparison.Ordinal);

        // Past the stored hold, both paths let the run dispatch.
        _clock.SetUtcNow(new DateTimeOffset(until.AddMinutes(1), TimeSpan.Zero));
        Assert.Null(await holds.FindActiveHoldAsync(runId, nextPassRun, Ct));
        Assert.Null(await holds.FindActiveHoldAsync(runId, null, Ct));
    }

    // D21-28: a launch hold stored for an Aetheus-scheduled reboot before the decision (hours ahead) no longer keeps the run
    // waiting once the new version runs; a machine-managed hold still does.
    [Fact]
    public async Task AHoldStoredForAnAetheusScheduledReboot_IsNoLongerHonoured_AMachineOneStillIs()
    {
        var holds = new PipelineRunRebootHoldRepository(_db, _clock);
        var aetheusHeld = await SeedHeldRunAsync(RebootWindowSource.Aetheus);
        var machineHeld = await SeedHeldRunAsync(RebootWindowSource.Machine);
        var aetheusRun = await _db.PipelineRuns.AsNoTracking().SingleAsync(run => run.Id == aetheusHeld, Ct);

        Assert.True(aetheusRun.HeldUntilUtc > Now.UtcDateTime);
        Assert.Null(await holds.FindActiveHoldAsync(aetheusHeld, null, Ct));
        Assert.Null(await holds.FindActiveHoldAsync(aetheusHeld, aetheusRun, Ct));
        Assert.NotNull(await holds.FindActiveHoldAsync(machineHeld, null, Ct));
    }
}
