// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Components.Tasks;
using Aetheus.Back.Services;
using Aetheus.Shared.Components.Tasks;
using Microsoft.EntityFrameworkCore;

namespace Aetheus.Back.IntegrationTests;

/// <summary>
/// D21-27 on a real PostgreSQL: from when a deployment keeps the server. Restored and verified, its launch approval pending,
/// it holds nothing; the first step that may change the host begins it, and from there it is held nowhere. What another run
/// loses meanwhile is not counted by its parent, and the artifacts of a step already executed are always collected.
/// </summary>
public sealed class PipelineDeploymentStartIntegrationTests(PostgresFixture fixture) : PipelineRunPlaceTestBase(fixture)
{
    // The real shape of the production deployments: the candidate is restored and verified with the deploy role, by scripts
    // that say they leave the host as it was and by catalog functions, before a launch approval that stays open for a day.
    private const string VerifiedByAScript = """
        name: deploy-prod
        stages:
          - name: Restore candidate
            execution_role: deploy
            steps: [{ name: payload, type: restore-artifacts, artifact: ApplicationPayload-artifacts }]
          - name: Verify candidate
            execution_role: deploy
            changes_host: false
            depends_on: [Restore candidate]
            steps: [{ name: schema, shell: sh read-schema.sh }]
          - name: Verify candidate contracts
            execution_role: deploy
            depends_on: [Verify candidate]
            steps: [{ name: ancestry, type: aetheus, function: verify-release-ancestry }]
          - name: Prepare host
            execution_role: deploy
            depends_on: [Verify candidate contracts]
            steps: [{ name: prepare, shell: sh prepare.sh }]
        """;

    private const string VerifiedByAFunction = """
        name: application-deploy-prod
        stages:
          - name: Restore candidate
            execution_role: deploy
            steps: [{ name: payload, type: restore-artifacts, artifact: ApplicationPayload-artifacts }]
          - name: Verify candidate
            execution_role: deploy
            depends_on: [Restore candidate]
            steps: [{ name: ancestry, type: aetheus, function: verify-release-ancestry }]
          - name: Prepare host
            execution_role: deploy
            depends_on: [Verify candidate]
            steps: [{ name: prepare, shell: sh prepare.sh }]
        """;

    [Theory]
    [InlineData(VerifiedByAScript)]
    [InlineData(VerifiedByAFunction)]
    public async Task CandidateRestoredAndVerified_ThenTheLaunchApprovalPending_HoldsNothing_AndTheHostChangeKeepsTheServer(string yaml)
    {
        await SeedServerAsync();
        var stages = YamlParsingHelper.FlattenJobs(YamlParsingHelper.ParseAndValidate(yaml)!);
        var nightly = await RunAsync("aetheus-nightly", minutesAgo: 60);
        var deployment = await RunAsync("aetheus-deploy-prod", minutesAgo: 5, PipelineStatus.WaitingForApproval);
        foreach (var stage in stages.SkipLast(1))
            await StageAsync(deployment, stage, TaskExecutionStatus.Success);
        await ApprovalAsync(deployment, "Approve the release", timeoutMinutes: 1440);
        var compile = await StepAsync(nightly, "Compile", TaskExecutionStatus.Pending);

        Assert.Equal([compile], await ClaimAsync());
        await CompleteAsync(compile);
        Clock.Advance(TimeSpan.FromHours(23));
        var tests = await StepAsync(nightly, "Unit tests", TaskExecutionStatus.Pending);
        Assert.Equal([tests], await ClaimAsync());
        Assert.Null((await WaitAsync(nightly)).Reason);
        await CompleteAsync(tests);

        // Approved: the first step that changes the host begins the deployment, and the server is its own from there.
        var prepare = await StageAsync(deployment, stages[^1], TaskExecutionStatus.Pending);
        await StepAsync(nightly, "Package", TaskExecutionStatus.Pending);
        Assert.Equal([prepare], await ClaimAsync());
        await CompleteAsync(prepare);
        Assert.Empty(await ClaimAsync());
        Assert.Equal(PipelineRunPlaceWait.ForDeployment("vps-01", "aetheus-deploy-prod", 7), (await WaitAsync(nightly)).Reason);
    }

