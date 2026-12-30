// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Components.Tasks;
using Aetheus.Shared.Components.Tasks;
using Microsoft.EntityFrameworkCore;

namespace Aetheus.Back.IntegrationTests;

/// <summary>
/// D21-27 on a real PostgreSQL: what the claim hands to the agent of a server limited to one pipeline run at a time. A
/// deployment never waits for a place and, once begun, keeps the server until it ends, the wait for Confirm included; an
/// abandoned one gives the server back. The nightly of these tests is always older than the deployment, so the oldest run
/// first rule alone would give it the place.
/// </summary>
public sealed class PipelineRunPlaceIntegrationTests(PostgresFixture fixture) : PipelineRunPlaceTestBase(fixture)
{
    [Theory]
    [InlineData(OperationKind.BlueGreenSwitch)]
    [InlineData(OperationKind.PipelineSmoke)]
    [InlineData(OperationKind.PipelineCreateRelease)]
    [InlineData(OperationKind.None)]
    public async Task AfterSwitch_EvidenceGoesFirst_AndTheOlderNightlyWaits(OperationKind evidence)
    {
        await SeedServerAsync();
        var nightly = await RunAsync("aetheus-nightly", minutesAgo: 60);
        var deployment = await RunAsync("aetheus-deploy-prod", minutesAgo: 5);
        await StepAsync(deployment, "Switch", TaskExecutionStatus.Success, deploys: true);
        var compile = await StepAsync(nightly, "Compile", TaskExecutionStatus.Pending);

        // Between Switch and Evidence nothing of the deployment is queued: the 22-minute compilation must not start.
        Assert.Empty(await ClaimAsync());

        var next = await StepAsync(deployment, "Evidence", TaskExecutionStatus.Pending, deploys: true, operation: evidence);
        Assert.Equal([next], await ClaimAsync());
        await CompleteAsync(next);
        Assert.Empty(await ClaimAsync());

        await EndRunAsync(deployment, PipelineStatus.Success);
        Assert.Equal([compile], await ClaimAsync());
    }

    [Fact]
    public async Task WaitingForConfirm_KeepsTheServer_ForTheWholeDelayOfTheApproval()
    {
        await SeedServerAsync();
        var nightly = await RunAsync("aetheus-nightly", minutesAgo: 60);
        var deployment = await RunAsync("aetheus-deploy-prod", minutesAgo: 5, PipelineStatus.WaitingForApproval);
        await StepAsync(deployment, "Evidence", TaskExecutionStatus.Success, deploys: true);
        await ApprovalAsync(deployment, "Confirm", timeoutMinutes: 60);
        var compile = await StepAsync(nightly, "Compile", TaskExecutionStatus.Pending);

        Assert.Empty(await ClaimAsync());
        // Longer than the idle limit: an approval pending is not an abandon.
        Clock.Advance(TimeSpan.FromMinutes(55));
        Assert.Empty(await ClaimAsync());

        // Expired, and left to the reconciliation sweep for its settlement time only.
        Clock.Advance(TimeSpan.FromMinutes(6));
        Assert.Empty(await ClaimAsync());
        Clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal([compile], await ClaimAsync());
    }

    [Fact]
    public async Task ApprovedConfirm_KeepsTheServer_UntilTheConfirmStepIsHandedOut()
    {
        await SeedServerAsync();
        var nightly = await RunAsync("aetheus-nightly", minutesAgo: 60);
        var deployment = await RunAsync("aetheus-deploy-prod", minutesAgo: 40);
        await StepAsync(deployment, "Evidence", TaskExecutionStatus.Success, deploys: true);
        Clock.Advance(TimeSpan.FromMinutes(30));
        await ApprovalAsync(deployment, "Confirm", timeoutMinutes: 60, resolved: true);
        await StepAsync(nightly, "Compile", TaskExecutionStatus.Pending);

        Assert.Empty(await ClaimAsync());
        var confirm = await StepAsync(
            deployment, "Confirm", TaskExecutionStatus.Pending, deploys: true, operation: OperationKind.BlueGreenCommit);
        Assert.Equal([confirm], await ClaimAsync());
    }

