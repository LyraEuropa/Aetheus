// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using Aetheus.Back.Components.Audit;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Components.Servers;
using Aetheus.Back.Components.Servers.Events;
using Aetheus.Back.Components.Tasks;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Hubs;
using Aetheus.Back.Services;
using Aetheus.Back.Services.DomainEvents;
using Aetheus.Shared.Components.Servers;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Environment = Aetheus.Back.Data.Entities.Environment;

namespace Aetheus.Back.Tests.Servers;

/// <summary>
/// A scheduled reboot that was ordered and never happened is never lost in silence: its occurrence is ordered again within 4
/// hours when the order certainly never reached the reboot command, otherwise given up with an alert, and a reboot that did
/// happen is recorded as such whatever became of its task.
/// </summary>
public sealed class ServerRebootLostOrderTests : ServerRebootOrderTestBase
{
    private const int NightlyRun = 9;
    private const int DeploymentRun = 10;
    private const int ChildRun = 11;
    private const int GrandchildRun = 12;

    // ---------------------------------------------------------------- N1: an order that was lost

    [Fact]
    public async Task An_order_no_agent_ever_took_is_given_again_once_the_agent_reads_its_host()
    {
        var vps = await SeedAsync();
        var order = await OrderedAsync(claimed: false, started: false);
        await EndAsync(order, Reboot.AddMinutes(20), TaskExecutionStatus.Timeout);

        var waiting = await PassAsync(Reboot.AddMinutes(21));
        Assert.Equal((RebootScheduleOutcome.Postponed, 1), (waiting.LastOutcome, await OrdersAsync()));

        await ReadHostAsync(vps, Reboot.AddMinutes(40));
        Assert.Equal(RebootScheduleOutcome.Ordered, (await PassAsync(Reboot.AddMinutes(41))).LastOutcome);
        Assert.Equal(2, await OrdersAsync());
        Assert.Empty(Alerts());
    }

    /// <summary>An agent that took the order may have run it: even when its host is known not to have rebooted, the order is not
    /// given again that night (user decision of 2026-12-22).</summary>
    [Fact]
    public async Task An_order_cut_by_a_restart_of_the_agent_alone_is_said_not_done_and_never_given_again()
    {
        var vps = await SeedAsync();
        var order = await OrderedAsync();
        await ComeBackAsync(vps, Reboot.AddMinutes(3), hostRebooted: false);
        Assert.Null(await WaitAsync(vps)); // nothing to wait for: the host did not go down
        await EndAsync(order, Reboot.AddMinutes(3), TaskExecutionStatus.Failed, TaskFailureCodes.AgentSessionReplaced);

        var skipped = await PassAsync(Reboot.AddMinutes(4));
        Assert.Equal((RebootScheduleOutcome.Skipped, RebootSkipReason.NotRebooted, ServerRebootOutcomeDetails.HostNotRebooted),
            (skipped.LastOutcome, skipped.SkipReason, skipped.OutcomeDetail));
        await ReadHostAsync(vps, Reboot.AddMinutes(5));
        foreach (var minutes in new[] { 6, 60, 241 })
            await PassAsync(Reboot.AddMinutes(minutes));
        Assert.Equal((1, 1), (await OrdersAsync(), Alerts().Count));
    }

    [Fact]
    public async Task An_order_that_timed_out_in_the_hands_of_an_agent_still_there_is_said_not_done_and_never_given_again()
    {
        var vps = await SeedAsync();
        await EndAsync(await OrderedAsync(), Reboot.AddMinutes(3), TaskExecutionStatus.Timeout);
        // The same agent process beats, but the host may still be on its way down.
        await ReadHostAsync(vps, Reboot.AddMinutes(12));
        Assert.Equal(RebootScheduleOutcome.Ordered, (await PassAsync(Reboot.AddMinutes(12))).LastOutcome);

        await ReadHostAsync(vps, Reboot.AddMinutes(13));
        Assert.Equal(RebootSkipReason.NotRebooted, (await PassAsync(Reboot.AddMinutes(14))).SkipReason);
        await PassAsync(Reboot.AddMinutes(60));
        Assert.Equal((1, 1), (await OrdersAsync(), Alerts().Count));
    }

    [Fact]
    public async Task An_order_whose_confirmation_failed_is_given_again_after_a_new_reading()
    {
        var vps = await SeedAsync();
        await RefuseAsync(await OrderedAsync(), Reboot.AddMinutes(1), RebootOrderRefusal.NotTheCurrentOrder);

        Assert.Equal(RebootScheduleOutcome.Postponed, (await PassAsync(Reboot.AddMinutes(2))).LastOutcome);
        Assert.Equal(1, await OrdersAsync());
        await ReadHostAsync(vps, Reboot.AddMinutes(3));
        Assert.Equal(RebootScheduleOutcome.Ordered, (await PassAsync(Reboot.AddMinutes(4))).LastOutcome);
        Assert.Equal(2, await OrdersAsync());
    }

