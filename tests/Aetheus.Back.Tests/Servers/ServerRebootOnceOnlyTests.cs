// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using Aetheus.Back.Data.Entities;
using Aetheus.Shared.Components.Servers;
using Microsoft.EntityFrameworkCore;

namespace Aetheus.Back.Tests.Servers;

/// <summary>
/// User decision of 2026-12-22: never two reboots for one occurrence. An order an agent took is never given again that night,
/// whatever its clock says, whatever became of its result and of the backend; the host's next word settles it, else the night
/// is said unknown, with one alert.
/// </summary>
public sealed class ServerRebootOnceOnlyTests : ServerRebootOrderTestBase
{
    [Theory]
    [InlineData(-30)]
    [InlineData(0)]
    [InlineData(5)]
    [InlineData(30)]
    public async Task While_the_host_is_down_its_order_is_not_given_again_whatever_the_agent_clock_says(int aheadMinutes)
    {
        var vps = await SeedAsync();
        var order = await OrderedAsync();
        Assert.True(await ConfirmAsync(vps, order));
        // The last heartbeat before the host went down; the sweep times the order out 120 s after its start.
        await ReadHostAsync(vps, Reboot.AddSeconds(50), agentAheadMinutes: aheadMinutes);
        await EndAsync(order, Reboot.AddSeconds(160), TaskExecutionStatus.Timeout);
        await PassAsync(Reboot.AddMinutes(3));
        Assert.Equal(1, await OrdersAsync());

        var session = await ComeBackAsync(vps, Reboot.AddMinutes(4), hostRebooted: true);

        Assert.Empty(await ClaimTasksAsync(vps, session));
        Assert.Equal((RebootScheduleOutcome.Rebooted, 0), ((await PassAsync(Reboot.AddMinutes(5))).LastOutcome, Alerts().Count));
    }

    [Fact]
    public async Task A_backend_on_the_rebooted_host_gives_one_order_a_night()
    {
        var vps = await SeedAsync();
        for (var night = 0; night < 3; night++)
        {
            var at = Reboot.AddDays(night);
            await ReadHostAsync(vps, at.AddMinutes(-5));
            var taker = (await Db.Servers.AsNoTracking().SingleAsync(Ct)).AgentSessionId;
            var order = (await PassAsync(at.AddSeconds(30))).LastTaskId!.Value;
            await ChangeAsync(order, task =>
            {
                task.Status = TaskExecutionStatus.Running;
                task.AssignedAt = at.AddSeconds(35);
                task.StartedAt = at.AddSeconds(36);
                task.AssignedAgentSessionId = taker;
            });
            RestartBackend();
            await EndAsync(order, at.AddMinutes(4), TaskExecutionStatus.Timeout);
            await PassAsync(at.AddMinutes(4).AddSeconds(5));
            await PassAsync(at.AddMinutes(5));
            await ComeBackAsync(vps, at.AddMinutes(6), hostRebooted: true);
            await ReadHostAsync(vps, at.AddMinutes(7));
            foreach (var minutes in new[] { 7, 8, 60, 239, 241, 300 })
                await PassAsync(at.AddMinutes(minutes));
            var schedule = await ScheduleAsync();
            Assert.Equal((RebootScheduleOutcome.Rebooted, at.AddMinutes(6), night + 1),
                (schedule.LastOutcome, schedule.LastOutcomeAtUtc, await OrdersAsync()));
            Assert.Null(await WaitAsync(vps));
        }

        Assert.Empty(Alerts());
    }

    [Fact]
    public async Task A_first_heartbeat_that_comes_late_still_settles_the_order()
    {
        var vps = await SeedAsync();
        await EndAsync(await OrderedAsync(), Reboot.AddMinutes(4), TaskExecutionStatus.Failed, TaskFailureCodes.AgentSessionReplaced);
        await ChangeServerAsync(vps, server => server.AgentSessionId = "polls-first");
        foreach (var minutes in new[] { 5, 13, 15, 23 })
            await PassAsync(Reboot.AddMinutes(minutes));
        Assert.Equal(1, await OrdersAsync());

        await ComeBackAsync(vps, Reboot.AddMinutes(24), hostRebooted: true);
        await ReadHostAsync(vps, Reboot.AddMinutes(25));
        foreach (var minutes in new[] { 26, 241 })
            await PassAsync(Reboot.AddMinutes(minutes));

        Assert.Equal((RebootScheduleOutcome.Rebooted, 1, 0), ((await ScheduleAsync()).LastOutcome, await OrdersAsync(), Alerts().Count));
    }

