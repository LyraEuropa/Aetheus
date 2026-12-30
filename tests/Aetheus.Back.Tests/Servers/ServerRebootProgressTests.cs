// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using Aetheus.Back.Components.Audit;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Components.Servers;
using Aetheus.Back.Components.Shared;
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

namespace Aetheus.Back.Tests.Servers;

/// <summary>
/// D21-28 (user decision 2026-12-21): a stage is held for the nightly reboot Aetheus schedules only while it really happens.
/// The real scheduler decides the occurrence (skip or order) over an in-memory database and a fake clock; the real reader
/// and the real stage selector say whether a stage waits. lexaidos-nightly waited 2 h 20 on 2026-12-20 for an occurrence
/// settled skipped at 01:05: a skipped occurrence now releases at once, an ordered one holds until the agent is back, at
/// most 10 minutes.
/// </summary>
public sealed class ServerRebootProgressTests : IDisposable
{
    // Sunday 2026-12-20, 23:00 UTC; 02:05 Paris is 01:05 UTC in December.
    private static readonly DateTimeOffset Evening = new(2026, 12, 20, 23, 0, 0, TimeSpan.Zero);
    private static readonly DateTime Reboot = new(2026, 12, 21, 1, 5, 0, DateTimeKind.Utc);
    private const int RunId = 9;

    private readonly AppDbContext _db;
    private readonly FakeTimeProvider _clock = new(Evening);
    private readonly ServerRebootScheduler _scheduler;
    private readonly ServerRebootProgressReader _reader;