    // A custom pipeline whose script says nothing of the host: it may have deployed, so its approval may be the confirmation.
    [Theory]
    [InlineData(null)] // dispatched before the change of the host was recorded
    [InlineData(true)]
    public async Task ScriptThatMayHaveChangedTheHost_KeepsTheServer_WhileAnApprovalIsPending(bool? changesHost)
    {
        await SeedServerAsync();
        var nightly = await RunAsync("aetheus-nightly", minutesAgo: 60);
        var deployment = await RunAsync("custom-deploy", minutesAgo: 5, PipelineStatus.WaitingForApproval);
        await StepAsync(deployment, "Deploy by script", TaskExecutionStatus.Success, deploys: true, changesHost: changesHost);
        await ApprovalAsync(deployment, "Confirm", timeoutMinutes: 60);
        await StepAsync(nightly, "Compile", TaskExecutionStatus.Pending);

        Assert.Empty(await ClaimAsync());
        Clock.Advance(TimeSpan.FromMinutes(59));
        Assert.Empty(await ClaimAsync());
    }

    // Restoring the candidate never waits, and takes the place meanwhile like the step of any run.
    [Fact]
    public async Task DeploymentThatHasNotBegun_IsNeverHeld_AndTakesAPlaceStepByStep()
    {
        await SeedServerAsync();
        var nightly = await RunAsync("aetheus-nightly", minutesAgo: 60);
        var deployment = await RunAsync("aetheus-deploy-prod", minutesAgo: 5);
        var compile = await StepAsync(nightly, "Compile", TaskExecutionStatus.Pending);
        var restore = await StepAsync(deployment, "Restore candidate", TaskExecutionStatus.Pending, deploys: true, changesHost: false);

        Assert.Equal([restore], await ClaimAsync());
        Assert.Equal(PipelineRunPlaceWait.ForLimit("vps-01", 1), (await WaitAsync(nightly)).Reason);
        await CompleteAsync(restore);
        Assert.Equal([compile], await ClaimAsync());

        var verify = await StepAsync(deployment, "Verify candidate", TaskExecutionStatus.Pending, deploys: true, changesHost: false);
        Assert.Equal([verify], await ClaimAsync());
    }

    // A step of the deployment without the role (Record release) lands on a second server that a nightly keeps busy.
    [Fact]
    public async Task StepOfABegunDeployment_IsNotHeldOnAnotherServer()
    {
        await SeedServerAsync();
        var first = ServerId;
        var second = await AddServerAsync("pc-02");
        var nightly = await RunAsync("aetheus-nightly", minutesAgo: 60);
        var other = await RunAsync("aetheus-quality", minutesAgo: 50);
        var deployment = await RunAsync("aetheus-deploy-prod", minutesAgo: 5);
        var smoke = await RunAsync("aetheus-smoke-prod", minutesAgo: 1);
        await StepAsync(deployment, "Switch", TaskExecutionStatus.Success, deploys: true);
        ServerId = second;
        await StepAsync(nightly, "Compile", TaskExecutionStatus.Running);
        await StepAsync(other, "Scan", TaskExecutionStatus.Pending);
        await TriggerAsync(deployment, "Smoke", smoke);
        var record = await StepAsync(deployment, "Record release", TaskExecutionStatus.Pending);
        var probe = await StepAsync(smoke, "Probe", TaskExecutionStatus.Pending);

        Assert.Equal([record, probe], await ClaimAsync());

        // It keeps the server whose host it changed, not this one: the next run gets its place once the steps are over.
        await CompleteAsync(record);
        await CompleteAsync(probe);
        await EndRunAsync(nightly, PipelineStatus.Success);
        await using (var db = NewContext())
            await db.Tasks.Where(task => task.PipelineRunId == nightly)
                .ExecuteUpdateAsync(setters => setters.SetProperty(task => task.Status, TaskExecutionStatus.Success), Ct);
        Assert.Single(await ClaimAsync());
        ServerId = first;
        await StepAsync(other, "Scan again", TaskExecutionStatus.Pending);
        Assert.Empty(await ClaimAsync());
    }

