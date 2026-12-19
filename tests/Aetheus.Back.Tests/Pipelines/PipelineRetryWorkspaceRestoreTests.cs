// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Components.Tasks;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Services;
using Microsoft.EntityFrameworkCore;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// Recette R-60: wordmorrow-deploy-prod run 3843 missed its approval (timed out after 60 minutes), ended, and its
/// cleanup removed the workspace. The retry replayed System:Prepare (a fresh, empty workspace) and the approval, but
/// not "Restore candidate", which had succeeded: the Deploy stage then found no candidate payload in the workspace
/// ("The candidate payload holds no source archive"). A retry that replays the preparation replays the stages that
/// restored the workspace with it, and the stages after them wait for that restore.
/// </summary>
public sealed class PipelineRetryWorkspaceRestoreTests : IDisposable
{
    private const string Yaml = """
        name: app-deploy-prod
        stages:
          - name: Restore candidate
            agent: vps
            steps:
              - name: Restore immutable candidate payload
                type: restore-artifacts
                release: "1.0.8"
                artifact: ApplicationPayload-artifacts
          - name: Verify candidate
            agent: vps
            depends_on: [Restore candidate]
            steps:
              - name: Verify
                shell: test -s .pipeline-artifacts/source-commit
          - name: Approve
            agent: vps
            depends_on: [Verify candidate]
            steps:
              - name: Record the approval
                shell: echo approved
          - name: Deploy
            agent: vps
            depends_on: [Approve]
            steps:
              - name: Run project production deployment commands
                shell: test -s .pipeline-artifacts/source.tar.gz
        """;

    private readonly AppDbContext _db;
    private readonly PipelineRepository _repo;