    public ServerRebootProgressTests()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        _db = new AppDbContext(options);
        var repository = new ServerRebootRepository(_db);
        _scheduler = new ServerRebootScheduler(repository, Substitute.For<ITaskService>(), Substitute.For<IAuditService>(), _clock,
            Substitute.For<IDomainEventDispatcher>(), Substitute.For<IUnexecutableTaskRefuser>(), RebootCutDouble.For(_db, _clock), NullLogger<ServerRebootScheduler>.Instance);
        _reader = new ServerRebootProgressReader(repository, _clock);
    }

    public void Dispose() => _db.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private void At(DateTime utc) => _clock.SetUtcNow(new DateTimeOffset(utc, TimeSpan.Zero));

    /// <param name="rebootRequired">What the agent last read of <c>/var/run/reboot-required</c> (with a package check).</param>
    /// <param name="interrupted">What dpkg left half-done, which skips the night; null when dpkg is clean.</param>
    /// <param name="packageChecked">False: an agent older than O-36, which sends no package check.</param>
    private async Task<int> SeedVpsAsync(bool rebootRequired, string? interrupted = null, bool packageChecked = true)
    {
        var server = new Server
        {
            Name = "vps-01",
            Hostname = "vps-01",
            OrganizationId = 1,
            OsType = OsType.Linux,
            Status = ServerStatus.Online,
            MachineRebootJson = JsonSerializer.Serialize(new MachineRebootDataDto
            {
                Collected = true,
                RebootRequired = rebootRequired,
                PackagesInterrupted = interrupted,
                CollectedAtUtc = packageChecked ? Evening.UtcDateTime : null,
                ReceivedAtUtc = packageChecked ? Evening.UtcDateTime : null
            })
        };
        _db.Servers.Add(server);
        await _db.SaveChangesAsync(Ct);
        await new ServerRebootScheduleService(new ServerRebootRepository(_db), Substitute.For<IAuditService>(), _clock).SaveAsync(server.Id,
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

    /// <summary>The agent took the order at 01:05:35; a new process of it says that the host rebooted, as its heartbeat writes it.</summary>
    private async Task HostRebootedAsync(int serverId, DateTime at)
    {
        var order = await _db.Tasks.SingleAsync(task => task.ServerId == serverId && task.Operation == OperationKind.ServerReboot, Ct);
        order.Status = TaskExecutionStatus.Running;
        order.AssignedAt = Reboot.AddSeconds(35);
        order.AssignedAgentSessionId = "agent-1";
        await _db.SaveChangesAsync(Ct);
        await new ServerHeartbeatRepository(_db).SettleScheduledRebootAsync(serverId, HostRebootVerdict.Yes, "agent-2", at, Ct);
        await _db.SaveChangesAsync(Ct);
        _db.ChangeTracker.Clear();
    }

    // ---------------------------------------------------------------- the rule, through the real reader

    [Fact]
    public async Task Nothing_new_starts_from_5_minutes_before_the_reboot_and_not_before()
    {
        var vps = await SeedVpsAsync(rebootRequired: true);

        Assert.Null(await _reader.FindRebootWaitAsync(vps, Ct));
        At(Reboot.AddMinutes(-6));
        Assert.Null(await _reader.FindRebootWaitAsync(vps, Ct));
        At(Reboot.AddMinutes(-5));
        Assert.Equal("waits: the reboot of 'vps-01' is due at 01:05 UTC; nothing new starts there in the 5 minutes before. "
            + ServerRebootProgress.WaitMarker, await _reader.FindRebootWaitAsync(vps, Ct));
        At(Reboot.AddSeconds(-1));
        Assert.NotNull(await _reader.FindRebootWaitAsync(vps, Ct));
        Assert.False(await _reader.IsAnyAwayForPlannedRebootAsync([vps], Ct), "the host is still there");
    }

    [Fact]
    public async Task A_disabled_schedule_holds_nothing_before_nor_after_its_hour()
    {
        var vps = await SeedVpsAsync(rebootRequired: true);
        (await _db.ServerRebootSchedules.SingleAsync(Ct)).Enabled = false;
        await _db.SaveChangesAsync(Ct);
        _db.ChangeTracker.Clear();

        foreach (var minutes in new[] { -5, -1, 0, 5 })
        {
            At(Reboot.AddMinutes(minutes));
            Assert.Null(await _reader.FindRebootWaitAsync(vps, Ct));
        }
    }

    /// <summary>The pass of the scheduler is late, or the reboot waits for a package check: the hold no longer ends 10 minutes
    /// after the hour, and never lasts more than one hour.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData(ServerRebootOutcomeDetails.PackageCheck)]
    [InlineData(ServerRebootOutcomeDetails.PackageStateUnknown + "/proc/locks could not be read")]
    public async Task An_occurrence_not_settled_holds_one_hour_at_most(string? postponedFor)
    {
        var vps = await SeedVpsAsync(rebootRequired: true);
        if (postponedFor is not null)
        {
            var schedule = await _db.ServerRebootSchedules.SingleAsync(Ct);
            (schedule.LastOutcome, schedule.LastOccurrenceUtc, schedule.OutcomeDetail) = (RebootScheduleOutcome.Postponed, Reboot, postponedFor);
            await _db.SaveChangesAsync(Ct);
            _db.ChangeTracker.Clear();
        }

        foreach (var minutes in new[] { 11, 59 })
        {
            At(Reboot.AddMinutes(minutes));
            Assert.NotNull(await _reader.FindRebootWaitAsync(vps, Ct));
        }

        At(Reboot + ServerRebootProgress.HoldBound);
        Assert.Null(await _reader.FindRebootWaitAsync(vps, Ct));
    }

    [Fact]
    public async Task A_due_occurrence_not_decided_yet_holds_then_a_skip_releases_at_once()
    {
        var vps = await SeedVpsAsync(rebootRequired: false, interrupted: "dpkg was interrupted");

        // 01:05:00: due, the scheduler's pass has not run yet.
        At(Reboot);
        var pending = await _reader.FindRebootWaitAsync(vps, Ct);
        Assert.NotNull(pending);
        Assert.Contains("not decided yet", pending, StringComparison.Ordinal);
        Assert.Contains(ServerRebootProgress.WaitMarker, pending, StringComparison.Ordinal);

        // 01:05:04: the pass skips the night (dpkg left half-done): the wait ends in the same second.
        await RunSchedulerAtAsync(Reboot.AddSeconds(4));
        var schedule = await _db.ServerRebootSchedules.AsNoTracking().SingleAsync(item => item.ServerId == vps, Ct);
        Assert.Equal(RebootScheduleOutcome.Skipped, schedule.LastOutcome);
        Assert.Equal(RebootSkipReason.PackagesInterrupted, schedule.SkipReason);
        Assert.Null(await _reader.FindRebootWaitAsync(vps, Ct));
    }

    [Fact]
    public async Task An_ordered_reboot_holds_until_the_agent_reports_its_restart()
    {
        var vps = await SeedVpsAsync(rebootRequired: true);
        await RunSchedulerAtAsync(Reboot.AddSeconds(30));
        Assert.Equal(RebootScheduleOutcome.Ordered,
            (await _db.ServerRebootSchedules.AsNoTracking().SingleAsync(item => item.ServerId == vps, Ct)).LastOutcome);

        At(Reboot.AddMinutes(3));
        var ordered = await _reader.FindRebootWaitAsync(vps, Ct);
        Assert.NotNull(ordered);
        Assert.Contains("waiting for its agent to come back", ordered, StringComparison.Ordinal);

        // A restart reported BEFORE the order is an earlier one: it does not say the agent is back.
        await HostRebootedAsync(vps, Reboot.AddMinutes(-30));
        Assert.NotNull(await _reader.FindRebootWaitAsync(vps, Ct));

        // 01:08:40: the agent's first heartbeat after the reboot reports the restart: released.
        await HostRebootedAsync(vps, Reboot.AddMinutes(3).AddSeconds(40));
        At(Reboot.AddMinutes(4));
        Assert.Null(await _reader.FindRebootWaitAsync(vps, Ct));
    }

    [Fact]
    public async Task An_ordered_reboot_whose_agent_never_reports_holds_ten_minutes_at_most()
    {
        var vps = await SeedVpsAsync(rebootRequired: true);
        await RunSchedulerAtAsync(Reboot.AddSeconds(30));

        At(Reboot.AddSeconds(30) + RebootOrderEnds.AgentBackBound - TimeSpan.FromSeconds(1));
        Assert.NotNull(await _reader.FindRebootWaitAsync(vps, Ct));
        At(Reboot.AddSeconds(30) + RebootOrderEnds.AgentBackBound);
        Assert.Null(await _reader.FindRebootWaitAsync(vps, Ct));
    }

    [Fact]
    public async Task A_reboot_postponed_for_its_agent_to_answer_holds_new_stages_ten_minutes_at_most()
    {
        // Keeping stages away would not make an old agent send its package check, so they start again after 10 minutes. A
        // reboot postponed because something runs holds until it leaves: ServerRebootEveryOccurrenceTests.
        var vps = await SeedVpsAsync(rebootRequired: true, packageChecked: false);
        await RunSchedulerAtAsync(Reboot.AddSeconds(30));
        Assert.Equal(RebootScheduleOutcome.Postponed,
            (await _db.ServerRebootSchedules.AsNoTracking().SingleAsync(item => item.ServerId == vps, Ct)).LastOutcome);

        At(Reboot.AddMinutes(9));
        Assert.Contains("is postponed (an agent that checks", await _reader.FindRebootWaitAsync(vps, Ct), StringComparison.Ordinal);
        At(Reboot + ServerRebootProgress.SilentAgentBound);
        Assert.Null(await _reader.FindRebootWaitAsync(vps, Ct));
    }

    [Fact]
    public async Task A_schedule_left_on_a_windows_server_never_holds()
    {
        // A schedule cannot be saved on a Windows server; one left there when the server was re-identified as Windows.
        var pc = await SeedVpsAsync(rebootRequired: true);
        var server = await _db.Servers.SingleAsync(item => item.Id == pc, Ct);
        server.OsType = OsType.Windows;
        await _db.SaveChangesAsync(Ct);
        _db.ChangeTracker.Clear();

        At(Reboot);
        Assert.Null(await _reader.FindRebootWaitAsync(pc, Ct));
    }

    // ---------------------------------------------------------------- the stage selector (dispatch)

    private PipelineReadyStageServerSelector Selector(int runner)
    {
        var targets = Substitute.For<IPipelineRunnerTargetReader>();
        targets.IsExternalImportRunAsync(RunId, Arg.Any<CancellationToken>()).Returns(false);
        targets.FindCandidateTargetServerIdsAsync(
                Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<OsType>(),
                Arg.Any<int?>(), Arg.Any<bool>(), Arg.Any<int?>(), Arg.Any<CancellationToken>())
            .Returns([runner]);
        targets.FindOnlineRunnerByIdAsync(runner, Arg.Any<OsType>(), Arg.Any<CancellationToken>())
            .Returns(new OnlineRunner(new Server { Id = runner, Name = "vps-01", Hostname = "vps-01" }, false));
        return new PipelineReadyStageServerSelector(
            targets, new PipelineDispatchServerResolver(targets), NullLogger.Instance, rebootProgress: _reader);
    }

    private Task<ReadyStageServerResolution> ResolveAsync(int runner) => Selector(runner).ResolveAsync(
        RunId, "NightlyCI", new PipelineStageDefinition { Name = "NightlyCI" }, [], 1, false, runner, 7, Ct);

    [Fact]
    public async Task A_stage_waits_while_the_reboot_is_ordered_and_is_dispatched_once_the_agent_is_back()
    {
        var vps = await SeedVpsAsync(rebootRequired: true);

        // 23:00: the nightly's stage is dispatched at once (it was held 2 h 20 before D21-28).
        Assert.Equal(vps, (await ResolveAsync(vps)).Server?.Id);

        await RunSchedulerAtAsync(Reboot.AddSeconds(30));
        At(Reboot.AddMinutes(2));
        var held = await ResolveAsync(vps);
        Assert.Null(held.Server);
        Assert.True(held.RunnerTemporarilyUnavailable, "the run waits, it does not fail");
        Assert.Null(held.Reason);
        Assert.StartsWith("Stage 'NightlyCI' waits: the reboot of 'vps-01' was ordered", held.WaitingReason, StringComparison.Ordinal);

        await HostRebootedAsync(vps, Reboot.AddMinutes(4));
        At(Reboot.AddMinutes(4).AddSeconds(5));
        Assert.Equal(vps, (await ResolveAsync(vps)).Server?.Id);
    }

    [Fact]
    public async Task A_stage_held_at_the_due_occurrence_is_dispatched_as_soon_as_it_is_skipped()
    {
        var vps = await SeedVpsAsync(rebootRequired: false, interrupted: "dpkg was interrupted");

        At(Reboot);
        Assert.Null((await ResolveAsync(vps)).Server);

        await RunSchedulerAtAsync(Reboot.AddSeconds(4));
        Assert.Equal(vps, (await ResolveAsync(vps)).Server?.Id);
    }
}
