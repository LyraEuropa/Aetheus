// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Tasks;
using Aetheus.Shared.Components.Servers;

namespace Aetheus.Back.Tests.Servers;

/// <summary>
/// rb23: an agent that still sends its heartbeats and no longer asks for its tasks. Its reboot order is closed after 5 minutes by
/// the real sweep and given again after its next reading, all through the 4 hours of the postponement. The work of the server is
/// kept away 10 minutes for them all, not 10 minutes for each.
/// </summary>
public sealed class ServerRebootUntakenOrderTests : ServerRebootOrderTestBase
{
    /// <summary>One minute of the night: a reading of the host, the scheduler, the sweep of the tasks nobody claims.</summary>
    private async Task<bool> MinuteAsync(int serverId, DateTime at)
    {
        At(at);
        await ReadHostAsync(serverId, at);
        await PassAsync(at.AddSeconds(30));
        foreach (var stale in await new TaskRepository(Db, Clock).GetStalePendingTasksAsync(TimeSpan.FromMinutes(5), Ct))
        {
            Db.ChangeTracker.Clear();
            await EndAsync(stale.Id, at.AddSeconds(30), TaskExecutionStatus.Timeout);
        }

        Db.ChangeTracker.Clear();
        var held = await WaitAsync(serverId) is not null;
        Assert.True(held || !await AwayAsync(serverId));
        return held;
    }

    private async Task<int> SeedSilentAsync()
    {
        var vps = await SeedAsync();
        await ChangeServerAsync(vps, server => server.AgentSessionLeaseExpiresAt = null); // it does not poll
        return vps;
    }

    [Fact]
    public async Task Orders_that_nobody_takes_hold_the_server_10_minutes_in_all()
    {
        var vps = await SeedSilentAsync();
        var held = new List<int>();
        for (var minute = 0; minute < 300; minute++)
            if (await MinuteAsync(vps, Reboot.AddMinutes(minute))) held.Add(minute);

        Assert.True(await OrdersAsync() > 10, "the order is still given again within the postponement");
        Assert.InRange(held.Count, 5, 11);
        Assert.InRange(held[^1], 5, 10);
        Assert.Equal(RebootSkipReason.NotRebooted, Assert.Single(Alerts()).Reason);
    }

    [Fact]
    public async Task An_agent_that_takes_the_order_after_all_holds_the_server_again()
    {
        var vps = await SeedSilentAsync();
        for (var minute = 0; minute < 60; minute++) await MinuteAsync(vps, Reboot.AddMinutes(minute));
        Assert.Null(await WaitAsync(vps));
        var order = (await ScheduleAsync()).LastTaskId!.Value;

        await ChangeAsync(order, task =>
        {
            (task.Status, task.AssignedAt, task.AssignedAgentSessionId) = (TaskExecutionStatus.Assigned, Reboot.AddMinutes(60), Session);
        });
        At(Reboot.AddMinutes(61));
        Assert.True(await ConfirmAsync(vps, order));

        Assert.NotNull(await WaitAsync(vps));
        At(Reboot.AddMinutes(69));
        Assert.NotNull(await WaitAsync(vps));
        At(Reboot.AddMinutes(70));
        Assert.Null(await WaitAsync(vps));
    }

    /// <summary>The 10 minutes count from the first order left untaken since the last one the agent answered.</summary>
    [Fact]
    public async Task An_order_the_agent_answered_starts_the_count_again()
    {
        var vps = await SeedSilentAsync();
        await RefuseAsync(await OrderedAsync(), Reboot.AddMinutes(1), RebootOrderRefusal.ServerBusy);
        await PassAsync(Reboot.AddMinutes(30));
        Assert.Equal(2, await OrdersAsync());

        At(Reboot.AddMinutes(39));
        Assert.NotNull(await WaitAsync(vps));
        At(Reboot.AddMinutes(40));
        Assert.Null(await WaitAsync(vps));
    }
}
