// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using Aetheus.Back.Components.Audit;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Components.Servers;
using Aetheus.Back.Components.Tasks;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Services;
using Aetheus.Back.Services.DomainEvents;
using Aetheus.Shared.Components.Servers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Environment = Aetheus.Back.Data.Entities.Environment;

namespace Aetheus.Back.Tests.Servers;

/// <summary>
/// User decision of 2026-12-21: the scheduled reboot happens at every occurrence, asked for by the host or not, as soon as
/// what the reboot waits for ends (the steps it cuts since 2026-12-23: <see cref="ServerRebootCutTests"/>). Once an
/// occurrence is due no new stage starts there (a stage only queued never delays the reboot), a production deployment under way goes on to its end, and an occurrence still blocked after 4 hours is skipped
/// with an alert. The real scheduler, confirmation, reader, stage selector and task claim run over an in-memory database
/// and a fake clock.
/// </summary>
public sealed class ServerRebootEveryOccurrenceTests : IDisposable
{
    // Sunday 2026-12-20, 23:00 UTC; 02:05 Paris is 01:05 UTC in December.
    private static readonly DateTimeOffset Evening = new(2026, 12, 20, 23, 0, 0, TimeSpan.Zero);
    private static readonly DateTime Reboot = new(2026, 12, 21, 1, 5, 0, DateTimeKind.Utc);
    private const int NightlyRun = 9;
    private const int DeploymentRun = 10;

    private readonly AppDbContext _db;
    private readonly FakeTimeProvider _clock = new(Evening);
    private readonly IDomainEventDispatcher _events = Substitute.For<IDomainEventDispatcher>();
    private readonly ServerRebootScheduler _scheduler;
    private readonly ServerRebootScheduleService _service;
    private readonly ServerRebootProgressReader _reader;