    /// <summary>The agent came back in a new session and nothing says whether its host rebooted (the backend restarted
    /// meanwhile): a second reboot would be blind, and silence would hide that the first one may not have happened.</summary>
    [Fact]
    public async Task An_order_whose_end_stays_unknown_is_never_given_twice_and_raises_an_alert_after_4_hours()
    {
        var vps = await SeedAsync();
        await EndAsync(await OrderedAsync(), Reboot.AddMinutes(3), TaskExecutionStatus.Failed, TaskFailureCodes.AgentSessionReplaced);
        await ReadHostAsync(vps, Reboot.AddMinutes(20), session: "agent-2");

        foreach (var minutes in new[] { 21, 120, 239 })
            await PassAsync(Reboot.AddMinutes(minutes));
        Assert.Equal(1, await OrdersAsync());
        Assert.Empty(Alerts());

        var skipped = await PassAsync(Reboot.AddMinutes(241));
        Assert.Equal((RebootScheduleOutcome.Skipped, RebootSkipReason.RebootUnknown), (skipped.LastOutcome, skipped.SkipReason));
        Assert.Equal(RebootSkipReason.RebootUnknown, Assert.Single(Alerts()).Reason);
        await PassAsync(Reboot.AddMinutes(242));
        Assert.Single(Alerts());
        Assert.Equal(1, await OrdersAsync());
    }

    [Fact]
    public async Task A_reboot_command_that_failed_is_given_up_with_an_alert()
    {
        await SeedAsync();
        await EndAsync(await OrderedAsync(), Reboot.AddMinutes(1), TaskExecutionStatus.Failed, reason: "systemctl reboot failed (exit 1)");

        var skipped = await PassAsync(Reboot.AddMinutes(2));

        Assert.Equal(RebootSkipReason.NotRebooted, skipped.SkipReason);
        Assert.Contains("systemctl reboot failed (exit 1)", Assert.Single(Alerts()).ToString(), StringComparison.Ordinal);
        Assert.Equal(1, await OrdersAsync());
    }

    [Theory]
    [InlineData(RebootOrderRefusal.ServerBusy)]
    [InlineData(RebootOrderRefusal.PackagesInstalling)]
    public async Task An_order_refused_as_the_4_hours_end_raises_an_alert(RebootOrderRefusal refusal)
    {
        await SeedAsync();
        await RefuseAsync(await OrderedAsync(), Reboot.AddMinutes(239), refusal);

        Assert.Equal(RebootSkipReason.NotRebooted, (await PassAsync(Reboot.AddMinutes(241))).SkipReason);
        Assert.Single(Alerts());
    }

    [Fact]
    public async Task An_order_the_schedule_never_learnt_of_is_given_again()
    {
        await SeedAsync();
        await OrderedAsync(claimed: false, started: false);
        // The write that ties the order to its schedule was lost: the agent's confirmation refuses that order.
        (await Db.ServerRebootSchedules.SingleAsync(Ct)).LastTaskId = null;
        await Db.SaveChangesAsync(Ct);
        Db.ChangeTracker.Clear();

        var ordered = await PassAsync(Reboot.AddMinutes(2));

        Assert.NotNull(ordered.LastTaskId);
        Assert.Equal(2, await OrdersAsync());
    }

    [Theory]
    [InlineData(RebootOrderRefusal.ScheduleDisabled)]
    [InlineData(RebootOrderRefusal.ScheduleChanged)]
    public async Task An_order_refused_because_someone_changed_the_schedule_is_not_given_again(RebootOrderRefusal refusal)
    {
        var vps = await SeedAsync();
        await RefuseAsync(await OrderedAsync(), Reboot.AddMinutes(1), refusal);
        await ReadHostAsync(vps, Reboot.AddMinutes(2));

        await PassAsync(Reboot.AddMinutes(3));

        Assert.Equal(1, await OrdersAsync());
        Assert.Empty(Alerts());
    }

    [Fact]
    public async Task A_cancelled_order_is_not_given_again()
    {
        var vps = await SeedAsync();
        await EndAsync(await OrderedAsync(started: false), Reboot.AddMinutes(1), TaskExecutionStatus.Cancelled);
        await ReadHostAsync(vps, Reboot.AddMinutes(2));

        await PassAsync(Reboot.AddMinutes(3));

        Assert.Equal(1, await OrdersAsync());
        Assert.Empty(Alerts());
    }