    [Theory]
    [InlineData("aetheus-deploy-prod", "Rollback", OperationKind.BlueGreenRollback)]
    [InlineData("aetheus-deploy-prod", "Demote release", OperationKind.PipelineCreateRelease)]
    [InlineData("aetheus-revert-prod", "Revert", OperationKind.None)]
    public async Task UrgentDeploymentStep_IsHandedOut_WhileTheNightlyExecutes(string pipeline, string stage, OperationKind operation)
    {
        await SeedServerAsync();
        var nightly = await RunAsync("aetheus-nightly", minutesAgo: 60);
        var urgent = await RunAsync(pipeline, minutesAgo: 1);
        await StepAsync(nightly, "Compile", TaskExecutionStatus.Running);
        var step = await StepAsync(urgent, stage, TaskExecutionStatus.Pending, deploys: true, operation: operation);
        var nextNightly = await StepAsync(nightly, "Unit tests", TaskExecutionStatus.Pending);

        // The compilation in progress ends on its own; no further step of the nightly joins it.
        Assert.Equal([step], await ClaimAsync());
        Assert.Equal(TaskExecutionStatus.Pending, await StatusAsync(nextNightly));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeploymentWaitingForItsFirstApproval_HoldsNothing(bool workspacePrepared)
    {
        await SeedServerAsync();
        var nightly = await RunAsync("aetheus-nightly", minutesAgo: 60);
        var deployment = await RunAsync("aetheus-deploy-prod", minutesAgo: 5, PipelineStatus.WaitingForApproval);
        if (workspacePrepared)
            await StepAsync(deployment, "System:Prepare", TaskExecutionStatus.Success, deploys: true, system: true);
        await ApprovalAsync(deployment, "Verify", timeoutMinutes: 60);
        var compile = await StepAsync(nightly, "Compile", TaskExecutionStatus.Pending);

        Assert.Equal([compile], await ClaimAsync());
    }

    [Fact]
    public async Task CandidateWaitingForItsChildren_TakesNoPlace_AndTheChildrenPassOneByOne()
    {
        await SeedServerAsync();
        var candidate = await RunAsync("aetheus-candidate", minutesAgo: 10);
        var ci = await RunAsync("aetheus-ci", minutesAgo: 8);
        var quality = await RunAsync("aetheus-quality", minutesAgo: 7);
        await StepAsync(candidate, "Prepare", TaskExecutionStatus.Success);
        await TriggerAsync(candidate, "CI", ci);
        await TriggerAsync(candidate, "Quality", quality);
        var compile = await StepAsync(ci, "Compile", TaskExecutionStatus.Pending);
        var scan = await StepAsync(quality, "Scan", TaskExecutionStatus.Pending);

        Assert.Equal([compile], await ClaimAsync());
        Assert.Empty(await ClaimAsync());
        await CompleteAsync(compile);
        Assert.Equal([scan], await ClaimAsync());
    }

    [Fact]
    public async Task DeploymentWaitingForAChildRun_LetsTheChildAndItsOwnChildPass()
    {
        await SeedServerAsync();
        var nightly = await RunAsync("aetheus-nightly", minutesAgo: 60);
        var deployment = await RunAsync("aetheus-deploy-prod", minutesAgo: 10);
        var child = await RunAsync("aetheus-smoke-prod", minutesAgo: 2);
        var grandChild = await RunAsync("aetheus-probe", minutesAgo: 1);
        await StepAsync(deployment, "Switch", TaskExecutionStatus.Success, deploys: true);
        await TriggerAsync(deployment, "Smoke", child);
        await TriggerAsync(child, "Probe", grandChild);
        await StepAsync(nightly, "Compile", TaskExecutionStatus.Pending);
        var smoke = await StepAsync(child, "Smoke", TaskExecutionStatus.Pending);
        var probe = await StepAsync(grandChild, "Probe", TaskExecutionStatus.Pending);

        Assert.Equal([smoke, probe], await ClaimAsync());
    }

    [Fact]
    public async Task TwoDeploymentsOnTheSameServer_NeverHoldEachOther()
    {
        await SeedServerAsync();
        var first = await RunAsync("aetheus-deploy-prod", minutesAgo: 10);
        var second = await RunAsync("atlas-deploy-prod", minutesAgo: 5);
        await StepAsync(first, "Switch", TaskExecutionStatus.Success, deploys: true);
        await StepAsync(second, "Switch", TaskExecutionStatus.Success, deploys: true);
        var firstNext = await StepAsync(first, "Evidence", TaskExecutionStatus.Pending, deploys: true);
        // A stage without the role in a run that deploys (Record release) goes with its run.
        var secondNext = await StepAsync(second, "Record release", TaskExecutionStatus.Pending);

        Assert.Equal([firstNext, secondNext], await ClaimAsync());
    }

    [Theory]
    [InlineData(PipelineStatus.Cancelled)]
    [InlineData(PipelineStatus.Failed)]
    [InlineData(PipelineStatus.RolledBack)]
    [InlineData(PipelineStatus.AwaitingResume)]
    public async Task EndedDeployment_GivesTheServerBackAtOnce(PipelineStatus end)
    {
        await SeedServerAsync();
        var nightly = await RunAsync("aetheus-nightly", minutesAgo: 60);
        var deployment = await RunAsync("aetheus-deploy-prod", minutesAgo: 5);
        await StepAsync(deployment, "Switch", TaskExecutionStatus.Success, deploys: true);
        var compile = await StepAsync(nightly, "Compile", TaskExecutionStatus.Pending);
        Assert.Empty(await ClaimAsync());

        await EndRunAsync(deployment, end);

        Assert.Equal([compile], await ClaimAsync());
    }

    [Fact]
    public async Task AbandonedDeployment_WithNothingInFlight_GivesTheServerBackAfterTheIdleLimit()
    {
        await SeedServerAsync();
        var nightly = await RunAsync("aetheus-nightly", minutesAgo: 60);
        var deployment = await RunAsync("aetheus-deploy-prod", minutesAgo: 5);
        await StepAsync(deployment, "Switch", TaskExecutionStatus.Success, deploys: true);
        var compile = await StepAsync(nightly, "Compile", TaskExecutionStatus.Pending);

        Clock.Advance(StartedDeploymentReader.IdleLimit - TimeSpan.FromMinutes(1));
        Assert.Empty(await ClaimAsync());
        Clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal([compile], await ClaimAsync());
        await CompleteAsync(compile);

        // It moves again: the server is its own again.
        var evidence = await StepAsync(deployment, "Evidence", TaskExecutionStatus.Pending, deploys: true);
        await StepAsync(nightly, "Unit tests", TaskExecutionStatus.Pending);
        Assert.Equal([evidence], await ClaimAsync());
    }

    [Fact]
    public async Task StepDispatchedBeforeTheRoleWasRecorded_IsReadFromItsEnvironment()
    {
        await SeedServerAsync();
        var nightly = await RunAsync("aetheus-nightly", minutesAgo: 60);
        var deployment = await RunAsync("aetheus-deploy-prod", minutesAgo: 5);
        await StepAsync(nightly, "Compile", TaskExecutionStatus.Running);
        var step = await StepAsync(
            deployment, "Evidence", TaskExecutionStatus.Pending, deploys: null, operation: OperationKind.PipelineSmoke,
            environment: """{"AETHEUS_EXECUTION_ROLE":"deploy"}""");

        Assert.Equal([step], await ClaimAsync());
    }

    [Fact]
    public async Task CancelledStep_KeepsThePlace_UntilTheAgentReportsItStopped()
    {
        await SeedServerAsync();
        var cancelled = await RunAsync("aetheus-ci", minutesAgo: 60);
        var next = await RunAsync("aetheus-quality", minutesAgo: 5);
        await StepAsync(cancelled, "Compile", TaskExecutionStatus.Pending);
        var compile = Assert.Single(await ClaimAsync());
        await using (var db = NewContext())
        {
            var now = Now;
            await db.Tasks.Where(task => task.Id == compile).ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(task => task.StartedAt, now)
                    .SetProperty(task => task.Status, TaskExecutionStatus.Cancelled)
                    .SetProperty(task => task.CompletedAt, now), Ct);
        }
        await EndRunAsync(cancelled, PipelineStatus.Cancelled);
        var scan = await StepAsync(next, "Scan", TaskExecutionStatus.Pending);

        Assert.Empty(await ClaimAsync());
        await using (var db = NewContext())
        {
            var now = Now;
            await db.Tasks.Where(task => task.Id == compile)
                .ExecuteUpdateAsync(setters => setters.SetProperty(task => task.StopAcknowledgedAt, now), Ct);
        }
        Assert.Equal([scan], await ClaimAsync());
    }