    public ServerRebootEveryOccurrenceTests()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        _db = new AppDbContext(options);
        var repository = new ServerRebootRepository(_db);
        _scheduler = new ServerRebootScheduler(repository, Substitute.For<ITaskService>(), Substitute.For<IAuditService>(), _clock,
            _events, Substitute.For<IUnexecutableTaskRefuser>(), RebootCutDouble.For(_db, _clock), NullLogger<ServerRebootScheduler>.Instance);
        _service = new ServerRebootScheduleService(repository, Substitute.For<IAuditService>(), _clock);
        _reader = new ServerRebootProgressReader(repository, _clock);
    }

    public void Dispose() => _db.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private void At(DateTime utc) => _clock.SetUtcNow(new DateTimeOffset(utc, TimeSpan.Zero));

    private async Task<int> SeedVpsAsync(bool? rebootRequired = false, bool packageChecked = true)
    {
        var server = new Server
        {
            Name = "vps-01",
            Hostname = "vps-01",
            OrganizationId = 1,
            OsType = OsType.Linux,
            Status = ServerStatus.Online,
            AgentProtocolVersion = AgentProtocol.MaximumSupportedVersion,
            AgentCapabilitiesJson = JsonSerializer.Serialize(Enum.GetValues<OperationKind>()
                .Select(AgentCapabilities.RequiredFor).OfType<string>().Distinct()),
            MachineRebootJson = rebootRequired is null && !packageChecked
                ? null
                : JsonSerializer.Serialize(new MachineRebootDataDto
                {
                    Collected = true,
                    RebootRequired = rebootRequired,
                    CollectedAtUtc = packageChecked ? Evening.UtcDateTime : null,
                    ReceivedAtUtc = packageChecked ? Evening.UtcDateTime : null
                })
        };
        _db.Servers.Add(server);
        await _db.SaveChangesAsync(Ct);
        await _service.SaveAsync(server.Id,
            new SaveServerRebootScheduleRequest { Hour = 2, Minute = 5, TimeZoneId = "Europe/Paris", Enabled = true }, "admin", Ct);
        _db.ChangeTracker.Clear();
        return server.Id;
    }

    private async Task RunSchedulerAtAsync(DateTime utc)
    {
        At(utc);
        await _scheduler.RunOnceAsync(Ct);
        _db.ChangeTracker.Clear();
    }

    private Task<ServerRebootSchedule> ScheduleAsync(int serverId) =>
        _db.ServerRebootSchedules.AsNoTracking().SingleAsync(schedule => schedule.ServerId == serverId, Ct);

    private Task<List<ServerTask>> OrdersAsync(int serverId) =>
        _db.Tasks.AsNoTracking().Where(task => task.ServerId == serverId && task.Operation == OperationKind.ServerReboot)
            .OrderBy(task => task.Id).ToListAsync(Ct);

    private async Task<int> SeedTaskAsync(
        int serverId, string name, TaskExecutionStatus status, int? runId = null, OperationKind operation = OperationKind.PipelineDeploy,
        string? stage = null)
    {
        var step = runId is null || stage is null
            ? null
            : new PipelineStepRun { PipelineRunId = runId.Value, StageName = stage, StepName = name, Status = status, ServerId = serverId };
        var task = new ServerTask
        {
            ServerId = serverId,
            Name = name,
            Status = status,
            Operation = operation,
            PipelineRunId = runId,
            PipelineStepRun = step,
            CreatedAt = Evening.UtcDateTime,
            AssignedAt = status == TaskExecutionStatus.Pending ? null : Evening.UtcDateTime,
            StartedAt = status == TaskExecutionStatus.Pending ? null : Evening.UtcDateTime
        };
        _db.Tasks.Add(task);
        await _db.SaveChangesAsync(Ct);
        _db.ChangeTracker.Clear();
        return task.Id;
    }

    private async Task SetTaskAsync(int taskId, Action<ServerTask> change)
    {
        change(await _db.Tasks.SingleAsync(task => task.Id == taskId, Ct));
        await _db.SaveChangesAsync(Ct);
        _db.ChangeTracker.Clear();
    }

    private Task EndTaskAsync(int taskId, TaskExecutionStatus status = TaskExecutionStatus.Success) => SetTaskAsync(taskId, task =>
    {
        task.Status = status;
        task.CompletedAt = _clock.GetUtcNow().UtcDateTime;
    });

    /// <summary>A run of a deploy pipeline that holds an environment, as the dispatch leaves it once the run's approval is given.</summary>
    private async Task SeedDeploymentAsync(int runId, EnvironmentType type, string environmentName, PipelineStatus status = PipelineStatus.Running)
    {
        var environment = new Environment { Name = environmentName, Type = type };
        _db.Environments.Add(environment);
        _db.PipelineRuns.Add(new PipelineRun
        {
            Id = runId,
            Status = status,
            StartedAt = Evening.UtcDateTime,
            Pipeline = new Pipeline { Name = "aetheus-deploy-prod" }
        });
        await _db.SaveChangesAsync(Ct);
        await new PipelineResourceLockRepository(_db, _clock).TryAcquireAsync(
            runId, [PipelineEnvironmentLockGate.Key(environment.Id)], Ct);
        _db.ChangeTracker.Clear();
    }

    private async Task SetRunStatusAsync(int runId, PipelineStatus status)
    {
        (await _db.PipelineRuns.SingleAsync(run => run.Id == runId, Ct)).Status = status;
        await _db.SaveChangesAsync(Ct);
        _db.ChangeTracker.Clear();
    }

    private async Task<ReadyStageServerResolution> ResolveAsync(int runner, int runId = NightlyRun)
    {
        var targets = Substitute.For<IPipelineRunnerTargetReader>();
        targets.IsExternalImportRunAsync(runId, Arg.Any<CancellationToken>()).Returns(false);
        targets.FindCandidateTargetServerIdsAsync(
                Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<OsType>(),
                Arg.Any<int?>(), Arg.Any<bool>(), Arg.Any<int?>(), Arg.Any<CancellationToken>())
            .Returns([runner]);
        targets.FindOnlineRunnerByIdAsync(runner, Arg.Any<OsType>(), Arg.Any<CancellationToken>())
            .Returns(new OnlineRunner(new Server { Id = runner, Name = "vps-01", Hostname = "vps-01" }, false));
        var selector = new PipelineReadyStageServerSelector(
            targets, new PipelineDispatchServerResolver(targets), NullLogger.Instance, rebootProgress: _reader);
        return await selector.ResolveAsync(runId, "Build", new PipelineStageDefinition { Name = "Build" }, [], 1, false, runner, 7, Ct);
    }

    private async Task<List<string>> ClaimAsync(int serverId, string session = "agent-1")
    {
        var claimed = await new TaskRepository(_db, _clock).ClaimPendingTasksAsync(serverId, 10, session, ct: Ct);
        var names = claimed.ConvertAll(task => task.Name);
        _db.ChangeTracker.Clear();
        return names;
    }

    private List<IDomainEvent> Alerts() =>
        [.. _events.ReceivedCalls().SelectMany(call => call.GetArguments()).OfType<IDomainEvent>()];

    // ---------------------------------------------------------------- decision 1: every occurrence

    [Theory]
    [InlineData(false)]
    [InlineData(null)]
    [InlineData(true)]
    public async Task Every_occurrence_is_ordered_whatever_the_host_asks(bool? rebootRequired)
    {
        var vps = await SeedVpsAsync(rebootRequired);

        await RunSchedulerAtAsync(Reboot.AddSeconds(30));
        Assert.Single(await OrdersAsync(vps));
        Assert.Equal(RebootScheduleOutcome.Ordered, (await ScheduleAsync(vps)).LastOutcome);

        // The next night too.
        await RunSchedulerAtAsync(Reboot.AddDays(1).AddSeconds(30));
        Assert.Equal(2, (await OrdersAsync(vps)).Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_agent_that_sent_no_package_check_is_never_rebooted_blindly(bool reading)
    {
        var vps = reading ? await SeedVpsAsync(false, packageChecked: false) : await SeedVpsAsync(null, packageChecked: false);

        await RunSchedulerAtAsync(Reboot.AddSeconds(30));
        var schedule = await ScheduleAsync(vps);
        Assert.Equal(RebootScheduleOutcome.Postponed, schedule.LastOutcome);
        Assert.Equal(ServerRebootOrder.PackageCheckMissingDetail, schedule.OutcomeDetail);

        await RunSchedulerAtAsync(Reboot.AddHours(4).AddMinutes(1));
        schedule = await ScheduleAsync(vps);
        Assert.Equal(RebootSkipReason.PackageCheckMissing, schedule.SkipReason);
        Assert.Empty(await OrdersAsync(vps));
        Assert.Single(Alerts());
    }

    // ---------------------------------------------------------------- decision 2: running work ends, nothing new starts

    [Fact]
    public async Task A_stage_only_queued_does_not_postpone_the_reboot()
    {
        var vps = await SeedVpsAsync(rebootRequired: true);
        await SeedTaskAsync(vps, "Test - unit", TaskExecutionStatus.Pending, NightlyRun);

        await RunSchedulerAtAsync(Reboot.AddSeconds(30));

        Assert.Single(await OrdersAsync(vps));
    }

    [Fact]
    public async Task A_running_task_postpones_the_reboot_no_new_stage_starts_and_the_next_pass_after_its_end_orders()
    {
        var vps = await SeedVpsAsync(rebootRequired: true);
        var running = await SeedTaskAsync(vps, "Restore - app", TaskExecutionStatus.Running);
        await SeedTaskAsync(vps, "Test - unit", TaskExecutionStatus.Pending, NightlyRun);

        await RunSchedulerAtAsync(Reboot.AddSeconds(30));
        Assert.Equal(RebootScheduleOutcome.Postponed, (await ScheduleAsync(vps)).LastOutcome);
        Assert.Empty(await OrdersAsync(vps));

        // Well past 10 minutes, the server still takes no new stage, for one hour at most.
        foreach (var minutes in new[] { 5, 45, 59 })
        {
            At(Reboot.AddMinutes(minutes));
            Assert.Contains("Restore - app", (await ResolveAsync(vps)).WaitingReason ?? "not held", StringComparison.Ordinal);
            Assert.Empty(await ClaimAsync(vps));
        }

        At(Reboot.AddMinutes(60));
        Assert.Equal(vps, (await ResolveAsync(vps)).Server?.Id);

        await EndTaskAsync(running);
        await RunSchedulerAtAsync(Reboot.AddMinutes(181));
        Assert.Single(await OrdersAsync(vps));
    }

    // ---------------------------------------------------------------- decision 4: 4 hours, then skipped with an alert

    [Fact]
    public async Task A_server_busy_for_more_than_4_hours_is_skipped_with_its_reason_and_an_alert_and_released()
    {
        var vps = await SeedVpsAsync(rebootRequired: true);
        await SeedTaskAsync(vps, "Restore - endless", TaskExecutionStatus.Running);
        await RunSchedulerAtAsync(Reboot.AddSeconds(30));

        await RunSchedulerAtAsync(Reboot.AddHours(4).AddSeconds(-10));
        Assert.Equal(RebootScheduleOutcome.Postponed, (await ScheduleAsync(vps)).LastOutcome);
        Assert.Empty(Alerts());

        await RunSchedulerAtAsync(Reboot.AddHours(4).AddSeconds(50));
        var schedule = await ScheduleAsync(vps);
        Assert.Equal(RebootSkipReason.ServerBusy, schedule.SkipReason);
        Assert.Equal("Restore - endless", schedule.OutcomeDetail);
        var alert = Assert.Single(Alerts());
        Assert.Contains("Restore - endless", alert.ToString(), StringComparison.Ordinal);
        Assert.Equal(vps, (await ResolveAsync(vps)).Server?.Id);
    }

    [Fact]
    public async Task An_occurrence_missed_for_more_than_4_hours_raises_an_alert_and_one_seen_3_hours_late_still_reboots()
    {
        var vps = await SeedVpsAsync(rebootRequired: true);
        await RunSchedulerAtAsync(Reboot.AddHours(3));
        Assert.Single(await OrdersAsync(vps));

        await RunSchedulerAtAsync(Reboot.AddDays(1).AddHours(5));
        Assert.Equal(RebootSkipReason.Missed, (await ScheduleAsync(vps)).SkipReason);
        Assert.Single(Alerts());
    }

    // ---------------------------------------------------------------- B2: a late reboot still holds

    [Theory]
    [InlineData(59)]
    [InlineData(200)]
    public async Task A_late_order_holds_until_the_host_is_back(int minutesLate)
    {
        var vps = await SeedVpsAsync(rebootRequired: true);
        var running = await SeedTaskAsync(vps, "Restore - app", TaskExecutionStatus.Running);
        await RunSchedulerAtAsync(Reboot.AddSeconds(30));
        for (var minute = 30; minute < minutesLate; minute += 30)
            await RunSchedulerAtAsync(Reboot.AddMinutes(minute));
        await EndTaskAsync(running);
        var orderedAt = Reboot.AddMinutes(minutesLate);
        await RunSchedulerAtAsync(orderedAt);
        Assert.Single(await OrdersAsync(vps));

        At(orderedAt.AddMinutes(4));
        Assert.NotNull(await _reader.FindRebootWaitAsync(vps, Ct));

        await TakeAsync((await OrdersAsync(vps))[0].Id, orderedAt.AddSeconds(5));
        await SayAsync(vps, HostRebootVerdict.Yes, orderedAt.AddMinutes(5));
        At(orderedAt.AddMinutes(5));
        Assert.Null(await _reader.FindRebootWaitAsync(vps, Ct));
    }

    // ---------------------------------------------------------------- B3: no hold survives a refusal

    private async Task<int> OrderedAsync(int vps)
    {
        await RunSchedulerAtAsync(Reboot.AddSeconds(30));
        return Assert.Single(await OrdersAsync(vps)).Id;
    }

    private Task TakeAsync(int orderId, DateTime at) => SetTaskAsync(orderId, task =>
    {
        task.Status = TaskExecutionStatus.Running;
        task.AssignedAt = at;
        task.AssignedAgentSessionId = "agent-1";
    });

    /// <summary>What a new agent process says of its host, as its heartbeat writes it.</summary>
    private async Task SayAsync(int vps, HostRebootVerdict hostRebooted, DateTime at)
    {
        await new ServerHeartbeatRepository(_db).SettleScheduledRebootAsync(vps, hostRebooted, "agent-2", at, Ct);
        await _db.SaveChangesAsync(Ct);
        _db.ChangeTracker.Clear();
    }

    private Task RefuseAsync(int orderId, RebootOrderRefusal refusal) => SetTaskAsync(orderId, task =>
    {
        task.Status = TaskExecutionStatus.Failed;
        task.FailureCode = TaskFailureCodes.RebootRefused;
        task.FailureReason = refusal.ToString();
        task.CompletedAt = _clock.GetUtcNow().UtcDateTime;
    });

    [Theory]
    [InlineData(RebootOrderRefusal.NotTheCurrentOrder)]
    [InlineData(RebootOrderRefusal.Expired)]
    [InlineData(RebootOrderRefusal.PackagesInterrupted)]
    public async Task A_refused_order_releases_the_server_at_once(RebootOrderRefusal refusal)
    {
        var vps = await SeedVpsAsync(rebootRequired: true);
        var order = await OrderedAsync(vps);
        At(Reboot.AddSeconds(40));
        Assert.NotNull(await _reader.FindRebootWaitAsync(vps, Ct));

        await RefuseAsync(order, refusal);

        Assert.Null(await _reader.FindRebootWaitAsync(vps, Ct));
        Assert.Equal(vps, (await ResolveAsync(vps)).Server?.Id);
    }

    [Theory]
    [InlineData(TaskExecutionStatus.Failed)]
    [InlineData(TaskExecutionStatus.Cancelled)]
    public async Task An_order_that_failed_or_was_cancelled_releases_the_server_at_once(TaskExecutionStatus status)
    {
        var vps = await SeedVpsAsync(rebootRequired: true);
        await EndTaskAsync(await OrderedAsync(vps), status);

        Assert.Null(await _reader.FindRebootWaitAsync(vps, Ct));
    }

    [Fact]
    public async Task An_order_refused_because_the_server_was_busy_is_ordered_again_once_it_is_idle()
    {
        var vps = await SeedVpsAsync(rebootRequired: true);
        var order = await OrderedAsync(vps);
        var running = await SeedTaskAsync(vps, "Restore - app", TaskExecutionStatus.Running);
        Assert.Equal(RebootOrderRefusal.ServerBusy, (await _service.ConfirmOrderAsync(vps, order, Ct)).Refusal);
        await RefuseAsync(order, RebootOrderRefusal.ServerBusy);

        await RunSchedulerAtAsync(Reboot.AddMinutes(2));
        var schedule = await ScheduleAsync(vps);
        Assert.Equal(RebootScheduleOutcome.Postponed, schedule.LastOutcome);
        Assert.Equal("Restore - app", schedule.OutcomeDetail);

        await EndTaskAsync(running);
        await RunSchedulerAtAsync(Reboot.AddMinutes(3));
        Assert.Equal(2, (await OrdersAsync(vps)).Count);
    }

    // ---------------------------------------------------------------- decision 4: what ends a hold

    [Fact]
    public async Task An_agent_only_restart_is_not_the_reboot_and_does_not_hide_the_reboot_that_came_before_it()
    {
        var vps = await SeedVpsAsync(rebootRequired: true);
        var order = await OrderedAsync(vps);
        At(Reboot.AddMinutes(2));

        // Said before the order was taken: an earlier restart.
        await SayAsync(vps, HostRebootVerdict.No, Reboot.AddMinutes(1));
        Assert.NotNull(await _reader.FindRebootWaitAsync(vps, Ct));

        await TakeAsync(order, Reboot.AddMinutes(1).AddSeconds(5));
        await SayAsync(vps, HostRebootVerdict.Yes, Reboot.AddMinutes(3));
        await SayAsync(vps, HostRebootVerdict.No, Reboot.AddMinutes(4));
        Assert.Equal(RebootScheduleOutcome.Rebooted, (await ScheduleAsync(vps)).LastOutcome);
        At(Reboot.AddMinutes(4));
        Assert.Null(await _reader.FindRebootWaitAsync(vps, Ct));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_schedule_changed_or_disabled_after_the_order_releases_the_server(bool enabled)
    {
        var vps = await SeedVpsAsync(rebootRequired: true);
        await OrderedAsync(vps);
        At(Reboot.AddMinutes(1));
        Assert.NotNull(await _reader.FindRebootWaitAsync(vps, Ct));

        await _service.SaveAsync(vps,
            new SaveServerRebootScheduleRequest { Hour = 4, Minute = 0, TimeZoneId = "Europe/Paris", Enabled = enabled }, "admin", Ct);

        Assert.Null(await _reader.FindRebootWaitAsync(vps, Ct));
    }

    // ---------------------------------------------------------------- decision 3: a production deployment goes on to its end

    [Theory]
    [InlineData(PipelineStatus.Running)]
    [InlineData(PipelineStatus.WaitingForApproval)]
    public async Task A_production_deployment_under_way_postpones_the_reboot_even_between_two_stages_and_keeps_its_own_stages(
        PipelineStatus status)
    {
        var vps = await SeedVpsAsync(rebootRequired: true);
        await SeedDeploymentAsync(DeploymentRun, EnvironmentType.Production, "prod", status);
        // Up is over, its Confirm waits for the approval: nothing runs on the server at this instant.
        await SeedTaskAsync(vps, "Start the new colour", TaskExecutionStatus.Success, DeploymentRun, stage: "Up");

        await RunSchedulerAtAsync(Reboot.AddSeconds(30));
        var schedule = await ScheduleAsync(vps);
        Assert.Equal(RebootScheduleOutcome.Postponed, schedule.LastOutcome);
        Assert.Contains("aetheus-deploy-prod", schedule.OutcomeDetail, StringComparison.Ordinal);

        // Its next stage is dispatched and handed to the agent; another run's is not.
        Assert.Equal(vps, (await ResolveAsync(vps, DeploymentRun)).Server?.Id);
        Assert.Null((await ResolveAsync(vps)).Server);
        await SeedTaskAsync(vps, "Test - unit", TaskExecutionStatus.Pending, NightlyRun);
        var confirm = await SeedTaskAsync(vps, "Confirm the new colour", TaskExecutionStatus.Pending, DeploymentRun, stage: "Confirm");
        Assert.Equal(["Confirm the new colour"], await ClaimAsync(vps));

        await EndTaskAsync(confirm);
        await SetRunStatusAsync(DeploymentRun, PipelineStatus.Success);
        await RunSchedulerAtAsync(Reboot.AddMinutes(8));
        Assert.Single(await OrdersAsync(vps));
    }

    [Fact]
    public async Task The_agent_is_refused_the_reboot_while_a_production_deployment_is_under_way()
    {
        var vps = await SeedVpsAsync(rebootRequired: true);
        var order = await OrderedAsync(vps);
        await SeedDeploymentAsync(DeploymentRun, EnvironmentType.Development, "Production");
        await SeedTaskAsync(vps, "Start the new colour", TaskExecutionStatus.Success, DeploymentRun, stage: "Up");

        Assert.Equal(RebootOrderRefusal.ServerBusy, (await _service.ConfirmOrderAsync(vps, order, Ct)).Refusal);
    }

    [Theory]
    [InlineData(EnvironmentType.Staging, "qa", "Up", TaskExecutionStatus.Success)]
    [InlineData(EnvironmentType.Production, "prod", "System:Prepare", TaskExecutionStatus.Success)]
    [InlineData(EnvironmentType.Production, "prod", "Up", TaskExecutionStatus.Pending)]
    public async Task What_is_not_a_production_deployment_already_started_on_the_server_does_not_postpone_the_reboot(
        EnvironmentType type, string environment, string stage, TaskExecutionStatus status)
    {
        var vps = await SeedVpsAsync(rebootRequired: true);
        await SeedDeploymentAsync(DeploymentRun, type, environment);
        await SeedTaskAsync(vps, "step", status, DeploymentRun, stage: stage);

        await RunSchedulerAtAsync(Reboot.AddSeconds(30));

        Assert.Single(await OrdersAsync(vps));
    }

    // ---------------------------------------------------------------- decision 5: nothing starts between the confirmation and the shutdown

    [Fact]
    public async Task While_a_reboot_is_ordered_the_agent_is_handed_the_order_alone_then_nothing_until_the_host_is_back()
    {
        var vps = await SeedVpsAsync(rebootRequired: true);
        var order = await OrderedAsync(vps);
        await SeedTaskAsync(vps, "Test - unit", TaskExecutionStatus.Pending, NightlyRun);
        await SeedTaskAsync(vps, "Backup - app", TaskExecutionStatus.Pending);
        await SeedTaskAsync(vps, "Agent update", TaskExecutionStatus.Pending, operation: OperationKind.AgentSelfUpdate);

        Assert.Equal([ServerTaskNames.ScheduledReboot], await ClaimAsync(vps));
        Assert.Equal(RebootOrderRefusal.None, (await _service.ConfirmOrderAsync(vps, order, Ct)).Refusal);
        Assert.Empty(await ClaimAsync(vps));
        await EndTaskAsync(order);
        At(Reboot.AddMinutes(1));
        Assert.Empty(await ClaimAsync(vps));

        // Nobody reported a reboot: the work is handed out again past the bound, never lost.
        At(Reboot.AddMinutes(12));
        Assert.Equal(["Agent update"], await ClaimAsync(vps));
    }

    [Fact]
    public async Task While_the_reboot_only_waits_a_server_action_is_still_handed_out_a_queued_stage_is_not()
    {
        var vps = await SeedVpsAsync(rebootRequired: true);
        await SeedTaskAsync(vps, "Restore - app", TaskExecutionStatus.Running);
        await SeedTaskAsync(vps, "Test - unit", TaskExecutionStatus.Pending, NightlyRun);
        await SeedTaskAsync(vps, "Collect artifacts", TaskExecutionStatus.Pending, NightlyRun, OperationKind.PipelineCollectArtifacts);
        await SeedTaskAsync(vps, "Backup - app", TaskExecutionStatus.Pending);
        await RunSchedulerAtAsync(Reboot.AddSeconds(30));

        // The artifacts of the step that just ended are its own end, not a new stage.
        Assert.Equal(["Collect artifacts", "Backup - app"], (await ClaimAsync(vps)).OrderDescending());
    }

    [Fact]
    public async Task An_artifact_collection_still_queued_is_cut_with_its_run()
    {
        var vps = await SeedVpsAsync(rebootRequired: true);
        await SeedTaskAsync(vps, "Collect artifacts", TaskExecutionStatus.Pending, NightlyRun, OperationKind.PipelineCollectArtifacts);

        await RunSchedulerAtAsync(Reboot.AddSeconds(30));

        Assert.Single(await OrdersAsync(vps));
        Assert.Equal(TaskExecutionStatus.Cancelled, (await _db.Tasks.SingleAsync(task => task.Name == "Collect artifacts", Ct)).Status);
    }

    // ---------------------------------------------------------------- B1: the run is woken although a sibling stage runs

    private static PipelineRun Run(int id, string? waitingReason, bool withSibling)
    {
        var run = new PipelineRun
        {
            Id = id,
            PipelineId = 5,
            Status = PipelineStatus.Running,
            StartedAt = Evening.UtcDateTime,
            WaitingReason = waitingReason
        };
        run.StepRuns.Add(new PipelineStepRun { StageName = "Build", StepName = "build", Status = TaskExecutionStatus.Pending });
        if (withSibling)
        {
            run.StepRuns.Add(new PipelineStepRun { StageName = "Sibling", StepName = "sibling", Status = TaskExecutionStatus.Running });
            run.Tasks.Add(new ServerTask { ServerId = 99, Name = "sibling", Status = TaskExecutionStatus.Running });
        }
        return run;
    }

    [Fact]
    public async Task A_run_whose_stage_waits_for_a_reboot_is_woken_beside_its_running_sibling_and_is_never_called_stuck()
    {
        var vps = await SeedVpsAsync(rebootRequired: true);
        await OrderedAsync(vps);
        At(Reboot.AddMinutes(1));
        var held = (await ResolveAsync(vps)).WaitingReason;
        Assert.NotNull(held);
        _db.PipelineRuns.AddRange(
            Run(1, held, withSibling: true),
            // The same run waiting for something else: its sibling's completion drives it, as before.
            Run(2, "Stage 'Build' waits for a configured pipeline runner to come back online.", withSibling: true),
            // Held alone for hours: nothing in flight, but not stuck.
            Run(3, held, withSibling: false),
            Run(4, null, withSibling: false));
        await _db.SaveChangesAsync(Ct);
        var lifecycle = new PipelineLifecycleRepository(_db, _clock);

        Assert.Equal([1, 3, 4], (await lifecycle.GetStalledSchedulableRunIdsAsync(Reboot, Ct)).Order());
        Assert.Equal([4], await lifecycle.GetStuckRunningRunIdsAsync(Reboot, Ct));
    }
}