    // ---------------------------------------------------------------- N2: a deployment and the runs it triggered

    [Fact]
    public async Task The_runs_a_production_deployment_triggered_go_on_with_it_at_any_depth_even_only_queued()
    {
        var vps = await SeedAsync();
        await SeedDeploymentAsync();
        await StepAsync(vps, DeploymentRun, "Up", TaskExecutionStatus.Success, isDeployment: true);
        await StepAsync(vps, ChildRun, "Verify", TaskExecutionStatus.Pending);
        await StepAsync(vps, GrandchildRun, "Smoke", TaskExecutionStatus.Pending);
        // Each trigger step runs on the backend until the run it started ends.
        foreach (var (run, started) in new[] { (DeploymentRun, ChildRun), (ChildRun, GrandchildRun) })
        {
            Db.PipelineStepRuns.Add(new PipelineStepRun
            {
                PipelineRunId = run,
                StageName = "Trigger",
                StepName = "trigger",
                Status = TaskExecutionStatus.Running,
                TriggeredRunId = started
            });
        }

        await Db.SaveChangesAsync(Ct);
        await StepAsync(vps, NightlyRun, "Build", TaskExecutionStatus.Pending);

        // The reboot waits for the deployment, which waits for the run it triggered: that one must not wait for the reboot.
        var postponed = await PassAsync(Reboot.AddSeconds(30));
        Assert.Equal(RebootScheduleOutcome.Postponed, postponed.LastOutcome);
        Assert.Contains("aetheus-deploy-prod", postponed.OutcomeDetail, StringComparison.Ordinal);

        Assert.Null(await WaitAsync(vps, ChildRun));
        Assert.Null(await WaitAsync(vps, GrandchildRun));
        Assert.NotNull(await WaitAsync(vps, NightlyRun));
        Assert.Equal(["Smoke", "Verify"], (await ClaimAsync(vps)).Order());
    }

    private async Task SeedDeploymentAsync()
    {
        var environment = new Environment { Name = "prod", Type = EnvironmentType.Production };
        Db.Environments.Add(environment);
        foreach (var (id, name) in new[]
                 {
                     (NightlyRun, "aetheus-nightly"), (DeploymentRun, "aetheus-deploy-prod"), (ChildRun, "aetheus-verify"),
                     (GrandchildRun, "aetheus-smoke")
                 })
        {
            Db.PipelineRuns.Add(new PipelineRun
            {
                Id = id,
                Status = PipelineStatus.Running,
                StartedAt = Evening,
                Pipeline = new Pipeline { Name = name }
            });
        }

        await Db.SaveChangesAsync(Ct);
        await new PipelineResourceLockRepository(Db, Clock).TryAcquireAsync(
            DeploymentRun, [PipelineEnvironmentLockGate.Key(environment.Id)], Ct);
        Db.ChangeTracker.Clear();
    }

    private async Task StepAsync(int serverId, int runId, string stage, TaskExecutionStatus status, bool isDeployment = false)
    {
        var started = status == TaskExecutionStatus.Pending ? (DateTime?)null : Evening;
        Db.Tasks.Add(new ServerTask
        {
            ServerId = serverId,
            Name = stage,
            Status = status,
            Operation = OperationKind.PipelineDeploy,
            PipelineRunId = runId,
            CreatedAt = Evening,
            AssignedAt = started,
            StartedAt = started,
            PipelineStepRun = new PipelineStepRun
            {
                PipelineRunId = runId,
                StageName = stage,
                StepName = "step",
                Status = status,
                ServerId = serverId,
                IsDeployment = isDeployment
            }
        });
        await Db.SaveChangesAsync(Ct);
        Db.ChangeTracker.Clear();
    }

    private async Task<List<string>> ClaimAsync(int serverId)
    {
        var claimed = await new TaskRepository(Db, Clock).ClaimPendingTasksAsync(serverId, 10, Session, ct: Ct);
        Db.ChangeTracker.Clear();
        return claimed.ConvertAll(task => task.Name);
    }

    // ---------------------------------------------------------------- N3: no gap after a refusal

