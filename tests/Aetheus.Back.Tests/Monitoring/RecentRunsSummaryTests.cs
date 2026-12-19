// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using Aetheus.Back.Components.Monitoring;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Components.Tasks;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aetheus.Back.Tests.Monitoring;

/// <summary>
/// R-46: the "Exécutions récentes" lists were slow because every listed run carried every one of its steps, with the
/// thirty fields of the run timeline (a list of twenty runs weighed about 200 KB in production, nine tenths of it
/// steps). The recent-runs row now carries only the steps a run grid reads: the first step that ran on a server, the
/// steps an active run is on, and the trigger steps. These tests pin that selection, the size it saves, and the page
/// sizes the two endpoints honour.
/// </summary>
public sealed class RecentRunsSummaryTests : IDisposable
{
    private readonly AppDbContext _db = new(new DbContextOptionsBuilder<AppDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<(Pipeline Pipeline, Server Server)> SeedPipelineAsync()
    {
        var server = new Server { Name = "srv-build", Hostname = "srv-build", OsDescription = "Linux" };
        _db.Servers.Add(server);
        var pipeline = new Pipeline { Name = "candidate", YamlDefinition = "name: candidate" };
        _db.Pipelines.Add(pipeline);
        await _db.SaveChangesAsync(Ct);
        return (pipeline, server);
    }

    /// <summary>A finished run of thirty steps: a system checkout, twenty-seven build steps on the server, a
    /// trigger step and a last system step.</summary>
    private static PipelineRun FinishedRun(int pipelineId, int serverId, DateTime startedAt, int childRunId) => new()
    {
        PipelineId = pipelineId,
        Status = PipelineStatus.Success,
        StartedAt = startedAt,
        CompletedAt = startedAt.AddMinutes(5),
        StepRuns =
        [
            new PipelineStepRun { StageName = "System:Checkout", StepName = "checkout", Order = 0, IsSystem = true, ServerId = serverId, Status = TaskExecutionStatus.Success },
            .. Enumerable.Range(1, 27).Select(index => new PipelineStepRun
            {
                StageName = "Build", StepName = $"step {index}", Order = index, ServerId = serverId,
                Status = TaskExecutionStatus.Success, SkippedConditionVariablesJson = "{\"A\":\"1\"}"
            }),
            new PipelineStepRun { StageName = "Deploy", StepName = "deploy child", Order = 28, TriggeredRunId = childRunId, Status = TaskExecutionStatus.Success },
            new PipelineStepRun { StageName = "System:Cleanup", StepName = "cleanup", Order = 29, IsSystem = true, Status = TaskExecutionStatus.Success }
        ]
    };

    [Fact]
    public async Task DashboardRecentRuns_CarryOnlyTheStepsTheGridReads()
    {
        var (pipeline, server) = await SeedPipelineAsync();
        var finished = FinishedRun(pipeline.Id, server.Id, DateTime.UtcNow.AddHours(-1), childRunId: 9999);
        var active = new PipelineRun
        {
            PipelineId = pipeline.Id,
            Status = PipelineStatus.Running,
            StartedAt = DateTime.UtcNow,
            StepRuns =
            [
                new PipelineStepRun { StageName = "Build", StepName = "compile", Order = 0, ServerId = server.Id, Status = TaskExecutionStatus.Success },
                new PipelineStepRun { StageName = "Build", StepName = "done", Order = 1, ServerId = server.Id, Status = TaskExecutionStatus.Success },
                new PipelineStepRun { StageName = "Test", StepName = "unit", Order = 2, ServerId = server.Id, Status = TaskExecutionStatus.Running },
                new PipelineStepRun { StageName = "Test", StepName = "e2e", Order = 3, ServerId = server.Id, Status = TaskExecutionStatus.Pending },
                new PipelineStepRun { StageName = "Deploy", StepName = "ship", Order = 4, Status = TaskExecutionStatus.Pending }
            ]
        };
        _db.PipelineRuns.AddRange(finished, active);
        await _db.SaveChangesAsync(Ct);

        var runs = await new MonitoringRepository(_db).GetRecentRunsAsync(10, null, null, Ct);

        var finishedRow = runs.Single(run => run.Id == finished.Id);
        // The Server column (first non-system step on a server) and the trigger step, nothing else.
        Assert.Equal(["step 1", "deploy child"], finishedRow.Steps.Select(step => step.StepName));
        Assert.Equal(("srv-build", "Linux"), (finishedRow.Steps[0].ServerName, finishedRow.Steps[0].ServerOs));
        Assert.Equal(9999, finishedRow.Steps[1].TriggeredRunId);
        Assert.All(finishedRow.Steps, step => Assert.Empty(step.SkippedConditionVariables));

        var activeRow = runs.Single(run => run.Id == active.Id);
        // The server step, the running one, and only the first pending one, in step order.
        Assert.Equal(["compile", "unit", "e2e"], activeRow.Steps.Select(step => step.StepName));
    }

    /// <summary>The selection gives a run grid the same server, current step and child runs as every step did.</summary>
    [Fact]
    public async Task SummaryRow_DerivesTheSameGridColumns_AsTheFullStepList()
    {
        var (pipeline, server) = await SeedPipelineAsync();
        var active = new PipelineRun
        {
            PipelineId = pipeline.Id,
            Status = PipelineStatus.WaitingForApproval,
            StartedAt = DateTime.UtcNow,
            StepRuns =
            [
                new PipelineStepRun { StageName = "System:Checkout", StepName = "checkout", Order = 0, IsSystem = true, ServerId = server.Id, Status = TaskExecutionStatus.Success },
                new PipelineStepRun { StageName = "Build", StepName = "compile", Order = 1, ServerId = server.Id, Status = TaskExecutionStatus.Success },
                new PipelineStepRun { StageName = "Orchestrate", StepName = "child", Order = 2, TriggeredRunId = 4242, Status = TaskExecutionStatus.Success },
                new PipelineStepRun { StageName = "System:Approval", StepName = "approval", Order = 3, IsSystem = true, Status = TaskExecutionStatus.Pending },
                new PipelineStepRun { StageName = "Deploy", StepName = "ship", Order = 4, ServerId = server.Id, Status = TaskExecutionStatus.Pending },
                new PipelineStepRun { StageName = "Deploy", StepName = "verify", Order = 5, ServerId = server.Id, Status = TaskExecutionStatus.Pending }
            ]
        };
        _db.PipelineRuns.Add(active);
        await _db.SaveChangesAsync(Ct);

        var full = await _db.PipelineRuns.AsNoTracking().Select(PipelineRunListRows.Projection).SingleAsync(Ct);
        var summary = await _db.PipelineRuns.AsNoTracking().Select(PipelineRunListRows.SummaryProjection).SingleAsync(Ct);

        Assert.Equal(GridColumns(full), GridColumns(summary));
        Assert.True(summary.Steps.Count < full.Steps.Count);
    }

    /// <summary>A step skipped by its condition reads Skipped in every run view, a row written before that status
    /// existed (Cancelled with its condition) included, while a step really cancelled still reads Cancelled.</summary>
    [Fact]
    public async Task ASkippedStep_ReadsSkipped_InEveryProjection_AndARealCancellationStillReadsCancelled()
    {
        var (pipeline, _) = await SeedPipelineAsync();
        var run = new PipelineRun
        {
            PipelineId = pipeline.Id,
            Status = PipelineStatus.Cancelled,
            StartedAt = DateTime.UtcNow,
            StepRuns =
            [
                new PipelineStepRun { StageName = "Images", StepName = "scan", Order = 0, Status = TaskExecutionStatus.Skipped, SkippedCondition = "eq(variables['APPLICATION_HAS_IMAGES'], 'true')" },
                new PipelineStepRun { StageName = "Unpack", StepName = "legacy", Order = 1, Status = TaskExecutionStatus.Cancelled, SkippedCondition = "eq(variables['HAS_ENV'], 'true')" },
                new PipelineStepRun { StageName = "Deploy", StepName = "ship", Order = 2, Status = TaskExecutionStatus.Cancelled }
            ]
        };
        _db.PipelineRuns.Add(run);
        await _db.SaveChangesAsync(Ct);
        var loaded = await _db.PipelineRuns.AsNoTracking().Include(r => r.StepRuns).SingleAsync(Ct);

        var full = await _db.PipelineRuns.AsNoTracking().Select(PipelineRunListRows.Projection).SingleAsync(Ct);
        var detail = PipelineRunDtoMapper.MapRunToDto(loaded);

        foreach (var steps in new[] { full.Steps, detail.Steps })
        {
            var byName = steps.ToDictionary(step => step.StepName);
            Assert.Equal(TaskExecutionStatus.Skipped, byName["scan"].Status);
            Assert.Equal(TaskExecutionStatus.Skipped, byName["legacy"].Status);
            Assert.Equal(TaskExecutionStatus.Cancelled, byName["ship"].Status);
        }
    }

    /// <summary>The first column a grid reads from the steps (server), the current step label inputs, and the child runs.</summary>
    private static string GridColumns(PipelineRunDto run)
    {
        var server = run.Steps.FirstOrDefault(step => !step.IsSystem && step.ServerId.HasValue);
        var current = run.Steps.FirstOrDefault(step => step.Status == TaskExecutionStatus.Running)
            ?? run.Steps.FirstOrDefault(step => step.Status == TaskExecutionStatus.Assigned)
            ?? run.Steps.FirstOrDefault(step => step.Status == TaskExecutionStatus.Pending && !step.IsSystem);
        var children = string.Join(",", run.Steps.Where(step => step.TriggeredRunId.HasValue).Select(step => step.TriggeredRunId));
        return $"{server?.ServerId}|{server?.ServerName}|{server?.ServerOs}|{current?.StageName}·{current?.StepName}|{children}";
    }

    /// <summary>The bytes a list of twenty thirty-step runs sends: a fraction of what every step cost.</summary>
    [Fact]
    public async Task SummaryRows_WeighAFractionOfTheFullStepList()
    {
        var (pipeline, server) = await SeedPipelineAsync();
        var origin = DateTime.UtcNow.AddDays(-1);
        _db.PipelineRuns.AddRange(Enumerable.Range(0, 20)
            .Select(index => FinishedRun(pipeline.Id, server.Id, origin.AddMinutes(index), childRunId: 10_000 + index)));
        await _db.SaveChangesAsync(Ct);

        var full = await _db.PipelineRuns.AsNoTracking().Select(PipelineRunListRows.Projection).ToListAsync(Ct);
        var summary = await _db.PipelineRuns.AsNoTracking().Select(PipelineRunListRows.SummaryProjection).ToListAsync(Ct);
        var fullBytes = JsonSerializer.SerializeToUtf8Bytes(full, JsonSerializerOptions.Web).Length;
        var summaryBytes = JsonSerializer.SerializeToUtf8Bytes(summary, JsonSerializerOptions.Web).Length;

        Assert.True(summaryBytes * 5 < fullBytes, $"summary {summaryBytes} B, full {fullBytes} B");
    }

    /// <summary><c>GET api/pipelines/runs/recent?pageSize=120</c> returns 120 runs (it ignored the page size and
    /// always returned twenty), and without a page size still twenty.</summary>
    [Fact]
    public async Task PipelineRecentRuns_HonourThePageSize()
    {
        var (pipeline, server) = await SeedPipelineAsync();
        var origin = DateTime.UtcNow.AddDays(-1);
        _db.PipelineRuns.AddRange(Enumerable.Range(0, 130).Select(index => new PipelineRun
        {
            PipelineId = pipeline.Id,
            Status = PipelineStatus.Success,
            StartedAt = origin.AddMinutes(index),
            StepRuns = [new PipelineStepRun { StageName = "Build", StepName = "compile", ServerId = server.Id, Status = TaskExecutionStatus.Success }]
        }));
        await _db.SaveChangesAsync(Ct);
        var repository = new PipelineRepository(_db, TimeProvider.System, NullLogger<PipelineRepository>.Instance,
            new PipelineTaskLifecycleRepository(_db, TimeProvider.System), new PipelineRunLineageRepository(_db));

        var page = await repository.GetRecentRunsAsync([pipeline.Id], ct: Ct, take: 120);
        var byDefault = await repository.GetRecentRunsAsync([pipeline.Id], ct: Ct);

        Assert.Equal(120, page.Count);
        Assert.Equal(origin.AddMinutes(129), page[0].StartedAt);
        Assert.Equal("srv-build", Assert.Single(page[0].Steps).ServerName);
        Assert.Equal(RecentRunsPage.Default, byDefault.Count);
    }

    /// <summary>The enlarged runs page reads 120 run groups, a root run each with the runs it triggered.</summary>
    [Fact]
    public async Task DashboardRecentRuns_Return120Groups()
    {
        var (pipeline, server) = await SeedPipelineAsync();
        var origin = DateTime.UtcNow.AddDays(-1);
        _db.PipelineRuns.AddRange(Enumerable.Range(0, 130).Select(index => new PipelineRun
        {
            PipelineId = pipeline.Id,
            Status = PipelineStatus.Success,
            StartedAt = origin.AddMinutes(index),
            StepRuns = [new PipelineStepRun { StageName = "Build", StepName = "compile", ServerId = server.Id, Status = TaskExecutionStatus.Success }]
        }));
        await _db.SaveChangesAsync(Ct);

        var runs = await new MonitoringRepository(_db).GetRecentRunsAsync(120, null, null, Ct);

        Assert.Equal(120, runs.Count);
        Assert.Equal(origin.AddMinutes(129), runs[0].StartedAt);
    }

    public void Dispose() => _db.Dispose();
}