    [Fact]
    public async Task A_schedule_saved_again_after_its_order_withdraws_the_order_without_another_one()
    {
        var vps = await SeedAsync();
        var order = await OrderedAsync();
        At(Reboot.AddSeconds(50));
        await SaveScheduleAsync(vps);

        Assert.False(await ConfirmAsync(vps, order));
        await RefuseAsync(order, Reboot.AddMinutes(1), RebootOrderRefusal.ScheduleChanged);
        await ReadHostAsync(vps, Reboot.AddMinutes(2));
        foreach (var minutes in new[] { 3, 30, 241 })
            await PassAsync(Reboot.AddMinutes(minutes));

        Assert.Equal((1, 0), (await OrdersAsync(), Alerts().Count));
        Assert.Null(await WaitAsync(vps));
    }

    /// <summary>On 31 October 2027, 02:05 Paris happens twice (00:05 and 01:05 UTC); on 28 March 2027 it does not exist.</summary>
    [Theory]
    [InlineData("2027-10-30T22:00:00Z")]
    [InlineData("2027-03-27T22:00:00Z")]
    public async Task A_night_the_clocks_change_gives_one_order(string evening)
    {
        var start = DateTime.Parse(evening, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal);
        At(start);
        var vps = await SeedAsync();
        for (var minutes = 0; minutes < 480; minutes += 5)
        {
            var now = start.AddMinutes(minutes).AddSeconds(30);
            await ReadHostAsync(vps, now.AddSeconds(-10));
            await PassAsync(now);
            if (await Db.Tasks.AsNoTracking().SingleOrDefaultAsync(task => task.Status == TaskExecutionStatus.Pending, Ct) is not { } order)
                continue;
            await ChangeAsync(order.Id, task =>
            {
                task.Status = TaskExecutionStatus.Running;
                task.AssignedAt = now.AddSeconds(5);
                task.StartedAt = now.AddSeconds(6);
                task.AssignedAgentSessionId = Session;
            });
            await ComeBackAsync(vps, now.AddMinutes(3), hostRebooted: true);
            await EndAsync(order.Id, now.AddMinutes(3), TaskExecutionStatus.Failed, TaskFailureCodes.AgentSessionReplaced);
        }

        Assert.Equal((1, RebootScheduleOutcome.Rebooted, 0), (await OrdersAsync(), (await ScheduleAsync()).LastOutcome, Alerts().Count));
    }

    /// <summary>systemctl was accepted and only the report of its result failed: the agent says ToolError, then its host goes down.</summary>
    [Fact]
    public async Task A_result_that_could_not_be_reported_is_not_a_failed_reboot()
    {
        var vps = await SeedAsync();
        await EndAsync(await OrderedAsync(), Reboot.AddSeconds(45), TaskExecutionStatus.Failed, TaskFailureCodes.ToolError,
            "The step ended (exit 0) but its result could not be reported");
        await PassAsync(Reboot.AddSeconds(90));
        Assert.NotNull(await WaitAsync(vps)); // nothing new starts on a host that is going down
        await ComeBackAsync(vps, Reboot.AddMinutes(3), hostRebooted: true);
        await PassAsync(Reboot.AddMinutes(4));

        Assert.Equal((RebootScheduleOutcome.Rebooted, 0, 1), ((await ScheduleAsync()).LastOutcome, Alerts().Count, await OrdersAsync()));
    }

    /// <summary>The shutdown may cut sudo short, which the agent reports as a failed command: the host's word corrects it.</summary>
    [Fact]
    public async Task A_host_that_says_it_rebooted_corrects_a_night_already_said_not_done()
    {
        var vps = await SeedAsync();
        await EndAsync(await OrderedAsync(), Reboot.AddSeconds(45), TaskExecutionStatus.Failed, reason: "systemctl reboot failed (exit 143)");
        Assert.Equal(RebootSkipReason.NotRebooted, (await PassAsync(Reboot.AddSeconds(90))).SkipReason);

        await ComeBackAsync(vps, Reboot.AddMinutes(3), hostRebooted: true);

        var schedule = await PassAsync(Reboot.AddMinutes(4));
        Assert.Equal((RebootScheduleOutcome.Rebooted, RebootSkipReason.None, Reboot.AddMinutes(3)),
            (schedule.LastOutcome, schedule.SkipReason, schedule.LastOutcomeAtUtc));
        Assert.Equal(1, await OrdersAsync());
    }

