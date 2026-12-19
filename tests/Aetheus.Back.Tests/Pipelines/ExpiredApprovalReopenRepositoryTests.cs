// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Components.Tasks;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// Recette R-65: a run an expired environment approval failed (Failed, the guarded steps still pending) is reopened
/// by approving that approval: the approval becomes Approved by its approver, the run Running again, and its
/// preparation is replayed like a retry's. A run that failed for another reason is not reopened in place.
/// </summary>
public sealed class ExpiredApprovalReopenRepositoryTests : IDisposable
{
    private readonly AppDbContext _db;
    private readonly PipelineRepository _repo;

    public ExpiredApprovalReopenRepositoryTests()
    {
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        _repo = new PipelineRepository(
            _db,
            TimeProvider.System,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<PipelineRepository>.Instance,
            new PipelineTaskLifecycleRepository(_db, TimeProvider.System),
            new PipelineRunLineageRepository(_db));
    }

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task AnExpiredApprovalsRun_IsReopened_TheApprovalApproved_AndThePreparationReplayed()
    {
        var ct = TestContext.Current.CancellationToken;
        var (run, approval) = await SeedAsync(TaskExecutionStatus.Pending);

        Assert.True(await _repo.CanReopenAfterExpiredApprovalAsync(run, ct));
        Assert.True(await _repo.ReopenAfterExpiredApprovalAsync(approval, run, DateTime.UtcNow, 42, "go", ct));

        _db.ChangeTracker.Clear();
        var reopened = await _db.PipelineRuns.AsNoTracking().SingleAsync(r => r.Id == run, ct);
        Assert.Equal(PipelineStatus.Running, reopened.Status);
        Assert.Null(reopened.CompletedAt);
        var decided = await _db.PipelineApprovals.AsNoTracking().SingleAsync(a => a.Id == approval, ct);
        Assert.Equal(ApprovalStatus.Approved, decided.Status);
        Assert.Equal(42, decided.ResolvedByUserId);
        Assert.Equal("go", decided.Comments);
        var steps = await _db.PipelineStepRuns.AsNoTracking().Where(s => s.PipelineRunId == run).ToDictionaryAsync(s => s.StageName, ct);
        Assert.Equal(TaskExecutionStatus.Pending, steps[PipelineRunHelpers.SystemPrepareStage].Status);
        Assert.Equal(TaskExecutionStatus.Success, steps["Build"].Status);
        Assert.Equal(TaskExecutionStatus.Pending, steps["Deploy"].Status);

        // Once reopened, a second approval of the same expired approval reopens nothing.
        Assert.False(await _repo.ReopenAfterExpiredApprovalAsync(approval, run, DateTime.UtcNow, 43, null, ct));
    }

    [Fact]
    public async Task ARunWithAFailedStep_IsNotReopenedInPlace_AndNothingChanges()
    {
        var ct = TestContext.Current.CancellationToken;
        var (run, approval) = await SeedAsync(TaskExecutionStatus.Failed);

        Assert.False(await _repo.CanReopenAfterExpiredApprovalAsync(run, ct));
        Assert.False(await _repo.ReopenAfterExpiredApprovalAsync(approval, run, DateTime.UtcNow, 42, null, ct));

        _db.ChangeTracker.Clear();
        Assert.Equal(PipelineStatus.Failed, (await _db.PipelineRuns.AsNoTracking().SingleAsync(r => r.Id == run, ct)).Status);
        Assert.Equal(ApprovalStatus.TimedOut, (await _db.PipelineApprovals.AsNoTracking().SingleAsync(a => a.Id == approval, ct)).Status);
    }

    // A step skipped on its condition neither failed nor runs: the run can still go on from the stage that waited. A
    // cancelled step, beside the same skipped one, still keeps the run from being reopened in place.
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task ASkippedStep_DoesNotPreventTheReopen_ACancelledOneStillDoes(bool withCancelledStep, bool expected)
    {
        var ct = TestContext.Current.CancellationToken;
        var extra = withCancelledStep
            ? new[] { TaskExecutionStatus.Skipped, TaskExecutionStatus.Cancelled }
            : [TaskExecutionStatus.Skipped];
        var (run, _) = await SeedAsync(TaskExecutionStatus.Pending, extra);

        Assert.Equal(expected, await _repo.CanReopenAfterExpiredApprovalAsync(run, ct));
    }

    private async Task<(int Run, int Approval)> SeedAsync(TaskExecutionStatus deploy, params TaskExecutionStatus[] extraSteps)
    {
        var ct = TestContext.Current.CancellationToken;
        var pipeline = new Pipeline { Name = "app-deploy-prod", YamlDefinition = "name: app\nstages: []" };
        _db.Pipelines.Add(pipeline);
        await _db.SaveChangesAsync(ct);
        var run = new PipelineRun
        {
            PipelineId = pipeline.Id,
            Status = PipelineStatus.Failed,
            StartedAt = DateTime.UtcNow,
            CompletedAt = DateTime.UtcNow,
            YamlSnapshot = "name: app\nstages: []"
        };
        _db.PipelineRuns.Add(run);
        await _db.SaveChangesAsync(ct);
        _db.PipelineStepRuns.AddRange(
            Step(run.Id, PipelineRunHelpers.SystemPrepareStage, TaskExecutionStatus.Success, 0, isSystem: true),
            Step(run.Id, "Build", TaskExecutionStatus.Success, 1, isSystem: false),
            Step(run.Id, "Deploy", deploy, 2, isSystem: false),
            Step(run.Id, PipelineRunHelpers.SystemCleanupStage, TaskExecutionStatus.Pending, 3, isSystem: true));
        _db.PipelineStepRuns.AddRange(extraSteps.Select((status, index) =>
            Step(run.Id, $"Extra {index} {status}", status, 4 + index, isSystem: false)));
        var approval = new PipelineApproval
        {
            PipelineRunId = run.Id,
            StageName = "Deploy",
            Scope = ApprovalScope.Environment,
            Status = ApprovalStatus.TimedOut,
            RequestedAt = DateTime.UtcNow.AddHours(-2),
            ResolvedAt = DateTime.UtcNow.AddHours(-1),
            Comments = "Approval timed out"
        };
        _db.PipelineApprovals.Add(approval);
        await _db.SaveChangesAsync(ct);
        _db.ChangeTracker.Clear();
        return (run.Id, approval.Id);
    }

    private static PipelineStepRun Step(int runId, string stage, TaskExecutionStatus status, int order, bool isSystem) => new()
    {
        PipelineRunId = runId,
        StageName = stage,
        StepName = stage,
        Order = order,
        IsSystem = isSystem,
        Status = status
    };
}