    public PipelineRetryWorkspaceRestoreTests()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        _db = new AppDbContext(options);
        _repo = new PipelineRepository(
            _db,
            TimeProvider.System,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<PipelineRepository>.Instance,
            new PipelineTaskLifecycleRepository(_db, TimeProvider.System),
            new PipelineRunLineageRepository(_db));
    }

    public void Dispose() => _db.Dispose();

    [Fact]
    public void TheRestoreStages_AreTheStagesHoldingARestoreArtifactsStep()
    {
        Assert.Equal(["Restore candidate"], PipelineWorkspaceRestoreStages.Of(Yaml));
        Assert.Empty(PipelineWorkspaceRestoreStages.Of(null));
        Assert.Empty(PipelineWorkspaceRestoreStages.Of("stages: [unclosed"));
    }

    [Fact]
    public async Task ARetryReplayingThePreparation_ReplaysTheRestoreAndTheCleanup_NotTheOtherSucceededStages()
    {
        var run = await SeedRunAsync(Yaml, prepareSucceeded: true);

        var count = await _repo.ResetFailedStepRunsAsync(run.Id, TestContext.Current.CancellationToken);

        // The count still answers "how many failed steps am I retrying": Approve and the cancelled Deploy.
        Assert.Equal(2, count);
        var steps = await StepsAsync(run.Id);
        Assert.Equal(TaskExecutionStatus.Pending, steps[PipelineRunHelpers.SystemPrepareStage].Status);
        var restore = steps["Restore candidate"];
        Assert.Equal(TaskExecutionStatus.Pending, restore.Status);
        Assert.Null(restore.StartedAt);
        Assert.Null(restore.CompletedAt);
        Assert.Equal(TaskExecutionStatus.Success, steps["Verify candidate"].Status);
        Assert.Equal(TaskExecutionStatus.Pending, steps["Approve"].Status);
        Assert.Equal(TaskExecutionStatus.Pending, steps["Deploy"].Status);
        // The workspace prepared again is removed again when the retry ends.
        Assert.Equal(TaskExecutionStatus.Pending, steps[PipelineRunHelpers.SystemCleanupStage].Status);
    }

    [Fact]
    public async Task ARetryWithoutAPreparation_LeavesTheSucceededRestoreAlone()
    {
        var run = await SeedRunAsync(Yaml, prepareSucceeded: false);

        await _repo.ResetFailedStepRunsAsync(run.Id, TestContext.Current.CancellationToken);

        var steps = await StepsAsync(run.Id);
        Assert.Equal(TaskExecutionStatus.Success, steps["Restore candidate"].Status);
        Assert.Equal(TaskExecutionStatus.Success, steps[PipelineRunHelpers.SystemCleanupStage].Status);
    }

    [Fact]
    public void AReplayedStage_WaitsForTheRestoreItsSucceededDependencyDependsOn()
    {
        var definition = YamlParsingHelper.ParseAndValidate(Yaml)!;
        List<PipelineStepRun> pending =
            [new() { StageName = "Restore candidate" }, new() { StageName = "Approve" }, new() { StageName = "Deploy" }];

        // Verify candidate kept its success, but the restore it depends on runs again: Approve waits for it.
        Assert.Equal(
            ["Restore candidate"],
            FindReadyStages(pending, definition, [PipelineRunHelpers.SystemPrepareStage, "Verify candidate"]));

        pending.RemoveAt(0);
        Assert.Equal(
            ["Approve"],
            FindReadyStages(pending, definition,
                [PipelineRunHelpers.SystemPrepareStage, "Restore candidate", "Verify candidate"]));
    }

    private async Task<PipelineRun> SeedRunAsync(string yaml, bool prepareSucceeded)
    {
        var ct = TestContext.Current.CancellationToken;
        var pipeline = new Pipeline { Name = "app-deploy-prod", YamlDefinition = yaml };
        _db.Pipelines.Add(pipeline);
        await _db.SaveChangesAsync(ct);
        var run = new PipelineRun
        {
            PipelineId = pipeline.Id,
            Status = PipelineStatus.Failed,
            StartedAt = DateTime.UtcNow,
            CompletedAt = DateTime.UtcNow,
            YamlSnapshot = yaml
        };
        _db.PipelineRuns.Add(run);
        await _db.SaveChangesAsync(ct);
        var now = DateTime.UtcNow;
        var order = 0;
        if (prepareSucceeded)
            _db.PipelineStepRuns.Add(Step(run.Id, PipelineRunHelpers.SystemPrepareStage, TaskExecutionStatus.Success, order++, isSystem: true, now));
        _db.PipelineStepRuns.AddRange(
            Step(run.Id, "Restore candidate", TaskExecutionStatus.Success, order++, isSystem: false, now),
            Step(run.Id, "Verify candidate", TaskExecutionStatus.Success, order++, isSystem: false, now),
            Step(run.Id, "Approve", TaskExecutionStatus.Failed, order++, isSystem: false, now),
            Step(run.Id, "Deploy", TaskExecutionStatus.Cancelled, order++, isSystem: false, now),
            Step(run.Id, PipelineRunHelpers.SystemCleanupStage, TaskExecutionStatus.Success, order, isSystem: true, now));
        await _db.SaveChangesAsync(ct);
        return run;
    }

    private static PipelineStepRun Step(int runId, string stage, TaskExecutionStatus status, int order, bool isSystem, DateTime at) => new()
    {
        PipelineRunId = runId,
        StageName = stage,
        StepName = stage,
        Order = order,
        IsSystem = isSystem,
        Status = status,
        StartedAt = at,
        CompletedAt = at
    };

    private async Task<Dictionary<string, PipelineStepRun>> StepsAsync(int runId)
    {
        _db.ChangeTracker.Clear();
        return await _db.PipelineStepRuns.AsNoTracking()
            .Where(s => s.PipelineRunId == runId)
            .ToDictionaryAsync(s => s.StageName, TestContext.Current.CancellationToken);
    }

    private static List<string> FindReadyStages(
        List<PipelineStepRun> pendingSteps, PipelineYamlDefinition definition, List<string> completedStages)
    {
        var method = typeof(PipelineStageDispatchPlanner).GetMethod(
            "FindReadyStages", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        return (List<string>)method.Invoke(null, [pendingSteps, definition, completedStages, completedStages])!;
    }
}
