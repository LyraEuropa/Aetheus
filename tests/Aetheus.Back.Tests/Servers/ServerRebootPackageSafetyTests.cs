// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using Aetheus.Back.Components.Alerts;
using Aetheus.Back.Components.Audit;
using Aetheus.Back.Components.Notifications;
using Aetheus.Back.Components.Servers;
using Aetheus.Back.Components.Servers.Events;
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
/// O-36 (finding M1 of 2026-12-13): a scheduled reboot never follows an interrupted or failed dpkg, and a refusal while
/// packages were being installed is a postponement. The real schedulers and repository over an in-memory database (the
/// decisions, not the SQL), a fake clock, the agent's readings and refusals written as it would report them.
/// </summary>
public sealed class ServerRebootPackageSafetyTests : IDisposable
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

    public ServerRebootPackageSafetyTests()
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

    private static DateTime Utc(int hour, int minute) => new(2026, 11, 7, hour, minute, 0, DateTimeKind.Utc);

    private async Task<int> SeedAsync()
    {
        var server = new Server
        {
            Name = "vps-1",
            Hostname = "vps-1",
            OrganizationId = 1,
            Status = ServerStatus.Online,
            AgentCapabilitiesJson = $"[\"{AgentCapabilities.HostReboot}\",\"{AgentCapabilities.HostSystemUpdate}\"]"
        };
        _db.Servers.Add(server);
        await _db.SaveChangesAsync(Ct);
        await _service.SaveAsync(server.Id,
            new SaveServerRebootScheduleRequest { Hour = 2, Minute = 5, TimeZoneId = "Europe/Paris", Enabled = true }, "admin", Ct);
        _db.ChangeTracker.Clear();
        return server.Id;
    }

    /// <summary>What the agent's heartbeat says of the host, as the backend stores it.</summary>
    private async Task ReadingAsync(
        int serverId, DateTime? collected, string? activity = null, string? interrupted = null, string? unknown = null,
        bool rebootRequired = true)
    {
        var server = await _db.Servers.SingleAsync(s => s.Id == serverId, Ct);
        server.MachineRebootJson = JsonSerializer.Serialize(new MachineRebootDataDto
        {
            Collected = true,
            RebootRequired = rebootRequired,
            PackageActivity = activity,
            PackagesInterrupted = interrupted,
            PackageStateUnknown = unknown,
            CollectedAtUtc = collected,
            ReceivedAtUtc = collected
        });
        await _db.SaveChangesAsync(Ct);
        _db.ChangeTracker.Clear();
    }

    private Task<List<ServerTask>> RebootOrdersAsync(int serverId) =>
        _db.Tasks.AsNoTracking().Where(task => task.ServerId == serverId && task.Operation == OperationKind.ServerReboot)
            .OrderBy(task => task.Id).ToListAsync(Ct);

    private Task<ServerRebootSchedule> ScheduleAsync(int serverId) =>
        _db.ServerRebootSchedules.AsNoTracking().SingleAsync(schedule => schedule.ServerId == serverId, Ct);

    /// <summary>Orders the updates at 00:55, then the agent reports <paramref name="outcome"/> at 01:00.</summary>
    private async Task UpdateEndsAsync(int serverId, SystemUpdateOutcome outcome)
    {
        At(0, 55);
        await _updates.RunOnceAsync(Ct);
        var order = Assert.Single(await _db.Tasks.AsNoTracking()
            .Where(task => task.ServerId == serverId && task.Operation == OperationKind.SystemUpdateBeforeReboot).ToListAsync(Ct));
        At(1, 0);
        Assert.True(await _service.RecordUpdateResultAsync(serverId, order.Id,
            new SystemUpdateResultDto { Outcome = outcome, ExitCode = outcome == SystemUpdateOutcome.TimedOut ? 124 : 100 }, Ct));
        await CloseAsync(order.Id, TaskExecutionStatus.Failed, null, null);
    }

    private async Task CloseAsync(int taskId, TaskExecutionStatus status, string? failureCode, string? failureReason)
    {
        var task = await _db.Tasks.SingleAsync(t => t.Id == taskId, Ct);
        task.Status = status;
        task.FailureCode = failureCode;
        task.FailureReason = failureReason;
        task.CompletedAt = _clock.GetUtcNow().UtcDateTime;
        await _db.SaveChangesAsync(Ct);
        _db.ChangeTracker.Clear();
    }

    [Theory]
    [InlineData(SystemUpdateOutcome.Failed)]
    [InlineData(SystemUpdateOutcome.TimedOut)]
    public async Task After_failed_updates_the_reboot_waits_for_a_package_check_taken_after_them(SystemUpdateOutcome outcome)
    {
        var serverId = await SeedAsync();
        await UpdateEndsAsync(serverId, outcome);
        await ReadingAsync(serverId, collected: Utc(0, 58)); // clean, but read before the updates ended
        At(1, 5);

        await _reboots.RunOnceAsync(Ct);

        Assert.Empty(await RebootOrdersAsync(serverId));
        var waiting = await ScheduleAsync(serverId);
        Assert.Equal(RebootScheduleOutcome.Postponed, waiting.LastOutcome);
        Assert.Equal(ServerRebootScheduler.PackageCheckWait, waiting.OutcomeDetail);

        await ReadingAsync(serverId, collected: Utc(1, 7)); // clean, read after them
        At(1, 8);
        await _reboots.RunOnceAsync(Ct);

        Assert.Single(await RebootOrdersAsync(serverId));
    }

    [Fact]
    public async Task After_failed_updates_with_no_clean_check_in_time_the_night_is_skipped()
    {
        var serverId = await SeedAsync();
        await UpdateEndsAsync(serverId, SystemUpdateOutcome.Failed);
        await ReadingAsync(serverId, collected: Utc(0, 58));
        At(1, 5);
        await _reboots.RunOnceAsync(Ct);
        At(5, 6); // past the 4-hour postponement

        await _reboots.RunOnceAsync(Ct);

        Assert.Empty(await RebootOrdersAsync(serverId));
        var skipped = await ScheduleAsync(serverId);
        Assert.Equal(RebootScheduleOutcome.Skipped, skipped.LastOutcome);
        Assert.Equal(RebootSkipReason.PackagesUnchecked, skipped.SkipReason);
    }

    [Fact]
    public async Task An_interrupted_dpkg_skips_the_night_and_raises_a_server_alert()
    {
        var serverId = await SeedAsync();
        await ReadingAsync(serverId, collected: Utc(1, 4), interrupted: "dpkg was interrupted: /var/lib/dpkg/updates is not empty");
        At(1, 5);

        await _reboots.RunOnceAsync(Ct);

        Assert.Empty(await RebootOrdersAsync(serverId));
        var skipped = await ScheduleAsync(serverId);
        Assert.Equal(RebootScheduleOutcome.Skipped, skipped.LastOutcome);
        Assert.Equal(RebootSkipReason.PackagesInterrupted, skipped.SkipReason);
        Assert.Equal("dpkg was interrupted: /var/lib/dpkg/updates is not empty", skipped.OutcomeDetail);
        await _events.Received(1).DispatchAsync(
            Arg.Is<HostPackagesInterruptedEvent>(alert => alert.ServerId == serverId && alert.ServerName == "vps-1"
                && alert.Message.Contains("dpkg --configure -a", StringComparison.Ordinal)),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_agents_refusal_for_an_interrupted_dpkg_skips_the_night_and_raises_a_server_alert()
    {
        var serverId = await SeedAsync();
        await ReadingAsync(serverId, collected: Utc(1, 4));
        At(1, 5);
        await _reboots.RunOnceAsync(Ct);
        var order = Assert.Single(await RebootOrdersAsync(serverId));
        await CloseAsync(order.Id, TaskExecutionStatus.Failed, TaskFailureCodes.RebootRefused, nameof(RebootOrderRefusal.PackagesInterrupted));
        At(1, 7);

        await _reboots.RunOnceAsync(Ct);

        Assert.Single(await RebootOrdersAsync(serverId));
        var skipped = await ScheduleAsync(serverId);
        Assert.Equal(RebootSkipReason.PackagesInterrupted, skipped.SkipReason);
        await _events.Received(1).DispatchAsync(Arg.Any<HostPackagesInterruptedEvent>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_refusal_while_packages_were_installing_is_ordered_again_once_a_later_check_is_clean()
    {
        var serverId = await SeedAsync();
        await ReadingAsync(serverId, collected: Utc(1, 4));
        At(1, 5);
        await _reboots.RunOnceAsync(Ct);
        var first = Assert.Single(await RebootOrdersAsync(serverId));
        At(1, 6);
        await CloseAsync(first.Id, TaskExecutionStatus.Failed, TaskFailureCodes.RebootRefused, nameof(RebootOrderRefusal.PackagesInstalling));

        At(1, 7);
        await _reboots.RunOnceAsync(Ct); // the reading is from before the refusal: wait

        Assert.Single(await RebootOrdersAsync(serverId));
        Assert.Equal(RebootScheduleOutcome.Postponed, (await ScheduleAsync(serverId)).LastOutcome);

        await ReadingAsync(serverId, collected: Utc(1, 9));
        At(1, 10);
        await _reboots.RunOnceAsync(Ct);

        var orders = await RebootOrdersAsync(serverId);
        Assert.Equal(2, orders.Count);
        var env = JsonSerializer.Deserialize<Dictionary<string, string>>(orders[1].EnvironmentVariables)!;
        Assert.Equal(Occurrence + ServerRebootOrder.MaxPostponement, DateTime.Parse(env[ServerRebootOrder.NotAfterEnvVar]).ToUniversalTime());
        Assert.Equal(orders[1].Id, (await ScheduleAsync(serverId)).LastTaskId);
    }

    [Fact]
    public async Task A_refusal_while_packages_were_installing_holds_on_every_pass_until_a_later_check()
    {
        var serverId = await SeedAsync();
        await ReadingAsync(serverId, collected: Utc(1, 4));
        At(1, 5);
        await _reboots.RunOnceAsync(Ct);
        var first = Assert.Single(await RebootOrdersAsync(serverId));
        At(1, 6);
        await CloseAsync(first.Id, TaskExecutionStatus.Failed, TaskFailureCodes.RebootRefused, nameof(RebootOrderRefusal.PackagesInstalling));

        // Every pass with only the reading taken before the refusal keeps waiting, not only the first one.
        for (var minute = 7; minute <= 12; minute++)
        {
            At(1, minute);
            await _reboots.RunOnceAsync(Ct);

            Assert.Single(await RebootOrdersAsync(serverId));
            var waiting = await ScheduleAsync(serverId);
            Assert.Equal(RebootScheduleOutcome.Postponed, waiting.LastOutcome);
            Assert.Equal(ServerRebootScheduler.PackageCheckWait, waiting.OutcomeDetail);
        }

        await ReadingAsync(serverId, collected: Utc(1, 13));
        At(1, 14);
        await _reboots.RunOnceAsync(Ct);

        Assert.Equal(2, (await RebootOrdersAsync(serverId)).Count);
    }

    [Fact]
    public async Task A_repeated_refusal_while_packages_install_holds_again_on_every_pass()
    {
        var serverId = await SeedAsync();
        await ReadingAsync(serverId, collected: Utc(1, 4));
        At(1, 5);
        await _reboots.RunOnceAsync(Ct);
        var first = Assert.Single(await RebootOrdersAsync(serverId));
        At(1, 6);
        await CloseAsync(first.Id, TaskExecutionStatus.Failed, TaskFailureCodes.RebootRefused, nameof(RebootOrderRefusal.PackagesInstalling));
        await ReadingAsync(serverId, collected: Utc(1, 7));
        At(1, 8);
        await _reboots.RunOnceAsync(Ct);
        var second = (await RebootOrdersAsync(serverId))[1];
        At(1, 9);
        await CloseAsync(second.Id, TaskExecutionStatus.Failed, TaskFailureCodes.RebootRefused, nameof(RebootOrderRefusal.PackagesInstalling));

        // A reading still shows packages installing, then a stale clean one: neither lets a third order go.
        await ReadingAsync(serverId, collected: Utc(1, 10), activity: "the dpkg lock is held (apt-get)");
        At(1, 11);
        await _reboots.RunOnceAsync(Ct);
        Assert.Equal("the dpkg lock is held (apt-get)", (await ScheduleAsync(serverId)).OutcomeDetail);
        await ReadingAsync(serverId, collected: Utc(1, 8));
        for (var minute = 12; minute <= 15; minute++)
        {
            At(1, minute);
            await _reboots.RunOnceAsync(Ct);
            Assert.Equal(2, (await RebootOrdersAsync(serverId)).Count);
        }

        await ReadingAsync(serverId, collected: Utc(1, 16));
        At(1, 17);
        await _reboots.RunOnceAsync(Ct);

        Assert.Equal(3, (await RebootOrdersAsync(serverId)).Count);
    }

    [Fact]
    public async Task Last_nights_refusal_while_packages_installed_does_not_hold_tonight()
    {
        var serverId = await SeedAsync();
        await ReadingAsync(serverId, collected: Utc(1, 4));
        At(1, 5);
        await _reboots.RunOnceAsync(Ct);
        var first = Assert.Single(await RebootOrdersAsync(serverId));
        At(1, 6);
        await CloseAsync(first.Id, TaskExecutionStatus.Failed, TaskFailureCodes.RebootRefused, nameof(RebootOrderRefusal.PackagesInstalling));
        At(1, 7);
        await _reboots.RunOnceAsync(Ct);
        At(5, 6);
        await _reboots.RunOnceAsync(Ct);
        Assert.Equal(RebootSkipReason.PackagesUnchecked, (await ScheduleAsync(serverId)).SkipReason);

        // The next night: postponed by a running step, then free, with a clean reading taken that night.
        var nextNight = Occurrence.AddDays(1);
        var busy = new ServerTask { ServerId = serverId, Name = "deploy", Status = TaskExecutionStatus.Running, Operation = OperationKind.PipelineDeploy };
        _db.Tasks.Add(busy);
        await _db.SaveChangesAsync(Ct);
        _db.ChangeTracker.Clear();
        await ReadingAsync(serverId, collected: nextNight.AddMinutes(-1));
        _clock.SetUtcNow(nextNight);
        await _reboots.RunOnceAsync(Ct);
        Assert.Equal(RebootScheduleOutcome.Postponed, (await ScheduleAsync(serverId)).LastOutcome);
        await CloseAsync(busy.Id, TaskExecutionStatus.Success, null, null);
        _clock.SetUtcNow(nextNight.AddMinutes(2));

        await _reboots.RunOnceAsync(Ct);

        Assert.Equal(2, (await RebootOrdersAsync(serverId)).Count);
    }

    // What the agent's probe says when one of its readings fails (HostPackageActivityProbe): the backend only sees the text.
    public static TheoryData<string> UnreadableSources => new()
    {
        "systemctl show failed (exit 1): Failed to connect to bus",
        "/proc/locks could not be read",
        "the dpkg lock files could not be read (stat exit 1: stat: cannot statx '/var/lib/dpkg/lock-frontend')",
        "dpkg --audit failed (exit 2) without reporting anything: dpkg: error"
    };

    [Theory]
    [MemberData(nameof(UnreadableSources))]
    public async Task After_failed_updates_a_fresh_reading_that_could_not_read_the_packages_never_lets_the_reboot_go(string unknown)
    {
        var serverId = await SeedAsync();
        await UpdateEndsAsync(serverId, SystemUpdateOutcome.Failed);
        await ReadingAsync(serverId, collected: Utc(1, 7), unknown: unknown); // fresh, after the updates, but unknown
        At(1, 8);

        await _reboots.RunOnceAsync(Ct);

        Assert.Empty(await RebootOrdersAsync(serverId));
        var waiting = await ScheduleAsync(serverId);
        Assert.Equal(RebootScheduleOutcome.Postponed, waiting.LastOutcome);
        Assert.Equal(ServerRebootScheduler.PackageStateUnknownWait + unknown, waiting.OutcomeDetail);

        await ReadingAsync(serverId, collected: Utc(5, 5), unknown: unknown);
        At(5, 6); // past the 4-hour postponement, still unknown: the night is given up, with an alert

        await _reboots.RunOnceAsync(Ct);

        Assert.Empty(await RebootOrdersAsync(serverId));
        var skipped = await ScheduleAsync(serverId);
        Assert.Equal(RebootScheduleOutcome.Skipped, skipped.LastOutcome);
        Assert.Equal(RebootSkipReason.PackageStateUnknown, skipped.SkipReason);
        Assert.Equal(unknown, skipped.OutcomeDetail);
        await _events.Received(1).DispatchAsync(
            Arg.Is<HostPackagesInterruptedEvent>(alert => alert.ServerId == serverId && alert.StateUnknown
                && alert.Message.Contains(unknown, StringComparison.Ordinal)),
            Arg.Any<CancellationToken>());
    }

    [Theory]
    [MemberData(nameof(UnreadableSources))]
    public async Task An_unknown_package_state_postpones_like_activity_until_a_reading_answers(string unknown)
    {
        var serverId = await SeedAsync();
        await ReadingAsync(serverId, collected: Utc(1, 4), unknown: unknown);
        At(1, 5);

        await _reboots.RunOnceAsync(Ct);

        Assert.Empty(await RebootOrdersAsync(serverId));
        Assert.Equal(RebootScheduleOutcome.Postponed, (await ScheduleAsync(serverId)).LastOutcome);

        await ReadingAsync(serverId, collected: Utc(1, 9));
        At(1, 10);
        await _reboots.RunOnceAsync(Ct);

        Assert.Single(await RebootOrdersAsync(serverId));
        await _events.DidNotReceive().DispatchAsync(Arg.Any<HostPackagesInterruptedEvent>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_refusal_because_the_package_state_could_not_be_read_is_ordered_again_once_a_later_check_is_clean()
    {
        var serverId = await SeedAsync();
        await ReadingAsync(serverId, collected: Utc(1, 4));
        At(1, 5);
        await _reboots.RunOnceAsync(Ct);
        var first = Assert.Single(await RebootOrdersAsync(serverId));
        At(1, 6);
        await CloseAsync(first.Id, TaskExecutionStatus.Failed, TaskFailureCodes.RebootRefused, nameof(RebootOrderRefusal.PackageStateUnknown));

        At(1, 7);
        await _reboots.RunOnceAsync(Ct); // the reading is from before the refusal: wait

        Assert.Single(await RebootOrdersAsync(serverId));
        Assert.Equal(RebootScheduleOutcome.Postponed, (await ScheduleAsync(serverId)).LastOutcome);

        await ReadingAsync(serverId, collected: Utc(1, 9));
        At(1, 10);
        await _reboots.RunOnceAsync(Ct);

        Assert.Equal(2, (await RebootOrdersAsync(serverId)).Count);
    }

    [Fact]
    public async Task An_update_order_closed_without_a_report_counts_as_no_report_for_the_reboot()
    {
        var serverId = await SeedAsync();
        At(0, 55);
        await _updates.RunOnceAsync(Ct);
        var order = Assert.Single(await _db.Tasks.AsNoTracking()
            .Where(task => task.ServerId == serverId && task.Operation == OperationKind.SystemUpdateBeforeReboot).ToListAsync(Ct));
        await ReadingAsync(serverId, collected: Utc(0, 58)); // clean, but read while the updates ran
        At(1, 4);
        await CloseAsync(order.Id, TaskExecutionStatus.Timeout, null, null);
        At(1, 5);

        // The reboot scheduler meets the closed order first (the update pass failed or ran before the task closed).
        await _reboots.RunOnceAsync(Ct);

        Assert.Empty(await RebootOrdersAsync(serverId));
        var schedule = await ScheduleAsync(serverId);
        Assert.Equal(SystemUpdateOutcome.NoReport, schedule.UpdateOutcome);
        Assert.Equal(RebootScheduleOutcome.Postponed, schedule.LastOutcome);
        Assert.Equal(ServerRebootScheduler.PackageCheckWait, schedule.OutcomeDetail);

        await ReadingAsync(serverId, collected: Utc(1, 7));
        At(1, 8);
        await _reboots.RunOnceAsync(Ct);

        Assert.Single(await RebootOrdersAsync(serverId));
    }

    [Fact]
    public async Task The_schedule_view_says_no_report_for_an_update_order_closed_without_one()
    {
        var serverId = await SeedAsync();
        At(0, 55);
        await _updates.RunOnceAsync(Ct);
        var order = Assert.Single(await _db.Tasks.AsNoTracking()
            .Where(task => task.ServerId == serverId && task.Operation == OperationKind.SystemUpdateBeforeReboot).ToListAsync(Ct));
        Assert.Equal(SystemUpdateOutcome.Ordered, (await _service.GetAsync(serverId, canManage: true, Ct))!.UpdateOutcome);
        At(1, 0);
        await CloseAsync(order.Id, TaskExecutionStatus.Cancelled, null, null);

        var view = await _service.GetAsync(serverId, canManage: true, Ct);

        Assert.Equal(SystemUpdateOutcome.NoReport, view!.UpdateOutcome);
    }

    [Fact]
    public async Task A_refusal_while_packages_were_installing_is_not_ordered_again_past_the_postponement()
    {
        var serverId = await SeedAsync();
        await ReadingAsync(serverId, collected: Utc(1, 4));
        At(1, 5);
        await _reboots.RunOnceAsync(Ct);
        var first = Assert.Single(await RebootOrdersAsync(serverId));
        await CloseAsync(first.Id, TaskExecutionStatus.Failed, TaskFailureCodes.RebootRefused, nameof(RebootOrderRefusal.PackagesInstalling));
        await ReadingAsync(serverId, collected: Utc(5, 5));
        At(5, 6);

        await _reboots.RunOnceAsync(Ct);

        Assert.Single(await RebootOrdersAsync(serverId));
    }

    [Fact]
    public async Task A_refusal_that_nothing_later_can_lift_settles_the_occurrence()
    {
        var serverId = await SeedAsync();
        await ReadingAsync(serverId, collected: Utc(1, 4));
        At(1, 5);
        await _reboots.RunOnceAsync(Ct);
        var first = Assert.Single(await RebootOrdersAsync(serverId));
        await CloseAsync(first.Id, TaskExecutionStatus.Failed, TaskFailureCodes.RebootRefused, nameof(RebootOrderRefusal.ScheduleChanged));
        await ReadingAsync(serverId, collected: Utc(1, 9));
        At(1, 10);

        await _reboots.RunOnceAsync(Ct);

        Assert.Single(await RebootOrdersAsync(serverId));
        Assert.Equal(RebootScheduleOutcome.Ordered, (await ScheduleAsync(serverId)).LastOutcome);
    }

    [Fact]
    public void The_heartbeat_keeps_whether_the_update_unit_runs_on_the_server()
    {
        var server = new Server { Name = "vps-1", Hostname = "vps-1" };

        Assert.True(MachineRebootRecorder.Record(server, new ServerHeartbeatDto
        {
            MachineReboots = new MachineRebootDataDto { Collected = true, SystemUpdateRunning = true }
        }, Utc(1, 0)));
        Assert.True(server.SystemUpdateRunning);

        Assert.True(MachineRebootRecorder.Record(server, new ServerHeartbeatDto
        {
            MachineReboots = new MachineRebootDataDto { Collected = true, SystemUpdateRunning = false }
        }, Utc(1, 0)));
        Assert.False(server.SystemUpdateRunning);
    }

    [Fact]
    public async Task The_alert_is_a_server_alert_notified_to_the_administrators_and_the_channels()
    {
        var userNotifications = Substitute.For<IUserNotificationService>();
        var notifications = Substitute.For<INotificationService>();
        var occurrences = Substitute.For<IAlertOccurrenceService>();
        occurrences.RecordAsync(Arg.Any<NewAlertOccurrence>(), Arg.Any<CancellationToken>()).Returns(new RecordedAlertOccurrence(42L, Throttled: false));
        var alert = new HostPackagesInterruptedEvent(9, "vps-1", Occurrence, "No scheduled reboot on vps-1: dpkg was interrupted.", Utc(1, 5));

        await new HostPackagesInterruptedNotificationHandler(userNotifications, notifications, occurrences).HandleAsync(alert, Ct);

        await occurrences.Received(1).RecordAsync(
            Arg.Is<NewAlertOccurrence>(occurrence => occurrence.ServerId == 9 && occurrence.Metric == "DpkgInterrupted"
                && occurrence.Severity == AlertSeverity.Warning && occurrence.Message == alert.Message),
            Arg.Any<CancellationToken>());
        await userNotifications.Received(1).RecordAdministratorEventAsync("alert.triggered",
            "Packages left half-installed on server vps-1: no scheduled reboot", Arg.Is<string>(payload => payload.Contains("\"AlertId\":42")),
            Arg.Any<CancellationToken>());
        await notifications.Received(1).SendEventAsync("alert.triggered", Arg.Any<object>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_alert_for_an_unreadable_package_state_says_so()
    {
        var userNotifications = Substitute.For<IUserNotificationService>();
        var notifications = Substitute.For<INotificationService>();
        var occurrences = Substitute.For<IAlertOccurrenceService>();
        occurrences.RecordAsync(Arg.Any<NewAlertOccurrence>(), Arg.Any<CancellationToken>()).Returns(new RecordedAlertOccurrence(44L, Throttled: false));
        var alert = new HostPackagesInterruptedEvent(9, "vps-1", Occurrence, "No scheduled reboot on vps-1: /proc/locks could not be read.",
            Utc(2, 6), StateUnknown: true);

        await new HostPackagesInterruptedNotificationHandler(userNotifications, notifications, occurrences).HandleAsync(alert, Ct);

        await occurrences.Received(1).RecordAsync(
            Arg.Is<NewAlertOccurrence>(occurrence => occurrence.ServerId == 9 && occurrence.Metric == "PackageStateUnknown"
                && occurrence.Message == alert.Message),
            Arg.Any<CancellationToken>());
        await userNotifications.Received(1).RecordAdministratorEventAsync("alert.triggered",
            "Package state unreadable on server vps-1: no scheduled reboot", Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_reboot_given_up_after_its_postponement_is_a_server_alert_with_its_reason(bool throttled)
    {
        var userNotifications = Substitute.For<IUserNotificationService>();
        var notifications = Substitute.For<INotificationService>();
        var occurrences = Substitute.For<IAlertOccurrenceService>();
        occurrences.RecordAsync(Arg.Any<NewAlertOccurrence>(), Arg.Any<CancellationToken>()).Returns(new RecordedAlertOccurrence(45L, throttled));
        var alert = new ScheduledRebootSkippedEvent(9, "vps-1", Occurrence, RebootSkipReason.ServerBusy,
            "No scheduled reboot on vps-1: the server was still busy 4 hours after its time (Build).", Utc(5, 6));

        await new ScheduledRebootSkippedNotificationHandler(userNotifications, notifications, occurrences).HandleAsync(alert, Ct);

        await occurrences.Received(1).RecordAsync(
            Arg.Is<NewAlertOccurrence>(occurrence => occurrence.ServerId == 9 && occurrence.Metric == "ScheduledRebootSkipped"
                && occurrence.Severity == AlertSeverity.Warning && occurrence.Message == alert.Message),
            Arg.Any<CancellationToken>());
        await userNotifications.Received(throttled ? 0 : 1).RecordAdministratorEventAsync("alert.triggered",
            "Scheduled reboot not done on server vps-1", Arg.Is<string>(payload => payload.Contains("\"Reason\":\"ServerBusy\"")),
            Arg.Any<CancellationToken>());
        await notifications.Received(throttled ? 0 : 1).SendEventAsync("alert.triggered", Arg.Any<object>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_same_alert_within_the_notification_interval_is_stored_not_notified()
    {
        var userNotifications = Substitute.For<IUserNotificationService>();
        var notifications = Substitute.For<INotificationService>();
        var occurrences = Substitute.For<IAlertOccurrenceService>();
        occurrences.RecordAsync(Arg.Any<NewAlertOccurrence>(), Arg.Any<CancellationToken>()).Returns(new RecordedAlertOccurrence(43L, Throttled: true));

        await new HostPackagesInterruptedNotificationHandler(userNotifications, notifications, occurrences)
            .HandleAsync(new HostPackagesInterruptedEvent(9, "vps-1", Occurrence, "again", Utc(1, 5)), Ct);

        await occurrences.Received(1).RecordAsync(Arg.Any<NewAlertOccurrence>(), Arg.Any<CancellationToken>());
        Assert.Empty(userNotifications.ReceivedCalls());
        Assert.Empty(notifications.ReceivedCalls());
    }

    // O-36 verifier gap: an agent older than O-36 sends RebootRequired with every package field null and no CollectedAtUtc.
    // It never checked dpkg and does not check it before rebooting either: Aetheus must not read that as "clean".

    [Fact]
    public async Task An_agent_older_than_O36_is_never_ordered_a_blind_reboot_and_the_night_is_skipped_with_an_alert()
    {
        var serverId = await SeedAsync();
        await ReadingAsync(serverId, collected: null);
        At(1, 5);

        await _reboots.RunOnceAsync(Ct);

        Assert.Empty(await RebootOrdersAsync(serverId));
        var waiting = await ScheduleAsync(serverId);
        Assert.Equal(RebootScheduleOutcome.Postponed, waiting.LastOutcome);
        Assert.Equal(ServerRebootOrder.PackageCheckMissingDetail, waiting.OutcomeDetail);

        At(5, 6); // past the 4-hour postponement, the agent still sends no package check
        await _reboots.RunOnceAsync(Ct);

        Assert.Empty(await RebootOrdersAsync(serverId));
        var skipped = await ScheduleAsync(serverId);
        Assert.Equal(RebootScheduleOutcome.Skipped, skipped.LastOutcome);
        Assert.Equal(RebootSkipReason.PackageCheckMissing, skipped.SkipReason);
        await _events.Received(1).DispatchAsync(
            Arg.Is<HostPackagesInterruptedEvent>(alert => alert.ServerId == serverId && alert.StateUnknown
                && alert.Message.Contains("Update the agent", StringComparison.Ordinal)),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_agent_updated_within_the_postponement_gets_its_reboot_once_it_sends_a_package_check()
    {
        var serverId = await SeedAsync();
        await ReadingAsync(serverId, collected: null);
        At(1, 5);
        await _reboots.RunOnceAsync(Ct);
        Assert.Empty(await RebootOrdersAsync(serverId));

        await ReadingAsync(serverId, collected: Utc(1, 20)); // the updated agent's first reading, clean
        At(1, 21);
        await _reboots.RunOnceAsync(Ct);

        Assert.Single(await RebootOrdersAsync(serverId));
        await _events.DidNotReceive().DispatchAsync(Arg.Any<HostPackagesInterruptedEvent>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_agent_older_than_O36_waits_the_same_way_when_its_host_asks_for_nothing()
    {
        var serverId = await SeedAsync();
        await ReadingAsync(serverId, collected: null, rebootRequired: false);
        At(1, 5);

        await _reboots.RunOnceAsync(Ct);

        Assert.Empty(await RebootOrdersAsync(serverId));
        Assert.Equal(ServerRebootOrder.PackageCheckMissingDetail, (await ScheduleAsync(serverId)).OutcomeDetail);
        await _events.DidNotReceive().DispatchAsync(Arg.Any<HostPackagesInterruptedEvent>(), Arg.Any<CancellationToken>());
    }
}
