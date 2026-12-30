// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Components.Servers;
using Aetheus.Back.Components.Shared;
using Aetheus.Back.Data.Entities;
using Aetheus.Shared.Components.Servers;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Environment = Aetheus.Back.Data.Entities.Environment;

namespace Aetheus.Back.Tests.Servers;

/// <summary>
/// User decision of 2026-12-23: the hour of the reboot is kept. What is cut at the hour, what is cut 10 minutes later and what the
/// reboot still waits for, with the real scheduler and the real reads; the cancellation itself is a double here
/// (<see cref="RebootCutDouble"/>) and the real one in the integration tests. No host is ever rebooted.
/// </summary>
public sealed class ServerRebootCutTests : ServerRebootOrderTestBase
{
    private const int BuildRun = 9;
    private const int DeploymentRun = 10;

    private async Task<int> RunningAsync(
        int serverId, string name, int? runId, bool? deploys = false, OperationKind operation = OperationKind.PipelineDeploy)
    {
        if (runId is { } id && !await Db.PipelineRuns.AnyAsync(run => run.Id == id, Ct))
            Db.PipelineRuns.Add(new PipelineRun { Id = id, Status = PipelineStatus.Running, StartedAt = Evening, Pipeline = new Pipeline { Name = $"pipeline-{id}" } });
        var task = new ServerTask
        {
            ServerId = serverId,
            Name = name,
            Operation = operation,
            Status = TaskExecutionStatus.Running,
            CreatedAt = Evening,
            AssignedAt = Evening,
            StartedAt = Evening,
            PipelineRunId = runId,
            PipelineStepRun = runId is null ? null : new PipelineStepRun
            {
                PipelineRunId = runId.Value,
                StageName = "Stage",
                StepName = name,
                Status = TaskExecutionStatus.Running,
                ServerId = serverId,
                IsDeployment = deploys
            }
        };
        Db.Tasks.Add(task);
        await Db.SaveChangesAsync(Ct);
        Db.ChangeTracker.Clear();
        return task.Id;
    }

    /// <summary>The run holds a production environment, as its dispatch leaves it once its approval is given.</summary>
    private async Task HoldProductionAsync(int runId)
    {
        var environment = new Environment { Name = "prod", Type = EnvironmentType.Production };
        Db.Environments.Add(environment);
        await Db.SaveChangesAsync(Ct);
        await new PipelineResourceLockRepository(Db, Clock).TryAcquireAsync(runId, [PipelineEnvironmentLockGate.Key(environment.Id)], Ct);
        Db.ChangeTracker.Clear();
    }

    private async Task<TaskExecutionStatus> StatusAsync(int taskId) =>
        (await Db.Tasks.AsNoTracking().SingleAsync(task => task.Id == taskId, Ct)).Status;