    [Theory]
    [InlineData(RebootOrderRefusal.ServerBusy)]
    [InlineData(RebootOrderRefusal.PackagesInstalling)]
    public async Task No_new_stage_slips_in_between_a_refusal_and_the_next_pass(RebootOrderRefusal refusal)
    {
        var vps = await SeedAsync();
        await SeedDeploymentAsync();
        var order = await OrderedAsync();
        await RefuseAsync(order, Reboot.AddSeconds(40), refusal);
        await StepAsync(vps, NightlyRun, "Build", TaskExecutionStatus.Pending);

        At(Reboot.AddSeconds(41));

        Assert.NotNull(await WaitAsync(vps, NightlyRun));
        Assert.Empty(await ClaimAsync(vps));
        // The deployment that makes the server busy goes on.
        await StepAsync(vps, DeploymentRun, "Up", TaskExecutionStatus.Running, isDeployment: true);
        Assert.Null(await WaitAsync(vps, DeploymentRun));
        // Bounded like any postponement.
        At(Reboot + ServerRebootOrder.MaxPostponement);
        Assert.Null(await WaitAsync(vps, NightlyRun));
    }

    // ---------------------------------------------------------------- N4: a reboot that happened

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_reboot_that_happened_is_recorded_as_done_whatever_became_of_its_task_and_of_the_backend(bool backendRestarted)
    {
        var vps = await SeedAsync();
        var order = await OrderedAsync();

        await ComeBackAsync(vps, Reboot.AddMinutes(3), hostRebooted: true);
        await EndAsync(order, Reboot.AddMinutes(3), TaskExecutionStatus.Failed, TaskFailureCodes.AgentSessionReplaced);
        // The backend that runs on the rebooted host starts with an empty memory.
        if (backendRestarted) RestartBackend();
        Assert.Null(await WaitAsync(vps));
        await ReadHostAsync(vps, Reboot.AddMinutes(20));
        foreach (var minutes in new[] { 4, 30, 241 })
            await PassAsync(Reboot.AddMinutes(minutes));

        var schedule = await Db.ServerRebootSchedules.AsNoTracking().SingleAsync(Ct);
        Assert.Equal((RebootScheduleOutcome.Rebooted, Reboot.AddMinutes(3)), (schedule.LastOutcome, schedule.LastOutcomeAtUtc));
        Assert.Equal(1, await OrdersAsync());
        Assert.Empty(Alerts());

        // The next night is ordered as usual.
        await PassAsync(Reboot.AddDays(1).AddSeconds(30));
        Assert.Equal(2, await OrdersAsync());
    }

    [Fact]
    public async Task A_reboot_reported_before_any_order_was_taken_settles_nothing()
    {
        var vps = await SeedAsync();
        await OrderedAsync(claimed: false, started: false);

        await ComeBackAsync(vps, Reboot.AddMinutes(1), hostRebooted: true);

        Assert.Equal(RebootScheduleOutcome.Ordered, (await Db.ServerRebootSchedules.AsNoTracking().SingleAsync(Ct)).LastOutcome);
    }

    // ---------------------------------------------------------------- N6: which absences are a planned reboot

    [Fact]
    public async Task A_server_is_away_for_the_reboot_Aetheus_ordered_until_its_agent_is_back()
    {
        var vps = await SeedAsync();
        At(Reboot.AddSeconds(10));
        Assert.False(await AwayAsync(999, vps)); // due, not ordered yet
        await OrderedAsync();
        At(Reboot.AddMinutes(2));
        Assert.True(await AwayAsync(999, vps));
        await ComeBackAsync(vps, Reboot.AddMinutes(3), hostRebooted: true);
        Assert.False(await AwayAsync(999, vps));
    }

    [Fact]
    public async Task A_windows_host_is_away_for_the_reboot_its_own_planner_announced_and_only_then()
    {
        var pc = new Server
        {
            Name = "zz-pc",
            Hostname = "zz-pc",
            OrganizationId = 1,
            OsType = OsType.Windows,
            MachineRebootJson = JsonSerializer.Serialize(new MachineRebootDataDto
            {
                Collected = true,
                Entries = [new MachineRebootEntryDto { Source = MachineRebootSource.Cron, CronExpression = "5 2 * * *", TimeZoneId = "Europe/Paris", Detail = "planned" }]
            })
        };
        Db.Servers.Add(pc);
        await Db.SaveChangesAsync(Ct);
        var reader = new ServerRebootProgressReader(new ServerRebootRepository(Db), Clock);

        At(Reboot.AddMinutes(5));
        Assert.True(await reader.IsAnyAwayForPlannedRebootAsync([pc.Id], Ct));
        At(Reboot.AddMinutes(40));
        Assert.False(await reader.IsAnyAwayForPlannedRebootAsync([pc.Id], Ct));
        Assert.False(await reader.IsAnyAwayForPlannedRebootAsync([], Ct));
    }
}