    [Fact]
    public async Task ConcurrentClaims_HandEachStepOnce_AndTheStepsOfOneRunOnly()
    {
        await SeedServerAsync();
        var first = await RunAsync("aetheus-ci", minutesAgo: 10);
        var second = await RunAsync("aetheus-quality", minutesAgo: 5);
        var expected = new List<int>();
        for (var index = 0; index < 4; index++)
        {
            expected.Add(await StepAsync(first, $"First {index}", TaskExecutionStatus.Pending));
            await StepAsync(second, $"Second {index}", TaskExecutionStatus.Pending);
        }
        await ClaimAsync(take: 0);

        var claims = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => ClaimAsync(take: 2)));

        var handed = claims.SelectMany(ids => ids).ToList();
        Assert.NotEmpty(handed);
        Assert.Equal(handed.Count, handed.Distinct().Count());
        Assert.Subset(expected.ToHashSet(), handed.ToHashSet());
    }

    [Fact]
    public async Task HeldRun_SaysWhy_AndTheReasonGoesOnceItIsHandedAStep()
    {
        await SeedServerAsync();
        var nightly = await RunAsync("aetheus-nightly", minutesAgo: 60);
        var quality = await RunAsync("aetheus-quality", minutesAgo: 30);
        var compile = await StepAsync(nightly, "Compile", TaskExecutionStatus.Pending);
        await StepAsync(quality, "Scan", TaskExecutionStatus.Pending);
        Assert.Equal([compile], await ClaimAsync());
        var since = Now;

        var (reason, waitingSince) = await WaitAsync(quality);
        Assert.Equal(PipelineRunPlaceWait.ForLimit("vps-01", 1), reason);
        Assert.Equal(since, waitingSince);
        Assert.Null((await WaitAsync(nightly)).Reason);

        // The clock of the wait does not restart at each poll.
        Clock.Advance(TimeSpan.FromSeconds(30));
        await ClaimAsync();
        Assert.Equal(since, (await WaitAsync(quality)).Since);

        await CompleteAsync(compile);
        var deployment = await RunAsync("aetheus-deploy-prod", minutesAgo: 1);
        var switchStep = await StepAsync(deployment, "Switch", TaskExecutionStatus.Pending, deploys: true);
        Assert.Equal([switchStep], await ClaimAsync());
        Assert.Equal(PipelineRunPlaceWait.ForDeployment("vps-01", "aetheus-deploy-prod", 7), (await WaitAsync(quality)).Reason);

        await CompleteAsync(switchStep);
        await EndRunAsync(deployment, PipelineStatus.Success);
        Assert.Single(await ClaimAsync());
        Assert.Equal((null, null), await WaitAsync(quality));
    }

    [Fact]
    public async Task ReasonOfAHeldRun_IsLeftToTheClaim_WhileItsStepIsQueued_ThenClearedByTheScheduler()
    {
        await SeedServerAsync();
        var nightly = await RunAsync("aetheus-nightly", minutesAgo: 60);
        var quality = await RunAsync("aetheus-quality", minutesAgo: 30);
        await StepAsync(nightly, "Compile", TaskExecutionStatus.Running);
        var scan = await StepAsync(quality, "Scan", TaskExecutionStatus.Pending);
        await ClaimAsync();

        // The scheduler passes over the run and has nothing to report: the wait and its clock stay.
        await SchedulerReportsNoWaitAsync(quality);
        Assert.Equal(PipelineRunPlaceWait.ForLimit("vps-01", 1), (await WaitAsync(quality)).Reason);

        await CompleteAsync(scan);
        await SchedulerReportsNoWaitAsync(quality);
        Assert.Null((await WaitAsync(quality)).Reason);
    }

    // What the timeout of a trigger step reads: the wait for a place, then the first step handed to the child or to a run
    // it triggered itself. Its workspace preparation is not that step: the child may wait again right after it.
    [Fact]
    public async Task TriggeredChildStart_IsTheFirstStepHandedToTheChildOrItsOwnChildren()
    {
        await SeedServerAsync();
        var nightly = await RunAsync("aetheus-nightly", minutesAgo: 60);
        var candidate = await RunAsync("aetheus-candidate", minutesAgo: 10);
        var ci = await RunAsync("aetheus-ci", minutesAgo: 5);
        await StepAsync(nightly, "Compile", TaskExecutionStatus.Running);
        await TriggerAsync(candidate, "CI", ci);
        Assert.Equal(new TriggeredChildStart(null, null), await ChildStartAsync(candidate));

        var compile = await StepAsync(ci, "Compile", TaskExecutionStatus.Pending);
        // No agent polls yet: the child waits for a machine.
        Assert.Equal(new TriggeredChildStart(null, null), await ChildStartAsync(candidate));
        Assert.Empty(await ClaimAsync());
        var polled = await ChildStartAsync(candidate);
        Assert.Null(polled!.FirstStepHandedAt);
        Assert.True(polled.AwaitedAPlaceUntil > Now);

        await StepAsync(candidate, "System:Prepare", TaskExecutionStatus.Success, system: true);
        Assert.Equal(polled, await ChildStartAsync(candidate));

        await EndRunAsync(nightly, PipelineStatus.Success);
        await using (var db = NewContext())
            await db.Tasks.Where(task => task.PipelineRunId == nightly)
                .ExecuteUpdateAsync(setters => setters.SetProperty(task => task.Status, TaskExecutionStatus.Success), Ct);
        Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal([compile], await ClaimAsync());
        Assert.Equal(new TriggeredChildStart(Now, null), await ChildStartAsync(candidate));
    }

    private async Task SchedulerReportsNoWaitAsync(int runId)
    {
        await using var db = NewContext();
        await Repository(db).SetRunWaitingReasonAsync(runId, null, Ct);
    }
}