    [Fact]
    public async Task A_step_that_runs_at_the_hour_is_cut_said_and_the_order_leaves_in_the_same_pass()
    {
        var vps = await SeedAsync();
        var build = await RunningAsync(vps, "Build - app", BuildRun);

        await PassAsync(Reboot.AddSeconds(-1));
        Assert.Equal(TaskExecutionStatus.Running, await StatusAsync(build));
        Assert.Empty(CutRuns);

        var schedule = await PassAsync(Reboot.AddSeconds(30));

        Assert.Equal((RebootScheduleOutcome.Ordered, 1), (schedule.LastOutcome, await OrdersAsync()));
        Assert.Equal(TaskExecutionStatus.Cancelled, await StatusAsync(build));
        Assert.Equal((BuildRun, "Cut by the scheduled reboot of server 'zz-vps-01'"), Assert.Single(CutRuns));
        await Audit.Received(1).LogAsync("ServerRebootTaskCut", "ServerReboot", vps,
            $"occurrence 2026-12-21 01:05 UTC: run {BuildRun} of pipeline-{BuildRun}, step Build - app (task {build}): Cut by the scheduled reboot of server 'zz-vps-01'",
            Arg.Any<CancellationToken>());
        Assert.Contains(CutLogger.Entries, entry => entry.Message.Contains($"Build - app (task {build}) of run {BuildRun}", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(null)] // dispatched by a version that did not record the role: it may be a deployment
    public async Task A_deployment_outside_production_is_cut_10_minutes_after_the_hour(bool? deploys)
    {
        var vps = await SeedAsync();
        var deploy = await RunningAsync(vps, "Deploy - qa", DeploymentRun, deploys);

        foreach (var minutes in new[] { 0.5, 9.5 })
        {
            Assert.Equal("Deploy - qa", (await PassAsync(Reboot.AddMinutes(minutes))).OutcomeDetail);
            Assert.Equal(TaskExecutionStatus.Running, await StatusAsync(deploy));
        }

        Assert.Equal(RebootScheduleOutcome.Ordered, (await PassAsync(Reboot.AddMinutes(10))).LastOutcome);
        Assert.Equal(TaskExecutionStatus.Cancelled, await StatusAsync(deploy));
    }

    /// <summary>The step beside the deployment is not cut in vain either: the reboot cannot leave before the deployment ends.</summary>
    [Fact]
    public async Task A_production_deployment_is_never_cut_and_the_order_follows_its_end()
    {
        var vps = await SeedAsync();
        var up = await RunningAsync(vps, "Up - prod", DeploymentRun, deploys: true);
        await HoldProductionAsync(DeploymentRun);
        var build = await RunningAsync(vps, "Build - app", BuildRun);

        foreach (var minutes in new[] { 0.5, 11, 90, 200 })
            Assert.Equal(RebootScheduleOutcome.Postponed, (await PassAsync(Reboot.AddMinutes(minutes))).LastOutcome);
        Assert.Equal((TaskExecutionStatus.Running, TaskExecutionStatus.Running), (await StatusAsync(up), await StatusAsync(build)));

        await EndAsync(up, Reboot.AddMinutes(201), TaskExecutionStatus.Success);
        (await Db.PipelineRuns.SingleAsync(run => run.Id == DeploymentRun, Ct)).Status = PipelineStatus.Success;
        await Db.SaveChangesAsync(Ct);
        Assert.Equal(RebootScheduleOutcome.Ordered, (await PassAsync(Reboot.AddMinutes(202))).LastOutcome);
        Assert.Equal(BuildRun, Assert.Single(CutRuns).RunId);
    }

    /// <summary>Cancelling a run cancels what it triggered: a candidate whose deployment is under way on another server is left alone.</summary>
    [Fact]
    public async Task A_run_whose_production_deployment_is_under_way_elsewhere_is_never_cut()
    {
        var vps = await SeedAsync();
        var parent = await RunningAsync(vps, "Watch - candidate", BuildRun);
        await RunningAsync(vps + 100, "Up - prod", DeploymentRun, deploys: true);
        await HoldProductionAsync(DeploymentRun);
        Db.PipelineStepRuns.Add(new PipelineStepRun
        {
            PipelineRunId = BuildRun,
            StageName = "Deploy",
            StepName = "trigger",
            Status = TaskExecutionStatus.Running,
            TriggeredRunId = DeploymentRun
        });
        await Db.SaveChangesAsync(Ct);

        await PassAsync(Reboot.AddMinutes(15));

        Assert.Equal(TaskExecutionStatus.Running, await StatusAsync(parent));
        Assert.Empty(CutRuns);
    }

    [Theory]
    [InlineData(OperationKind.AgentSelfUpdate, false)]
    [InlineData(OperationKind.AgentSelfUpdate, true)]
    [InlineData(OperationKind.SystemUpdateBeforeReboot, false)]
    [InlineData(OperationKind.PipelineDeploy, false)] // a server action, for example a backup
    public async Task What_no_pipeline_runs_and_the_updates_are_never_cut(OperationKind operation, bool inARun)
    {
        var vps = await SeedAsync();
        var task = await RunningAsync(vps, "Kept", inARun ? BuildRun : null, operation: operation);

        foreach (var minutes in new[] { 0.5, 11, 230 })
            Assert.Equal((RebootScheduleOutcome.Postponed, "Kept"), await OutcomeAsync(Reboot.AddMinutes(minutes)));

        Assert.Equal(TaskExecutionStatus.Running, await StatusAsync(task));
        Assert.Empty(CutRuns);
    }

    private async Task<(RebootScheduleOutcome, string?)> OutcomeAsync(DateTime at)
    {
        var schedule = await PassAsync(at);
        return (schedule.LastOutcome, schedule.OutcomeDetail);
    }

    [Theory]
    [InlineData(ServerRebootOutcomeDetails.DpkgLockHeld, null, null, true)]
    [InlineData(null, "dpkg was interrupted", null, true)]
    [InlineData(null, null, "/proc/locks could not be read", true)]
    [InlineData(null, null, null, false)] // an agent that checks no package
    public async Task Nothing_is_cut_while_the_packages_keep_the_reboot_from_leaving(
        string? activity, string? interrupted, string? unknown, bool packageChecked)
    {
        var vps = await SeedAsync();
        var build = await RunningAsync(vps, "Build - app", BuildRun);
        await ChangeServerAsync(vps, server => server.MachineRebootJson = JsonSerializer.Serialize(new MachineRebootDataDto
        {
            Collected = true,
            PackageActivity = activity,
            PackagesInterrupted = interrupted,
            PackageStateUnknown = unknown,
            CollectedAtUtc = packageChecked ? Evening : null,
            ReceivedAtUtc = Evening
        }));

        foreach (var minutes in new[] { 0.5, 15, 90 })
            await PassAsync(Reboot.AddMinutes(minutes));

        Assert.Equal((0, TaskExecutionStatus.Running), (await OrdersAsync(), await StatusAsync(build)));
        Assert.Empty(CutRuns);
    }

    /// <summary>A run that cannot be cancelled is said in the log; the run beside it is cut, and the reboot waits for the first by
    /// its name until the next pass cuts it.</summary>
    [Fact]
    public async Task A_run_that_cannot_be_cut_does_not_keep_the_others()
    {
        var vps = await SeedAsync();
        var stuck = await RunningAsync(vps, "Build - stuck", BuildRun);
        var other = await RunningAsync(vps, "Build - other", 11);
        UncancellableRuns.Add(BuildRun);

        Assert.Equal((RebootScheduleOutcome.Postponed, "Build - stuck"), await OutcomeAsync(Reboot.AddSeconds(30)));
        Assert.Equal((TaskExecutionStatus.Running, TaskExecutionStatus.Cancelled), (await StatusAsync(stuck), await StatusAsync(other)));
        Assert.Contains(CutLogger.Entries, entry => entry.Level == Microsoft.Extensions.Logging.LogLevel.Error);

        UncancellableRuns.Clear();
        Assert.Equal(RebootScheduleOutcome.Ordered, (await PassAsync(Reboot.AddSeconds(90))).LastOutcome);
    }

    // ---------------------------------------------------------------- an order refused again and again (night of 2026-12-23)

    /// <summary>One minute of that night: a clean reading, a pass, and an agent that refuses the order it is given.</summary>
    private async Task MinuteAsync(int vps, int minute, RebootOrderRefusal refusal)
    {
        var at = Reboot.AddMinutes(minute);
        await ReadHostAsync(vps, at);
        await PassAsync(at.AddSeconds(20));
        var open = await Db.Tasks.AsNoTracking()
            .Where(task => task.Operation == OperationKind.ServerReboot && task.Status == TaskExecutionStatus.Pending).ToListAsync(Ct);
        foreach (var order in open)
        {
            await ChangeAsync(order.Id, task => (task.AssignedAt, task.AssignedAgentSessionId) = (at.AddSeconds(25), Session));
            await RefuseAsync(order.Id, at.AddSeconds(26), refusal);
        }
    }

    [Theory]
    [InlineData(RebootOrderRefusal.NotTheCurrentOrder)]
    [InlineData(RebootOrderRefusal.ServerBusy)]
    public async Task Three_identical_refusals_are_said_at_once_then_the_orders_are_spaced_and_nothing_more_is_held_or_cut(RebootOrderRefusal refusal)
    {
        var vps = await SeedAsync();
        for (var minute = 0; minute <= 3; minute++) await MinuteAsync(vps, minute, refusal);

        var alert = Assert.Single(Alerts());
        Assert.Contains($"refused 3 orders in a row ({refusal}", alert.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("lost", alert.Message, StringComparison.Ordinal);
        Assert.Equal((RebootScheduleOutcome.Postponed, ServerRebootOutcomeDetails.OrderRefused + refusal),
            ((await ScheduleAsync()).LastOutcome, (await ScheduleAsync()).OutcomeDetail));

        // The server works again 10 minutes after the hour, and no step is cut for an order that would be refused.
        At(Reboot + ServerRebootProgress.SilentAgentBound);
        Assert.Null(await WaitAsync(vps));
        var build = await RunningAsync(vps, "Build - app", BuildRun);
        for (var minute = 11; minute < 60; minute++) await MinuteAsync(vps, minute, refusal);
        Assert.Equal((3, TaskExecutionStatus.Running), (await OrdersAsync(), await StatusAsync(build)));
        Assert.Equal(ServerRebootOutcomeDetails.OrderRefused + refusal, (await ScheduleAsync()).OutcomeDetail);
        Assert.Null(await WaitAsync(vps));

        // Idle: tried again every 30 minutes, without another alert.
        await EndAsync(build, Reboot.AddMinutes(60), TaskExecutionStatus.Success);
        for (var minute = 60; minute < 240; minute++) await MinuteAsync(vps, minute, refusal);
        Assert.InRange(await OrdersAsync(), 8, 9);
        Assert.Single(Alerts());

        Assert.Equal(RebootSkipReason.NotRebooted, (await PassAsync(Reboot.AddMinutes(241))).SkipReason);
        Assert.Contains(refusal.ToString(), Alerts()[^1].Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Two_refusals_then_another_reason_are_not_called_repeated()
    {
        var vps = await SeedAsync();
        await MinuteAsync(vps, 0, RebootOrderRefusal.NotTheCurrentOrder);
        await MinuteAsync(vps, 1, RebootOrderRefusal.NotTheCurrentOrder);
        await MinuteAsync(vps, 2, RebootOrderRefusal.ServerBusy);
        await MinuteAsync(vps, 3, RebootOrderRefusal.ServerBusy);

        Assert.Empty(Alerts());
        Assert.Equal(4, await OrdersAsync());
    }
}