    [Fact]
    public async Task A_server_stays_away_for_its_reboot_once_its_order_timed_out()
    {
        var vps = await SeedAsync();
        var order = await OrderedAsync();
        At(Reboot.AddMinutes(2));
        Assert.True(await AwayAsync(vps));
        await EndAsync(order, Reboot.AddSeconds(160), TaskExecutionStatus.Timeout);

        foreach (var minutes in new[] { 3, 4, 12 })
        {
            await PassAsync(Reboot.AddMinutes(minutes));
            Assert.True(await AwayAsync(vps));
        }

        await PassAsync(Reboot.AddMinutes(13)); // 10 minutes after the last sign of the order
        Assert.False(await AwayAsync(vps));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_agent_that_may_not_reboot_its_host_is_said_at_once(bool orderAlreadyGiven)
    {
        var vps = await SeedAsync();
        if (orderAlreadyGiven) await PassAsync(Reboot.AddSeconds(30));
        await ChangeServerAsync(vps, server => server.AgentCapabilitiesJson = Capabilities(name => name != AgentCapabilities.HostReboot));

        var skipped = await PassAsync(Reboot.AddMinutes(1));

        Assert.Equal((RebootScheduleOutcome.Skipped, RebootSkipReason.AgentCannotReboot), (skipped.LastOutcome, skipped.SkipReason));
        for (var minutes = 2; minutes < 300; minutes += 30)
        {
            await PassAsync(Reboot.AddMinutes(minutes));
            Assert.Empty(await ClaimTasksAsync(vps, Session));
        }

        Assert.Equal(RebootSkipReason.AgentCannotReboot, Assert.Single(Alerts()).Reason);
        Assert.Equal(orderAlreadyGiven ? 1 : 0, await OrdersAsync());
        Assert.False(await Db.Tasks.AnyAsync(task => task.Status == TaskExecutionStatus.Pending, Ct));
    }

    [Fact]
    public async Task An_order_no_agent_took_in_4_hours_is_withdrawn_with_an_alert()
    {
        var vps = await SeedAsync();
        await OrderedAsync(claimed: false, started: false);
        await PassAsync(Reboot.AddMinutes(239));
        Assert.Empty(Alerts());

        Assert.Equal(RebootSkipReason.NotRebooted, (await PassAsync(Reboot.AddMinutes(241))).SkipReason);

        Assert.Single(Alerts());
        Assert.Empty(await ClaimTasksAsync(vps, Session));
    }

    /// <summary>systemctl returned 0 and nothing happened: the same agent process goes on.</summary>
    [Fact]
    public async Task An_executed_order_without_a_reboot_raises_one_alert()
    {
        var vps = await SeedAsync();
        await EndAsync(await OrderedAsync(), Reboot.AddMinutes(1), TaskExecutionStatus.Success);
        await PassAsync(Reboot.AddMinutes(2));
        Assert.Empty(Alerts());
        await ReadHostAsync(vps, Reboot.AddMinutes(12));

        foreach (var minutes in new[] { 13, 60, 241, 300 })
            await PassAsync(Reboot.AddMinutes(minutes));

        Assert.Equal((RebootSkipReason.NotRebooted, 1, 1), ((await ScheduleAsync()).SkipReason, Alerts().Count, await OrdersAsync()));
    }

    /// <summary>An agent older than the journal fix: the first process after the reboot stopped before its heartbeat, and the next
    /// one compares two processes of the new boot. The night is said not done, never ordered again.</summary>
    [Fact]
    public async Task A_host_wrongly_said_not_rebooted_is_not_rebooted_again()
    {
        var vps = await SeedAsync();
        var order = await OrderedAsync();
        await ComeBackAsync(vps, Reboot.AddMinutes(5), hostRebooted: false);
        await EndAsync(order, Reboot.AddMinutes(5), TaskExecutionStatus.Failed, TaskFailureCodes.AgentSessionReplaced);
        await PassAsync(Reboot.AddMinutes(6));
        await ReadHostAsync(vps, Reboot.AddMinutes(7));
        await PassAsync(Reboot.AddMinutes(8));

        Assert.Equal(1, await OrdersAsync());
    }

    /// <summary>The process that takes the order may say only then how the one before it ended: that restart is not the order's.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task What_the_process_that_took_the_order_says_of_its_own_start_settles_nothing(bool hostRebooted)
    {
        var vps = await SeedAsync();
        var order = await OrderedAsync();
        await ChangeAsync(order, task => task.AssignedAgentSessionId = "agent-2");

        Assert.Equal("agent-2", await ComeBackAsync(vps, Reboot.AddMinutes(1), hostRebooted));

        var schedule = await ScheduleAsync();
        Assert.Equal(RebootScheduleOutcome.Ordered, schedule.LastOutcome);
        Assert.Null(schedule.OutcomeDetail);
    }

    [Fact]
    public async Task A_reboot_recorded_by_another_backend_during_a_pass_is_kept()
    {
        var vps = await SeedAsync();
        await EndAsync(await OrderedAsync(), Reboot.AddMinutes(3), TaskExecutionStatus.Timeout);
        var other = NewContext();
        _ = await other.ServerRebootSchedules.ToListAsync(Ct); // read before the heartbeat, tracked as still ordered
        await ComeBackAsync(vps, Reboot.AddMinutes(4), hostRebooted: true);

        await RunSchedulerAsync(other);
        await ReadHostAsync(vps, Reboot.AddMinutes(20));
        foreach (var minutes in new[] { 21, 60, 241 })
            await PassAsync(Reboot.AddMinutes(minutes));

        Assert.Equal((RebootScheduleOutcome.Rebooted, 1, 0), ((await ScheduleAsync()).LastOutcome, await OrdersAsync(), Alerts().Count));
    }

    /// <summary>Two backends each give an order; the first one is confirmed and runs before the second is tied to the schedule.</summary>
    [Fact]
    public async Task A_second_order_of_another_backend_is_never_confirmed_once_the_first_was_taken()
    {
        var vps = await SeedAsync();
        var other = NewContext();
        _ = await other.ServerRebootSchedules.ToListAsync(Ct); // read before the first order
        var first = await OrderedAsync();
        Assert.True(await ConfirmAsync(vps, first));
        await RunSchedulerAsync(other);
        var second = (await ScheduleAsync()).LastTaskId!.Value;
        Assert.NotEqual(first, second);

        Assert.False(await ConfirmAsync(vps, second));
        await EndAsync(first, Reboot.AddMinutes(3), TaskExecutionStatus.Timeout);
        Assert.False(await ConfirmAsync(vps, second));
        await RefuseAsync(second, Reboot.AddMinutes(4), RebootOrderRefusal.NotTheCurrentOrder);
        await ReadHostAsync(vps, Reboot.AddMinutes(5));
        await PassAsync(Reboot.AddMinutes(6));
        Assert.Equal(2, await OrdersAsync());

        await ComeBackAsync(vps, Reboot.AddMinutes(7), hostRebooted: true);
        Assert.Equal(RebootScheduleOutcome.Rebooted, (await PassAsync(Reboot.AddMinutes(8))).LastOutcome);
    }

    /// <summary>rb23: the database is restored by hand from a copy older than the order. Nothing here remembers it, so the
    /// occurrence is ordered again; the host does (<c>RebootOccurrenceJournalTests</c>) and refuses.</summary>
    [Theory]
    [InlineData(RebootOrderRefusal.AlreadyRebooted, RebootScheduleOutcome.Rebooted, 0)]
    [InlineData(RebootOrderRefusal.RebootAlreadyRun, RebootScheduleOutcome.Skipped, 1)]
    [InlineData(RebootOrderRefusal.RebootRecordUnavailable, RebootScheduleOutcome.Skipped, 1)]
    public async Task An_order_given_again_by_a_restored_database_ends_with_what_the_host_remembers(
        RebootOrderRefusal said, RebootScheduleOutcome outcome, int alerts)
    {
        var vps = await SeedAsync();
        Assert.True(await ConfirmAsync(vps, await OrderedAsync()));
        Db.Tasks.RemoveRange(await Db.Tasks.ToListAsync(Ct));
        var copy = await Db.ServerRebootSchedules.SingleAsync(Ct);
        (copy.LastHandledOccurrenceUtc, copy.LastOutcome, copy.LastOutcomeAtUtc, copy.LastOccurrenceUtc, copy.LastTaskId) =
            (null, RebootScheduleOutcome.None, null, null, null);
        await Db.SaveChangesAsync(Ct);
        Db.ChangeTracker.Clear();
        var session = await ComeBackAsync(vps, Reboot.AddMinutes(100), hostRebooted: true);
        await PassAsync(Reboot.AddMinutes(101));
        var again = Assert.Single(await ClaimTasksAsync(vps, session));
        Assert.True(await ConfirmAsync(vps, again.Id)); // this side alone would reboot the host a second time

        await RefuseAsync(again.Id, Reboot.AddMinutes(102), said);
        Assert.Null(await WaitAsync(vps));
        await ReadHostAsync(vps, Reboot.AddMinutes(103));
        foreach (var minutes in new[] { 104, 120, 239, 241, 300 })
            await PassAsync(Reboot.AddMinutes(minutes));

        Assert.Equal((outcome, 1, alerts), ((await ScheduleAsync()).LastOutcome, await OrdersAsync(), Alerts().Count));
    }

    [Fact]
    public async Task An_order_already_closed_is_no_longer_confirmed()
    {
        var vps = await SeedAsync();
        var order = await OrderedAsync();
        await EndAsync(order, Reboot.AddMinutes(3), TaskExecutionStatus.Timeout);

        Assert.False(await ConfirmAsync(vps, order));
    }
}
