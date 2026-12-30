// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using Aetheus.Back.Components.Audit;
using Aetheus.Back.Components.Servers;
using Aetheus.Back.Components.Tasks;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Services.DomainEvents;
using Aetheus.Shared.Components.Servers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace Aetheus.Back.Tests.Servers;

/// <summary>
/// O-36: the system updates ordered a little before a scheduled reboot, and how the reboot of the same occurrence uses
/// them, over the real repositories and an in-memory database (the decisions are exercised, not the SQL), with a fake
/// clock. Nothing is sent to any agent: the order is a row and a substituted queue notification.
/// </summary>
public sealed class ServerSystemUpdateSchedulerTests : IDisposable
{
    // Saturday 2026-11-07; Paris is UTC+1 in November, so the 02:05 Paris reboot is at 01:05 UTC.
    private static readonly DateTime Occurrence = new(2026, 11, 7, 1, 5, 0, DateTimeKind.Utc);

    private readonly AppDbContext _db;
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 11, 7, 0, 0, 0, TimeSpan.Zero));
    private readonly ITaskService _tasks = Substitute.For<ITaskService>();
    private readonly IAuditService _audit = Substitute.For<IAuditService>();
    private readonly IDomainEventDispatcher _events = Substitute.For<IDomainEventDispatcher>();
    private readonly ServerSystemUpdateScheduler _updates;
    private readonly ServerRebootScheduler _reboots;
    private readonly ServerRebootScheduleService _service;

    public ServerSystemUpdateSchedulerTests()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        _db = new AppDbContext(options);
        var repository = new ServerRebootRepository(_db);
        _updates = new ServerSystemUpdateScheduler(repository, _tasks, _audit, _clock,
            Options.Create(new ServerSystemUpdateOptions { LeadMinutes = 15 }), new RecordingLogger<ServerSystemUpdateScheduler>());
        _reboots = new ServerRebootScheduler(repository, _tasks, _audit, _clock, _events, Substitute.For<IUnexecutableTaskRefuser>(), RebootCutDouble.For(_db, _clock),
            new RecordingLogger<ServerRebootScheduler>());
        _service = new ServerRebootScheduleService(repository, _audit, _clock);
    }

    public void Dispose() => _db.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private void At(int hour, int minute) => _clock.SetUtcNow(new DateTimeOffset(2026, 11, 7, hour, minute, 0, TimeSpan.Zero));

    /// <param name="capabilities">What the agent announces: a Linux agent with the update grant by default.</param>
    private async Task<int> SeedAsync(
        string capabilities = $"[\"{AgentCapabilities.HostReboot}\",\"{AgentCapabilities.HostSystemUpdate}\"]",
        bool? rebootRequired = false)
    {
        var server = new Server
        {
            Name = "vps-1",
            Hostname = "vps-1",
            OrganizationId = 1,
            Status = ServerStatus.Online,
            AgentCapabilitiesJson = capabilities,
            MachineRebootJson = rebootRequired is null
                ? null
                : JsonSerializer.Serialize(new MachineRebootDataDto
                {
                    // A clean package check of an O-36 agent, taken before the night's updates.
                    Collected = true,
                    RebootRequired = rebootRequired,
                    CollectedAtUtc = new DateTime(2026, 11, 7, 0, 0, 0, DateTimeKind.Utc),
                    ReceivedAtUtc = new DateTime(2026, 11, 7, 0, 0, 0, DateTimeKind.Utc)
                })
        };
        _db.Servers.Add(server);
        await _db.SaveChangesAsync(Ct);
        await _service.SaveAsync(server.Id,
            new SaveServerRebootScheduleRequest { Hour = 2, Minute = 5, TimeZoneId = "Europe/Paris", Enabled = true }, "admin", Ct);
        _db.ChangeTracker.Clear();
        return server.Id;
    }

    private Task<List<ServerTask>> OrdersAsync(int serverId, OperationKind kind = OperationKind.SystemUpdateBeforeReboot) =>
        _db.Tasks.AsNoTracking().Where(task => task.ServerId == serverId && task.Operation == kind).ToListAsync(Ct);

    private Task<ServerRebootSchedule> ScheduleAsync(int serverId) =>
        _db.ServerRebootSchedules.AsNoTracking().SingleAsync(schedule => schedule.ServerId == serverId, Ct);

    private async Task<int> SeedTaskAsync(int serverId, TaskExecutionStatus status, int? runId = null, string name = "Build - web")
    {
        var task = new ServerTask { ServerId = serverId, Name = name, Status = status, Operation = OperationKind.PipelineDeploy, PipelineRunId = runId };
        _db.Tasks.Add(task);
        await _db.SaveChangesAsync(Ct);
        _db.ChangeTracker.Clear();
        return task.Id;
    }

    private async Task<int> SeedRunAsync(PipelineStatus status, DateTime? heldUntil = null)
    {
        var pipeline = new Pipeline { Name = "atlas-candidate" };
        _db.Pipelines.Add(pipeline);
        await _db.SaveChangesAsync(Ct);
        var run = new PipelineRun { PipelineId = pipeline.Id, Status = status, HeldUntilUtc = heldUntil };
        _db.PipelineRuns.Add(run);
        await _db.SaveChangesAsync(Ct);
        _db.ChangeTracker.Clear();
        return run.Id;
    }

    private async Task<int> OrderTheUpdateAsync(int serverId)
    {
        At(0, 55);
        await _updates.RunOnceAsync(Ct);
        return Assert.Single(await OrdersAsync(serverId)).Id;
    }

    private async Task SetTaskStatusAsync(int taskId, TaskExecutionStatus status)
    {
        var task = await _db.Tasks.SingleAsync(t => t.Id == taskId, Ct);
        task.Status = status;
        await _db.SaveChangesAsync(Ct);
        _db.ChangeTracker.Clear();
    }

    [Fact]
    public async Task Nothing_is_ordered_before_the_lead_window()
    {
        var serverId = await SeedAsync();
        At(0, 49); // 16 minutes before the 01:05 UTC reboot, the lead time is 15

        await _updates.RunOnceAsync(Ct);

        Assert.Empty(await OrdersAsync(serverId));
        Assert.Equal(SystemUpdateOutcome.None, (await ScheduleAsync(serverId)).UpdateOutcome);
    }

    [Fact]
    public async Task The_update_is_ordered_once_inside_the_lead_window_with_the_reboot_as_its_deadline()
    {
        var serverId = await SeedAsync();
        At(0, 51);

        await _updates.RunOnceAsync(Ct);
        await _updates.RunOnceAsync(Ct);

        var order = Assert.Single(await OrdersAsync(serverId));
        var env = JsonSerializer.Deserialize<Dictionary<string, string>>(order.EnvironmentVariables)!;
        Assert.Equal(Occurrence, DateTime.Parse(env[ServerSystemUpdateOrder.NotAfterEnvVar]).ToUniversalTime());
        Assert.Equal(Occurrence, DateTime.Parse(env[ServerSystemUpdateOrder.OccurrenceEnvVar]).ToUniversalTime());
        Assert.Equal(ServerSystemUpdateOrder.TimeoutSeconds, order.TimeoutSeconds);
        Assert.Equal(ServerTaskNames.SystemUpdateBeforeReboot, order.Name);
        var schedule = await ScheduleAsync(serverId);
        Assert.Equal(SystemUpdateOutcome.Ordered, schedule.UpdateOutcome);
        Assert.Equal(order.Id, schedule.UpdateTaskId);
        Assert.Equal(Occurrence, schedule.UpdateOccurrenceUtc);
        await _tasks.Received(1).NotifyTaskQueuedAsync(Arg.Is<ServerTask>(task => task.Id == order.Id), null, Arg.Any<CancellationToken>());
        await _audit.Received(1).LogAsync("ServerSystemUpdateOrdered", "ServerReboot", serverId, Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_running_stage_makes_the_update_wait_then_it_is_ordered_once_the_server_is_idle()
    {
        var serverId = await SeedAsync();
        var stage = await SeedTaskAsync(serverId, TaskExecutionStatus.Running, name: "Deploy - web");
        At(0, 52);

        await _updates.RunOnceAsync(Ct);

        Assert.Empty(await OrdersAsync(serverId));
        var waiting = await ScheduleAsync(serverId);
        Assert.Equal(SystemUpdateOutcome.Waiting, waiting.UpdateOutcome);
        Assert.Equal("Deploy - web", waiting.UpdateDetail);

        await SetTaskStatusAsync(stage, TaskExecutionStatus.Success);
        At(0, 58);
        await _updates.RunOnceAsync(Ct);

        Assert.Single(await OrdersAsync(serverId));
        Assert.Equal(SystemUpdateOutcome.Ordered, (await ScheduleAsync(serverId)).UpdateOutcome);
    }

    [Fact]
    public async Task A_run_that_already_used_the_server_and_is_not_over_holds_it()
    {
        var serverId = await SeedAsync();
        var runId = await SeedRunAsync(PipelineStatus.WaitingForApproval);
        await SeedTaskAsync(serverId, TaskExecutionStatus.Success, runId);
        At(0, 52);

        await _updates.RunOnceAsync(Ct);

        Assert.Empty(await OrdersAsync(serverId));
        var schedule = await ScheduleAsync(serverId);
        Assert.Equal(SystemUpdateOutcome.Waiting, schedule.UpdateOutcome);
        Assert.Equal($"run {runId} of atlas-candidate", schedule.UpdateDetail);
    }

    [Fact]
    public async Task A_finished_run_does_not_hold_the_server()
    {
        var serverId = await SeedAsync();
        var runId = await SeedRunAsync(PipelineStatus.Success);
        await SeedTaskAsync(serverId, TaskExecutionStatus.Success, runId);
        At(0, 52);

        await _updates.RunOnceAsync(Ct);

        Assert.Single(await OrdersAsync(serverId));
    }

    [Fact]
    public async Task A_run_held_for_a_reboot_window_or_busy_on_another_server_does_not_hold_this_one()
    {
        // Orchestrator decision (b) of 2026-12-13: the hold is scoped to the server. A run held for a window dispatches
        // nothing before the reboot, and a run going on elsewhere has nothing on this server.
        var serverId = await SeedAsync();
        var other = new Server { Name = "vps-2", Hostname = "vps-2", OrganizationId = 1, Status = ServerStatus.Online };
        _db.Servers.Add(other);
        await _db.SaveChangesAsync(Ct);
        await SeedRunAsync(PipelineStatus.Pending, heldUntil: Occurrence.AddMinutes(15));
        var elsewhere = await SeedRunAsync(PipelineStatus.Running);
        await SeedTaskAsync(other.Id, TaskExecutionStatus.Success, elsewhere);
        At(0, 52);

        await _updates.RunOnceAsync(Ct);

        Assert.Single(await OrdersAsync(serverId));
        Assert.Equal(SystemUpdateOutcome.Ordered, (await ScheduleAsync(serverId)).UpdateOutcome);
    }

    [Fact]
    public async Task A_task_still_queued_on_the_server_makes_the_update_wait()
    {
        var serverId = await SeedAsync();
        await SeedTaskAsync(serverId, TaskExecutionStatus.Pending, name: "Build - web");
        At(0, 52);

        await _updates.RunOnceAsync(Ct);

        Assert.Empty(await OrdersAsync(serverId));
        Assert.Equal("Build - web", (await ScheduleAsync(serverId)).UpdateDetail);
    }

    [Fact]
    public async Task An_order_that_ends_without_a_report_says_so_and_a_late_report_still_lands()
    {
        var serverId = await SeedAsync();
        var update = await OrderTheUpdateAsync(serverId);
        await SetTaskStatusAsync(update, TaskExecutionStatus.Timeout);
        At(0, 58);

        await _updates.RunOnceAsync(Ct);

        var schedule = await ScheduleAsync(serverId);
        Assert.Equal(SystemUpdateOutcome.NoReport, schedule.UpdateOutcome);
        Assert.Equal(update, schedule.UpdateTaskId);
        Assert.DoesNotContain(await OrdersAsync(serverId), task => task.Id != update);

        Assert.True(await _service.RecordUpdateResultAsync(serverId, update,
            new SystemUpdateResultDto { Outcome = SystemUpdateOutcome.Succeeded, UpgradedPackages = 2, ExitCode = 0 }, Ct));
        Assert.Equal(SystemUpdateOutcome.Succeeded, (await ScheduleAsync(serverId)).UpdateOutcome);
    }

    [Fact]
    public async Task The_reboot_waits_while_the_host_says_packages_are_being_installed()
    {
        var serverId = await SeedAsync(rebootRequired: true);
        var server = await _db.Servers.SingleAsync(s => s.Id == serverId, Ct);
        server.MachineRebootJson = JsonSerializer.Serialize(new MachineRebootDataDto
        {
            Collected = true,
            RebootRequired = true,
            PackageActivity = "aetheus-system-update.service is running"
        });
        await _db.SaveChangesAsync(Ct);
        _db.ChangeTracker.Clear();
        At(1, 5);

        await _reboots.RunOnceAsync(Ct);

        Assert.Empty(await OrdersAsync(serverId, OperationKind.ServerReboot));
        var schedule = await ScheduleAsync(serverId);
        Assert.Equal(RebootScheduleOutcome.Postponed, schedule.LastOutcome);
        Assert.Equal("aetheus-system-update.service is running", schedule.OutcomeDetail);
    }

    [Theory]
    [InlineData("[\"shell.execute\"]")] // a Windows agent: it never announces the grant (no sudoers on Windows)
    [InlineData($"[\"{AgentCapabilities.HostReboot}\"]")] // a Linux agent installed before O-36
    [InlineData(null)] // an agent that never reported
    public async Task An_agent_without_the_update_grant_is_never_ordered_anything(string? capabilities)
    {
        var serverId = await SeedAsync(capabilities: capabilities!);
        At(0, 55);

        await _updates.RunOnceAsync(Ct);

        Assert.Empty(await OrdersAsync(serverId));
        Assert.Equal(SystemUpdateOutcome.None, (await ScheduleAsync(serverId)).UpdateOutcome);
    }

    [Fact]
    public async Task A_server_busy_over_the_whole_lead_window_skips_the_update_at_the_reboot_time()
    {
        var serverId = await SeedAsync();
        await SeedTaskAsync(serverId, TaskExecutionStatus.Running, name: "Deploy - web");
        At(0, 52);
        await _updates.RunOnceAsync(Ct);

        At(1, 5);
        await _updates.RunOnceAsync(Ct);

        Assert.Empty(await OrdersAsync(serverId));
        var schedule = await ScheduleAsync(serverId);
        Assert.Equal(SystemUpdateOutcome.Skipped, schedule.UpdateOutcome);
        Assert.Equal(Occurrence, schedule.UpdateOccurrenceUtc);
        Assert.Equal("Deploy - web", schedule.UpdateDetail);
        await _audit.Received(1).LogAsync("ServerSystemUpdateSkipped", "ServerReboot", serverId, Arg.Any<string>(), Arg.Any<CancellationToken>());

        // The skip is final for that occurrence: the next pass orders nothing for it.
        At(1, 6);
        await _updates.RunOnceAsync(Ct);
        Assert.Empty(await OrdersAsync(serverId));
    }

    [Fact]
    public async Task The_reboot_waits_for_an_update_still_in_flight_instead_of_reading_an_old_need()
    {
        var serverId = await SeedAsync(rebootRequired: false);
        var update = await OrderTheUpdateAsync(serverId);
        await SetTaskStatusAsync(update, TaskExecutionStatus.Running);

        At(1, 5);
        await _reboots.RunOnceAsync(Ct);

        Assert.Empty(await OrdersAsync(serverId, OperationKind.ServerReboot));
        var schedule = await ScheduleAsync(serverId);
        Assert.Equal(RebootScheduleOutcome.Postponed, schedule.LastOutcome);
        Assert.Equal(ServerTaskNames.SystemUpdateBeforeReboot, schedule.OutcomeDetail);
    }

    [Fact]
    public async Task An_update_that_reports_a_reboot_need_makes_the_reboot_follow_before_the_next_heartbeat()
    {
        var serverId = await SeedAsync(rebootRequired: false);
        var update = await OrderTheUpdateAsync(serverId);
        await SetTaskStatusAsync(update, TaskExecutionStatus.Success);

        Assert.True(await _service.RecordUpdateResultAsync(serverId, update, new SystemUpdateResultDto
        {
            Outcome = SystemUpdateOutcome.Succeeded,
            UpgradedPackages = 12,
            ExitCode = 0,
            RebootRequired = true
        }, Ct));
        At(1, 5);
        await _reboots.RunOnceAsync(Ct);

        Assert.Single(await OrdersAsync(serverId, OperationKind.ServerReboot));
        Assert.Equal(RebootScheduleOutcome.Ordered, (await ScheduleAsync(serverId)).LastOutcome);
    }

    [Fact]
    public async Task A_failed_update_leaves_the_reboot_decision_to_a_host_reading_taken_after_it()
    {
        var serverId = await SeedAsync(rebootRequired: true);
        var update = await OrderTheUpdateAsync(serverId);
        await SetTaskStatusAsync(update, TaskExecutionStatus.Failed);
        Assert.True(await _service.RecordUpdateResultAsync(serverId, update, new SystemUpdateResultDto
        {
            Outcome = SystemUpdateOutcome.Failed,
            ExitCode = 100,
            Detail = "E: Could not get lock",
            RebootRequired = true
        }, Ct));

        At(1, 5);
        await _reboots.RunOnceAsync(Ct);

        // O-36 (M1): no reading taken after the failure yet, so no reboot on top of a possibly broken dpkg.
        Assert.Empty(await OrdersAsync(serverId, OperationKind.ServerReboot));

        var server = await _db.Servers.SingleAsync(s => s.Id == serverId, Ct);
        server.MachineRebootJson = JsonSerializer.Serialize(new MachineRebootDataDto
        {
            Collected = true,
            RebootRequired = true,
            CollectedAtUtc = new DateTime(2026, 11, 7, 1, 6, 0, DateTimeKind.Utc),
            ReceivedAtUtc = new DateTime(2026, 11, 7, 1, 6, 0, DateTimeKind.Utc)
        });
        await _db.SaveChangesAsync(Ct);
        _db.ChangeTracker.Clear();
        At(1, 7);
        await _reboots.RunOnceAsync(Ct);

        Assert.Single(await OrdersAsync(serverId, OperationKind.ServerReboot));
    }

    [Fact]
    public async Task A_success_is_recorded_and_shown_with_its_time_and_package_count()
    {
        var serverId = await SeedAsync();
        var update = await OrderTheUpdateAsync(serverId);
        At(0, 58);

        Assert.True(await _service.RecordUpdateResultAsync(serverId, update,
            new SystemUpdateResultDto { Outcome = SystemUpdateOutcome.Succeeded, UpgradedPackages = 7, ExitCode = 0 }, Ct));

        var dto = (await _service.GetAsync(serverId, canManage: true, Ct))!;
        Assert.Equal(SystemUpdateOutcome.Succeeded, dto.UpdateOutcome);
        Assert.Equal(7, dto.UpdatePackageCount);
        Assert.Equal(0, dto.UpdateExitCode);
        Assert.Equal(new DateTime(2026, 11, 7, 0, 58, 0, DateTimeKind.Utc), dto.UpdateAtUtc);
        Assert.True(dto.AgentCanUpdate);
        await _audit.Received(1).LogAsync("ServerSystemUpdateReported", "ServerReboot", serverId,
            Arg.Is<string>(details => details.Contains("Succeeded, 7 package(s), exit 0", StringComparison.Ordinal)), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_failure_keeps_its_exit_code_and_the_tail_of_its_output()
    {
        var serverId = await SeedAsync();
        var update = await OrderTheUpdateAsync(serverId);
        var longOutput = new string('x', ServerSystemUpdateOrder.OutputTailMaxLength + 500) + "END";

        Assert.True(await _service.RecordUpdateResultAsync(serverId, update,
            new SystemUpdateResultDto { Outcome = SystemUpdateOutcome.Failed, ExitCode = 100, Detail = longOutput }, Ct));

        var schedule = await ScheduleAsync(serverId);
        Assert.Equal(SystemUpdateOutcome.Failed, schedule.UpdateOutcome);
        Assert.Equal(100, schedule.UpdateExitCode);
        Assert.Null(schedule.UpdatePackageCount);
        Assert.Equal(ServerSystemUpdateOrder.OutputTailMaxLength, schedule.UpdateDetail!.Length);
        Assert.EndsWith("END", schedule.UpdateDetail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_result_for_another_server_or_an_old_order_is_refused_and_changes_nothing()
    {
        var serverId = await SeedAsync();
        var update = await OrderTheUpdateAsync(serverId);
        var otherServer = new Server { Name = "vps-2", Hostname = "vps-2", OrganizationId = 1, Status = ServerStatus.Online };
        _db.Servers.Add(otherServer);
        await _db.SaveChangesAsync(Ct);
        var unrelated = await SeedTaskAsync(serverId, TaskExecutionStatus.Success);
        var result = new SystemUpdateResultDto { Outcome = SystemUpdateOutcome.Succeeded, UpgradedPackages = 1, ExitCode = 0 };

        Assert.False(await _service.RecordUpdateResultAsync(otherServer.Id, update, result, Ct));
        Assert.False(await _service.RecordUpdateResultAsync(serverId, unrelated, result, Ct));
        Assert.False(await _service.RecordUpdateResultAsync(serverId, 999_999, result, Ct));

        Assert.Equal(SystemUpdateOutcome.Ordered, (await ScheduleAsync(serverId)).UpdateOutcome);
    }

    [Theory]
    [InlineData(SystemUpdateOutcome.None)]
    [InlineData(SystemUpdateOutcome.Ordered)]
    [InlineData(SystemUpdateOutcome.Waiting)]
    public async Task An_agent_cannot_report_a_state_only_the_scheduler_sets(SystemUpdateOutcome outcome)
    {
        var serverId = await SeedAsync();
        var update = await OrderTheUpdateAsync(serverId);

        await Assert.ThrowsAsync<Aetheus.Back.Exceptions.BadRequestException>(() =>
            _service.RecordUpdateResultAsync(serverId, update, new SystemUpdateResultDto { Outcome = outcome }, Ct));
    }
}
