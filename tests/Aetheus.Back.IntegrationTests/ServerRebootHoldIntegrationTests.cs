// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using Aetheus.Back.Components.Audit;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Components.Servers;
using Aetheus.Back.Components.Tasks;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Hubs;
using Aetheus.Back.Services;
using Aetheus.Back.Services.DomainEvents;
using Aetheus.Shared.Components.Servers;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Environment = Aetheus.Back.Data.Entities.Environment;

namespace Aetheus.Back.IntegrationTests;

/// <summary>
/// User decisions of 2026-12-21 on a real PostgreSQL: the queries behind the scheduled reboot (what runs on a server, a
/// production deployment under way and the run it triggered, the state of the last order, what a claim may hand out, the
/// runs the recovery pass wakes). The unit tests cover the rule case by case; these prove Npgsql translates the queries
/// (an environment lock key built from the environment's id, correlated EXISTS over runs, steps and locks) and that the
/// real scheduler, confirmation, reader and claim agree over them.
/// </summary>
public sealed class ServerRebootHoldIntegrationTests(PostgresFixture fixture) : RelationalTestBase(fixture)
{
    // 02:05 Paris is 01:05 UTC in December.
    private static readonly DateTime Reboot = new(2026, 12, 21, 1, 5, 0, DateTimeKind.Utc);
    private static readonly DateTime Evening = Reboot.AddHours(-2);

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(Evening, TimeSpan.Zero));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed record Seeded(int ServerId, int NightlyRunId, int DeploymentRunId, int TriggeredRunId);

    private async Task<Seeded> SeedAsync()
    {
        await ResetAndMigrateAsync();
        await using var db = NewContext();
        var organization = new Organization { Name = "Fleet", Slug = $"fleet-{Guid.NewGuid():N}"[..20] };
        db.Organizations.Add(organization);
        await db.SaveChangesAsync(Ct);
        var project = new Project { Name = "aetheus", OrganizationId = organization.Id };
        var server = new Server
        {
            OrganizationId = organization.Id,
            Name = "vps-01",
            Hostname = "vps-01.local",
            OsType = OsType.Linux,
            Status = ServerStatus.Online,
            AgentProtocolVersion = AgentProtocol.MaximumSupportedVersion,
            AgentCapabilitiesJson = JsonSerializer.Serialize(Enum.GetValues<OperationKind>()
                .Select(AgentCapabilities.RequiredFor).OfType<string>().Distinct()),
            MachineRebootJson = JsonSerializer.Serialize(new MachineRebootDataDto
            {
                Collected = true,
                RebootRequired = false,
                CollectedAtUtc = Evening,
                ReceivedAtUtc = Evening
            })
        };
        db.Projects.Add(project);
        db.Servers.Add(server);
        await db.SaveChangesAsync(Ct);
        db.ServerRebootSchedules.Add(new ServerRebootSchedule
        {
            ServerId = server.Id,
            Enabled = true,
            Hour = 2,
            Minute = 5,
            TimeZoneId = "Europe/Paris",
            UpdatedAtUtc = Evening.AddDays(-1),
            UpdatedBy = "admin"
        });
        var nightly = Run(project.Id, "aetheus-nightly");
        var deployment = Run(project.Id, "aetheus-deploy-prod");
        var triggered = Run(project.Id, "aetheus-smoke-prod");
        db.PipelineRuns.AddRange(nightly, deployment, triggered);
        await db.SaveChangesAsync(Ct);
        return new Seeded(server.Id, nightly.Id, deployment.Id, triggered.Id);
    }

    private static PipelineRun Run(int projectId, string name) => new()
    {
        Status = PipelineStatus.Running,
        StartedAt = Evening,
        Pipeline = new Pipeline { Name = name, ProjectId = projectId, YamlDefinition = $"name: {name}" }
    };

    private async Task<int> TaskAsync(int serverId, int runId, string stage, TaskExecutionStatus status, int? triggeredRunId = null)
    {
        await using var db = NewContext();
        var started = status == TaskExecutionStatus.Pending ? (DateTime?)null : Evening;
        var task = new ServerTask
        {
            ServerId = serverId,
            Name = $"{stage} - step",
            Operation = OperationKind.PipelineDeploy,
            Status = status,
            CreatedAt = Evening,
            AssignedAt = started,
            StartedAt = started,
            PipelineRunId = runId,
            PipelineStepRun = new PipelineStepRun
            {
                PipelineRunId = runId,
                StageName = stage,
                StepName = "step",
                Status = status,
                ServerId = serverId,
                TriggeredRunId = triggeredRunId
            }
        };
        db.Tasks.Add(task);
        await db.SaveChangesAsync(Ct);
        return task.Id;
    }

    /// <summary>The deployment holds production, as its dispatch leaves it once its approval is given.</summary>
    private async Task HoldEnvironmentAsync(int runId, EnvironmentType type, string name)
    {
        await using var db = NewContext();
        var environment = new Environment { Name = name, Type = type };
        db.Environments.Add(environment);
        await db.SaveChangesAsync(Ct);
        Assert.Null(await new PipelineResourceLockRepository(db, _clock).TryAcquireAsync(
            runId, [PipelineEnvironmentLockGate.Key(environment.Id)], Ct));
    }

    private async Task EndRunAsync(int runId)
    {
        await using var db = NewContext();
        await db.PipelineRuns.Where(run => run.Id == runId)
            .ExecuteUpdateAsync(set => set.SetProperty(run => run.Status, PipelineStatus.Success), Ct);
    }

    private async Task EndTaskAsync(int taskId, TaskExecutionStatus status, string? failureCode = null)
    {
        await using var db = NewContext();
        var now = _clock.GetUtcNow().UtcDateTime;
        await db.Tasks.Where(task => task.Id == taskId)
            .ExecuteUpdateAsync(set => set.SetProperty(task => task.Status, status)
                .SetProperty(task => task.FailureCode, failureCode).SetProperty(task => task.CompletedAt, now), Ct);
    }

    private UnexecutableTaskRefuser Refuser(AppDbContext db) => new(new TaskRepository(db, _clock), Substitute.For<IHubContext<PipelineHub>>(),
        Substitute.For<IHubContext<ServerHub>>(), Substitute.For<IDomainEventDispatcher>(), _clock, NullLogger<UnexecutableTaskRefuser>.Instance);

    /// <summary>These tests are about what the reboot waits for: no run can be cancelled here, so what runs keeps running.
    /// <see cref="ServerRebootCutIntegrationTests"/> cuts for real.</summary>
    private static ServerRebootWorkCutter CutterThatCannotCut(AppDbContext db)
    {
        var services = new ServiceCollection().AddSingleton<IServerRebootRunCanceller, NoCancellation>().BuildServiceProvider();
        return new ServerRebootWorkCutter(new ServerRebootRepository(db), services.GetRequiredService<IServiceScopeFactory>(),
            Substitute.For<IAuditService>(), NullLogger<ServerRebootWorkCutter>.Instance);
    }

    private sealed class NoCancellation : IServerRebootRunCanceller
    {
        public Task<bool> CancelAsync(int runId, string reason, CancellationToken ct) => Task.FromResult(false);
    }

    private async Task<ServerRebootSchedule> ScheduleAtAsync(DateTime utc)
    {
        _clock.SetUtcNow(new DateTimeOffset(utc, TimeSpan.Zero));
        await using var db = NewContext();
        await new ServerRebootScheduler(new ServerRebootRepository(db), Substitute.For<ITaskService>(), Substitute.For<IAuditService>(),
            _clock, Substitute.For<IDomainEventDispatcher>(), Refuser(db), CutterThatCannotCut(db), NullLogger<ServerRebootScheduler>.Instance).RunOnceAsync(Ct);
        db.ChangeTracker.Clear();
        return await db.ServerRebootSchedules.AsNoTracking().SingleAsync(Ct);
    }

    private async Task<string?> WaitAsync(int serverId, int? runId = null)
    {
        await using var db = NewContext();
        return await new ServerRebootProgressReader(new ServerRebootRepository(db), _clock).FindRebootWaitAsync(serverId, Ct, runId);
    }

    private async Task<List<string>> ClaimAsync(int serverId)
    {
        await using var db = NewContext();
        return (await new TaskRepository(db, _clock).ClaimPendingTasksAsync(serverId, 10, new string('a', 32), ct: Ct))
            .ConvertAll(task => task.Name);
    }

    [Fact]
    public async Task AProductionDeploymentAndTheRunItTriggered_GoOnToTheirEnd_ThenTheRebootLeaves()
    {
        var seeded = await SeedAsync();
        await HoldEnvironmentAsync(seeded.DeploymentRunId, EnvironmentType.Production, "live");
        await TaskAsync(seeded.ServerId, seeded.DeploymentRunId, "Up", TaskExecutionStatus.Success, seeded.TriggeredRunId);
        await TaskAsync(seeded.ServerId, seeded.TriggeredRunId, "Smoke", TaskExecutionStatus.Success);

        var postponed = await ScheduleAtAsync(Reboot.AddSeconds(30));
        Assert.Equal(RebootScheduleOutcome.Postponed, postponed.LastOutcome);
        Assert.Contains("aetheus-deploy-prod", postponed.OutcomeDetail, StringComparison.Ordinal);

        Assert.Null(await WaitAsync(seeded.ServerId, seeded.DeploymentRunId));
        Assert.Null(await WaitAsync(seeded.ServerId, seeded.TriggeredRunId));
        Assert.NotNull(await WaitAsync(seeded.ServerId, seeded.NightlyRunId));

        await TaskAsync(seeded.ServerId, seeded.NightlyRunId, "Test", TaskExecutionStatus.Pending);
        var confirm = await TaskAsync(seeded.ServerId, seeded.DeploymentRunId, "Confirm", TaskExecutionStatus.Pending);
        Assert.Equal(["Confirm - step"], await ClaimAsync(seeded.ServerId));

        await EndTaskAsync(confirm, TaskExecutionStatus.Success);
        await EndRunAsync(seeded.DeploymentRunId);
        // The triggered run no longer shares production once its parent's lock is released with the run.
        await using (var db = NewContext())
            await new PipelineResourceLockRepository(db, _clock).ReleaseAsync(seeded.DeploymentRunId, Ct);
        var ordered = await ScheduleAtAsync(Reboot.AddMinutes(2));
        Assert.Equal(RebootScheduleOutcome.Ordered, ordered.LastOutcome);
    }

    // The reboot hold (D21-31) and the limit of pipeline runs (D21-27) on the same server: a reboot due, a production
    // deployment started, and an older nightly with a step queued. The deployment must reach its end, or the reboot it
    // delays would wait up to its 4 hours.
    [Fact]
    public async Task ARebootDue_AStartedDeploymentAndAWaitingNightly_OnlyTheDeploymentGoesOn_ThenTheRebootLeaves()
    {
        var seeded = await SeedAsync();
        await HoldEnvironmentAsync(seeded.DeploymentRunId, EnvironmentType.Production, "live");
        var switched = await TaskAsync(
            seeded.ServerId, seeded.DeploymentRunId, "Switch", TaskExecutionStatus.Success, seeded.TriggeredRunId);
        await MarkDeploymentAsync(switched);
        await EndTaskAsync(switched, TaskExecutionStatus.Success);
        await using (var db = NewContext())
            await db.PipelineStepRuns.Where(step => step.TriggeredRunId == seeded.TriggeredRunId)
                .ExecuteUpdateAsync(set => set.SetProperty(step => step.Status, TaskExecutionStatus.Running), Ct);
        await TaskAsync(seeded.ServerId, seeded.TriggeredRunId, "Smoke", TaskExecutionStatus.Success);
        await TaskAsync(seeded.ServerId, seeded.NightlyRunId, "Test", TaskExecutionStatus.Pending);

        // Two hours before the reboot, the deployment alone keeps the nightly waiting.
        Assert.Null(await WaitAsync(seeded.ServerId, seeded.NightlyRunId));
        Assert.Empty(await ClaimAsync(seeded.ServerId));

        // The reboot is due and postponed for the deployment: the nightly still waits, and the deployment passes both rules,
        // the step of the run it triggered, which has no deployment role, included.
        Assert.Equal(RebootScheduleOutcome.Postponed, (await ScheduleAtAsync(Reboot.AddSeconds(30))).LastOutcome);
        Assert.NotNull(await WaitAsync(seeded.ServerId, seeded.NightlyRunId));
        Assert.Empty(await ClaimAsync(seeded.ServerId));
        var probe = await TaskAsync(seeded.ServerId, seeded.TriggeredRunId, "Probe", TaskExecutionStatus.Pending);
        Assert.Equal(["Probe - step"], await ClaimAsync(seeded.ServerId));
        await EndTaskAsync(probe, TaskExecutionStatus.Success);
        var confirm = await TaskAsync(seeded.ServerId, seeded.DeploymentRunId, "Confirm", TaskExecutionStatus.Pending);
        await MarkDeploymentAsync(confirm);
        Assert.Equal(["Confirm - step"], await ClaimAsync(seeded.ServerId));

        await EndTaskAsync(confirm, TaskExecutionStatus.Success);
        await EndRunAsync(seeded.TriggeredRunId);
        await EndRunAsync(seeded.DeploymentRunId);
        await using (var db = NewContext())
            await new PipelineResourceLockRepository(db, _clock).ReleaseAsync(seeded.DeploymentRunId, Ct);
        Assert.Equal(RebootScheduleOutcome.Ordered, (await ScheduleAtAsync(Reboot.AddMinutes(2))).LastOutcome);
        Assert.Equal([ServerTaskNames.ScheduledReboot], await ClaimAsync(seeded.ServerId));
    }

    // The deployment is not a production one: the reboot holds its next step back. The deployment keeps the server from the
    // nightly, whose last step has ended but for its artifacts, and the reboot waits for them: they must be collected, or the
    // three would wait for each other until the reboot gives up.
    [Fact]
    public async Task ARebootDue_CollectsTheArtifactsOfAStepAlreadyExecuted_ThoughAStartedDeploymentKeepsTheServer()
    {
        var seeded = await SeedAsync();
        await MarkDeploymentAsync(await TaskAsync(seeded.ServerId, seeded.DeploymentRunId, "Up", TaskExecutionStatus.Success));
        await MarkDeploymentAsync(await TaskAsync(seeded.ServerId, seeded.DeploymentRunId, "Evidence", TaskExecutionStatus.Pending));
        await TaskAsync(seeded.ServerId, seeded.NightlyRunId, "Test", TaskExecutionStatus.Success);
        var collection = new ServerTask
        {
            ServerId = seeded.ServerId,
            Name = "Collect artifacts",
            Operation = OperationKind.PipelineCollectArtifacts,
            Status = TaskExecutionStatus.Pending,
            CreatedAt = Evening,
            PipelineRunId = seeded.NightlyRunId
        };
        await using (var db = NewContext())
        {
            db.Tasks.Add(collection);
            await db.SaveChangesAsync(Ct);
        }

        Assert.Equal(RebootScheduleOutcome.Postponed, (await ScheduleAtAsync(Reboot.AddSeconds(30))).LastOutcome);
        Assert.Equal(["Collect artifacts"], await ClaimAsync(seeded.ServerId));

        await EndTaskAsync(collection.Id, TaskExecutionStatus.Success);
        Assert.Equal(RebootScheduleOutcome.Ordered, (await ScheduleAtAsync(Reboot.AddMinutes(1))).LastOutcome);
        Assert.Equal([ServerTaskNames.ScheduledReboot], await ClaimAsync(seeded.ServerId));
    }

    private async Task MarkDeploymentAsync(int taskId)
    {
        await using var db = NewContext();
        await db.PipelineStepRuns.Where(step => db.Tasks.Any(task => task.Id == taskId && task.PipelineStepRunId == step.Id))
            .ExecuteUpdateAsync(set => set.SetProperty(step => step.IsDeployment, true), Ct);
    }

    [Theory]
    [InlineData(EnvironmentType.Staging, "qa", false)]
    [InlineData(EnvironmentType.Development, "Production", true)]
    [InlineData(EnvironmentType.Staging, "PROD", true)]
    public async Task ADeploymentIsProduction_ByTheTypeOrTheNameOfTheEnvironmentItHolds(EnvironmentType type, string name, bool production)
    {
        var seeded = await SeedAsync();
        await HoldEnvironmentAsync(seeded.DeploymentRunId, type, name);
        await TaskAsync(seeded.ServerId, seeded.DeploymentRunId, "Up", TaskExecutionStatus.Success);

        var schedule = await ScheduleAtAsync(Reboot.AddSeconds(30));

        Assert.Equal(production ? RebootScheduleOutcome.Postponed : RebootScheduleOutcome.Ordered, schedule.LastOutcome);
    }

    [Fact]
    public async Task OnceOrdered_OnlyTheRebootIsHandedOut_UntilTheHostIsBackOrTheOrderIsRefused()
    {
        var seeded = await SeedAsync();
        await TaskAsync(seeded.ServerId, seeded.NightlyRunId, "Test", TaskExecutionStatus.Pending);
        var order = (await ScheduleAtAsync(Reboot.AddSeconds(30))).LastTaskId!.Value;

        Assert.Equal([ServerTaskNames.ScheduledReboot], await ClaimAsync(seeded.ServerId));
        await using (var db = NewContext())
            Assert.True((await new ServerRebootScheduleService(new ServerRebootRepository(db), Substitute.For<IAuditService>(), _clock)
                .ConfirmOrderAsync(seeded.ServerId, order, Ct)).Allowed);
        await EndTaskAsync(order, TaskExecutionStatus.Success);
        Assert.Empty(await ClaimAsync(seeded.ServerId));
        Assert.Contains("was ordered at 01:05 UTC", await WaitAsync(seeded.ServerId), StringComparison.Ordinal);

        _clock.Advance(TimeSpan.FromMinutes(3));
        await HostSaysAsync(seeded.ServerId, HostRebootVerdict.Yes);
        Assert.Null(await WaitAsync(seeded.ServerId));
        Assert.Equal(["Test - step"], await ClaimAsync(seeded.ServerId));
    }

    [Fact]
    public async Task ARefusedOrder_HoldsNothing()
    {
        var seeded = await SeedAsync();
        await TaskAsync(seeded.ServerId, seeded.NightlyRunId, "Test", TaskExecutionStatus.Pending);
        var order = (await ScheduleAtAsync(Reboot.AddSeconds(30))).LastTaskId!.Value;
        Assert.Equal([ServerTaskNames.ScheduledReboot], await ClaimAsync(seeded.ServerId));

        await EndTaskAsync(order, TaskExecutionStatus.Failed, TaskFailureCodes.RebootRefused);

        Assert.Null(await WaitAsync(seeded.ServerId));
        Assert.Equal(["Test - step"], await ClaimAsync(seeded.ServerId));
    }

    /// <summary>rb23: an agent that beats and never claims. Its order is closed and given again; the server is held 10 minutes for
    /// all of them, counted from the first one left untaken.</summary>
    [Fact]
    public async Task OrdersNobodyTakes_HoldTheServerTenMinutesInAll()
    {
        var seeded = await SeedAsync();
        await TaskAsync(seeded.ServerId, seeded.NightlyRunId, "Test", TaskExecutionStatus.Pending);
        var first = (await ScheduleAtAsync(Reboot.AddSeconds(30))).LastTaskId!.Value;
        _clock.SetUtcNow(new DateTimeOffset(Reboot.AddMinutes(6), TimeSpan.Zero));
        await EndTaskAsync(first, TaskExecutionStatus.Timeout);
        await using (var db = NewContext())
        {
            var second = new ServerTask
            {
                ServerId = seeded.ServerId,
                Name = ServerTaskNames.ScheduledReboot,
                Operation = OperationKind.ServerReboot,
                Status = TaskExecutionStatus.Pending,
                CreatedAt = Reboot.AddMinutes(8)
            };
            db.Tasks.Add(second);
            await db.Tasks.Where(task => task.Id == first)
                .ExecuteUpdateAsync(set => set.SetProperty(task => task.CreatedAt, Reboot.AddSeconds(30)), Ct);
            await db.SaveChangesAsync(Ct);
            await db.Tasks.Where(task => task.Id == second.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(task => task.CreatedAt, Reboot.AddMinutes(8)), Ct);
            await db.ServerRebootSchedules.ExecuteUpdateAsync(set => set.SetProperty(item => item.LastTaskId, second.Id)
                .SetProperty(item => item.LastOutcomeAtUtc, Reboot.AddMinutes(8)), Ct);
        }

        _clock.SetUtcNow(new DateTimeOffset(Reboot.AddMinutes(10), TimeSpan.Zero));
        Assert.NotNull(await WaitAsync(seeded.ServerId));

        _clock.SetUtcNow(new DateTimeOffset(Reboot.AddMinutes(11), TimeSpan.Zero));
        Assert.Null(await WaitAsync(seeded.ServerId));
    }

    [Fact]
    public async Task ARunHeldForAReboot_IsWokenBesideItsRunningSibling_AndNeverCalledStuck()
    {
        var seeded = await SeedAsync();
        await TaskAsync(seeded.ServerId, seeded.NightlyRunId, "Sibling", TaskExecutionStatus.Running);
        await TaskAsync(seeded.ServerId, seeded.DeploymentRunId, "Sibling", TaskExecutionStatus.Running);
        await using var db = NewContext();
        db.PipelineStepRuns.AddRange(
            new PipelineStepRun { PipelineRunId = seeded.NightlyRunId, StageName = "Held", StepName = "s", Status = TaskExecutionStatus.Pending },
            new PipelineStepRun { PipelineRunId = seeded.DeploymentRunId, StageName = "Next", StepName = "s", Status = TaskExecutionStatus.Pending },
            new PipelineStepRun { PipelineRunId = seeded.TriggeredRunId, StageName = "Held", StepName = "s", Status = TaskExecutionStatus.Pending });
        await db.SaveChangesAsync(Ct);
        _clock.SetUtcNow(new DateTimeOffset(Reboot.AddSeconds(30), TimeSpan.Zero));
        var wait = await WaitAsync(seeded.ServerId);
        Assert.NotNull(wait);
        int[] held = [seeded.NightlyRunId, seeded.TriggeredRunId];
        await db.PipelineRuns.Where(run => held.Contains(run.Id))
            .ExecuteUpdateAsync(set => set.SetProperty(run => run.WaitingReason, "Stage 'Held' " + wait), Ct);

        var lifecycle = new PipelineLifecycleRepository(db, _clock);

        Assert.Equal(held.Order(), (await lifecycle.GetStalledSchedulableRunIdsAsync(Reboot, Ct)).Order());
        Assert.Empty(await lifecycle.GetStuckRunningRunIdsAsync(Reboot, Ct));
    }

    [Fact]
    public async Task TheRunsADeploymentTriggered_OnlyQueued_AreHandedOutWhileTheRebootWaitsForThem()
    {
        var seeded = await SeedAsync();
        await HoldEnvironmentAsync(seeded.DeploymentRunId, EnvironmentType.Production, "live");
        await MarkDeploymentAsync(await TaskAsync(seeded.ServerId, seeded.DeploymentRunId, "Up", TaskExecutionStatus.Success));
        // The triggered run triggers another one in turn; neither started anything on the server yet. Each trigger step runs on
        // the backend until the run it started ends.
        int grandchild;
        await using (var db = NewContext())
        {
            var projectId = await db.Projects.Select(project => project.Id).SingleAsync(Ct);
            var run = Run(projectId, "aetheus-verify-prod");
            db.PipelineRuns.Add(run);
            await db.SaveChangesAsync(Ct);
            grandchild = run.Id;
            foreach (var (parent, child) in new[] { (seeded.DeploymentRunId, seeded.TriggeredRunId), (seeded.TriggeredRunId, grandchild) })
            {
                db.PipelineStepRuns.Add(new PipelineStepRun
                {
                    PipelineRunId = parent,
                    StageName = "Trigger",
                    StepName = "trigger",
                    Status = TaskExecutionStatus.Running,
                    TriggeredRunId = child
                });
            }

            await db.SaveChangesAsync(Ct);
        }

        await TaskAsync(seeded.ServerId, seeded.TriggeredRunId, "Smoke", TaskExecutionStatus.Pending);
        await TaskAsync(seeded.ServerId, grandchild, "Verify", TaskExecutionStatus.Pending);
        await TaskAsync(seeded.ServerId, seeded.NightlyRunId, "Test", TaskExecutionStatus.Pending);

        Assert.Equal(RebootScheduleOutcome.Postponed, (await ScheduleAtAsync(Reboot.AddSeconds(30))).LastOutcome);
        Assert.Null(await WaitAsync(seeded.ServerId, grandchild));
        Assert.Equal(["Smoke - step", "Verify - step"], (await ClaimAsync(seeded.ServerId)).Order());
    }

    /// <summary>What a new agent process says of its host, as its heartbeat writes it.</summary>
    private async Task HostSaysAsync(int serverId, HostRebootVerdict hostRebooted)
    {
        await using var db = NewContext();
        await new ServerHeartbeatRepository(db).SettleScheduledRebootAsync(
            serverId, hostRebooted, new string('b', 32), _clock.GetUtcNow().UtcDateTime, Ct);
        await db.SaveChangesAsync(Ct);
    }

    [Theory]
    [InlineData(HostRebootVerdict.Yes)]
    [InlineData(HostRebootVerdict.No)]
    public async Task WhatTheHostSays_IsKeptInTheDatabase_AndAnOrderItsAgentTookIsNeverGivenAgain(HostRebootVerdict said)
    {
        var seeded = await SeedAsync();
        var order = (await ScheduleAtAsync(Reboot.AddSeconds(30))).LastTaskId!.Value;
        Assert.Equal([ServerTaskNames.ScheduledReboot], await ClaimAsync(seeded.ServerId));
        _clock.Advance(TimeSpan.FromMinutes(3));
        await EndTaskAsync(order, TaskExecutionStatus.Timeout);
        Assert.Equal(RebootScheduleOutcome.Ordered, (await ScheduleAtAsync(Reboot.AddMinutes(4))).LastOutcome);
        Assert.NotNull(await WaitAsync(seeded.ServerId));

        _clock.Advance(TimeSpan.FromMinutes(1));
        await HostSaysAsync(seeded.ServerId, said);

        Assert.Null(await WaitAsync(seeded.ServerId));
        await ScheduleAtAsync(Reboot.AddMinutes(6));
        var settled = await ScheduleAtAsync(Reboot.AddHours(5));
        Assert.Equal(said == HostRebootVerdict.Yes
                ? (RebootScheduleOutcome.Rebooted, RebootSkipReason.None, Reboot.AddMinutes(5))
                : (RebootScheduleOutcome.Skipped, RebootSkipReason.NotRebooted, Reboot.AddMinutes(6)),
            (settled.LastOutcome, settled.SkipReason, settled.LastOutcomeAtUtc!.Value));
        Assert.Equal(order, settled.LastTaskId);
        await using var read = NewContext();
        Assert.Equal(1, await read.Tasks.CountAsync(task => task.Operation == OperationKind.ServerReboot, Ct));
    }

    [Fact]
    public async Task AnotherOrderOfTheSameOccurrence_IsNeverConfirmedOnceOneWasTaken()
    {
        var seeded = await SeedAsync();
        var first = (await ScheduleAtAsync(Reboot.AddSeconds(30))).LastTaskId!.Value;
        Assert.Equal([ServerTaskNames.ScheduledReboot], await ClaimAsync(seeded.ServerId));
        int second;
        await using (var db = NewContext())
        {
            // What a second backend leaves when it decided on what it read before the first order.
            var environment = await db.Tasks.Where(task => task.Id == first).Select(task => task.EnvironmentVariables).SingleAsync(Ct);
            var order = new ServerTask
            {
                ServerId = seeded.ServerId,
                Name = ServerTaskNames.ScheduledReboot,
                Operation = OperationKind.ServerReboot,
                EnvironmentVariables = environment
            };
            db.Tasks.Add(order);
            await db.SaveChangesAsync(Ct);
            second = order.Id;
            await db.ServerRebootSchedules.ExecuteUpdateAsync(set => set.SetProperty(schedule => schedule.LastTaskId, second), Ct);
        }

        Assert.Equal(RebootOrderRefusal.NotTheCurrentOrder, await RefusalAsync(seeded.ServerId, second));
        await EndTaskAsync(first, TaskExecutionStatus.Timeout);
        Assert.Equal(RebootOrderRefusal.NotTheCurrentOrder, await RefusalAsync(seeded.ServerId, second));
        await EndTaskAsync(first, TaskExecutionStatus.Failed, TaskFailureCodes.RebootRefused);
        Assert.Equal(RebootOrderRefusal.None, await RefusalAsync(seeded.ServerId, second));
    }

    private async Task<RebootOrderRefusal> RefusalAsync(int serverId, int taskId)
    {
        await using var db = NewContext();
        return (await new ServerRebootScheduleService(new ServerRebootRepository(db), Substitute.For<IAuditService>(), _clock)
            .ConfirmOrderAsync(serverId, taskId, Ct)).Refusal;
    }

    [Fact]
    public async Task AnOrderItsAgentMayNotRun_IsWithdrawnAndSaid()
    {
        var seeded = await SeedAsync();
        var order = (await ScheduleAtAsync(Reboot.AddSeconds(30))).LastTaskId!.Value;
        await using (var db = NewContext())
            await db.Servers.ExecuteUpdateAsync(set => set.SetProperty(server => server.AgentCapabilitiesJson, "[]"), Ct);

        var schedule = await ScheduleAtAsync(Reboot.AddMinutes(1));

        Assert.Equal((RebootScheduleOutcome.Skipped, RebootSkipReason.AgentCannotReboot), (schedule.LastOutcome, schedule.SkipReason));
        await using var read = NewContext();
        var withdrawn = await read.Tasks.AsNoTracking().SingleAsync(task => task.Id == order, Ct);
        Assert.Equal((TaskExecutionStatus.Failed, TaskFailureCodes.AgentIncompatible), (withdrawn.Status, withdrawn.FailureCode));
    }
}