    // The step was executed before the deployment began: its artifacts are collected, or the reboot that waits for them and
    // the deployment that keeps the server would wait for each other.
    [Fact]
    public async Task ArtifactCollectionOfAStepAlreadyExecuted_IsNeverHeld()
    {
        await SeedServerAsync();
        var nightly = await RunAsync("aetheus-nightly", minutesAgo: 60);
        var quality = await RunAsync("aetheus-quality", minutesAgo: 90);
        await StepAsync(nightly, "Compile", TaskExecutionStatus.Success);
        var collection = await CollectionAsync(nightly);
        var scan = await StepAsync(quality, "Scan", TaskExecutionStatus.Pending);

        // It ends the nightly's step, which keeps its place until then, though the other run is older.
        Assert.Equal([collection], await ClaimAsync());
        await CompleteAsync(collection);
        Assert.Equal([scan], await ClaimAsync());

        // Beside a run that has the place, the collection passes alone: it opens no place to the other steps of its run.
        await StepAsync(nightly, "Unit tests", TaskExecutionStatus.Pending);
        var beside = await CollectionAsync(nightly);
        Assert.Equal([beside], await ClaimAsync());
        await CompleteAsync(beside);

        var deployment = await RunAsync("aetheus-deploy-prod", minutesAgo: 5);
        await StepAsync(deployment, "Switch", TaskExecutionStatus.Success, deploys: true);
        var late = await CollectionAsync(nightly);
        Assert.Equal([late], await ClaimAsync());
    }

    // A child that has begun is held again behind a deployment that keeps the server: its parent's timeout leaves that out.
    [Fact]
    public async Task TriggeredChildHeldAgainAfterItsFirstStep_DoesNotSpendItsParentsTimeout()
    {
        await SeedServerAsync();
        var ci = await RunAsync("aetheus-ci", minutesAgo: 0);
        var triggeredAt = Now;
        var checkout = await StepAsync(ci, "Checkout", TaskExecutionStatus.Pending);
        Assert.Equal([checkout], await ClaimAsync());
        Clock.Advance(TimeSpan.FromMinutes(10));
        await CompleteAsync(checkout);
        var deployment = await RunAsync("aetheus-deploy-prod", minutesAgo: 5, PipelineStatus.WaitingForApproval);
        await StepAsync(deployment, "Evidence", TaskExecutionStatus.Success, deploys: true);
        await ApprovalAsync(deployment, "Confirm", timeoutMinutes: 300);
        var compile = await StepAsync(ci, "Compile", TaskExecutionStatus.Pending);
        for (var hour = 0; hour < 3; hour++)
        {
            Clock.Advance(TimeSpan.FromHours(1));
            Assert.Empty(await ClaimAsync());
        }

        Assert.Equal(TimeSpan.FromMinutes(10), await CountedAsync(ci, triggeredAt));

        await EndRunAsync(deployment, PipelineStatus.Success);
        Assert.Equal([compile], await ClaimAsync());
        Clock.Advance(TimeSpan.FromMinutes(22));
        Assert.Equal(TimeSpan.FromMinutes(32), await CountedAsync(ci, triggeredAt));
    }

    private async Task<TimeSpan> CountedAsync(int childRunId, DateTime triggeredAt) =>
        Now - TriggeredChildStart.CountFrom(await ChildStartAsync(childRunId), triggeredAt, Now, TimeSpan.FromHours(6));
}
